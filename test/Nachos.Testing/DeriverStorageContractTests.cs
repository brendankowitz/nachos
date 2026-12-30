using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Deriver;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.Hosting;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// What a derived batch leaves in a provider's store when a model does not deliver (spec §11.2): nothing of an incomplete
/// answer. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class DeriverStorageContractTests : M3ContractTestBase
{
    private const string Fact = "Alice lives in Paris.";

    private static readonly string[] Observers = ["alice", "bob"];

    [Theory]
    [InlineData("content_filter")]
    [InlineData("length")]
    public async Task IncompleteAnswer_StoresAndLogsNothingOfIt_AndTheRetryStoresOnce(string finishReason)
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var message = await SayAsync(store, workspace, session);
        await using var host = new DeriverHost(store, clock);
        host.Answer(finishReason, message, Fact);
        host.Answer("stop", message, Fact);
        var lease = await AcquireAsync(store);

        var failure = await Should.ThrowAsync<ModelAnswerException>(() => host.HandleAsync(lease));

        failure.ToString().ShouldNotContain(Fact);
        host.Logs.ShouldAllBe(entry => !entry.Contains(Fact));
        (await ConclusionsAsync(store, workspace)).ShouldBeEmpty();
        (await store.Conclusions.GetCollectionAsync(workspace, "bob", "alice", Ct)).ShouldBeNull();

        await store.WorkQueue.FailAsync(lease, "incomplete", TimeSpan.Zero, 5, Ct);
        await host.HandleAsync(await AcquireAsync(store));
        (await ConclusionsAsync(store, workspace)).Select(c => (c.ObserverName, c.Content, c.TimesDerived))
            .ShouldBe(Observers.Select(observer => (observer, Fact, 1)), ignoreOrder: true);
    }

    /// <summary>Makes alice and bob members that observe alice, and appends one message of hers.</summary>
    /// <returns>The message's id.</returns>
    private static async Task<string> SayAsync(IMemoryStore store, string workspace, string session)
    {
        await store.Sessions.AddPeersAsync(
            workspace, session, Observers.ToDictionary(peer => peer, peer => new SessionPeerConfig(ObserveOthers: peer != "alice")), Ct);
        return (await store.Messages.AppendAsync(
            workspace, session, [Msg("alice", "A message.")], null, [DeriveIntent.Derive], Ct)).Single().PublicId;
    }

    private static async Task<WorkLease> AcquireAsync(IMemoryStore store) =>
        (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();

    private static async Task<IReadOnlyList<ConclusionRecord>> ConclusionsAsync(IMemoryStore store, string workspace) =>
        (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new(Size: 100), Ct)).Items;

    /// <summary>The Deriver over a provider's store, with scripted models and every log entry recorded.</summary>
    private sealed class DeriverHost : IAsyncDisposable, ILoggerProvider, ILogger
    {
        private readonly ScriptedChatClient _chat = new();
        private readonly List<string> _logs = [];
        private readonly ServiceProvider _services;

        public DeriverHost(IMemoryStore store, TimeProvider clock)
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(this));
            services.AddSingleton(clock);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Profiles:default:Model"] = "scripted" })
                .Build());
            services.AddNachos(builder => builder
                .UseChatClient((_, _) => _chat)
                .UseEmbeddingGenerator(_ => new DeterministicEmbeddingGenerator(), _ => EmbeddingChunking.Cl100kBase())
                .AddDeriver());
            services.Replace(ServiceDescriptor.Singleton(store));
            _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        /// <summary>Every entry logged so far, its exception included.</summary>
        public IReadOnlyList<string> Logs => _logs;

        /// <summary>Queues a model answer of <paramref name="facts"/>, each citing <paramref name="message"/>.</summary>
        public void Answer(string finishReason, string message, params string[] facts) =>
            _chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(
                new ExtractionResult([.. facts.Select(fact => new ExtractedFact(fact, [message]))]), AIJsonUtilities.DefaultOptions)))
            {
                FinishReason = new ChatFinishReason(finishReason),
            });

        public async Task HandleAsync(WorkLease lease)
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetServices<IWorkHandler>()
                .Single(handler => handler.TaskType == WorkTaskType.Representation)
                .HandleAsync(lease, Ct);
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _logs.Add($"{formatter(state, exception)} {exception}");

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        public void Dispose()
        {
        }
    }
}
