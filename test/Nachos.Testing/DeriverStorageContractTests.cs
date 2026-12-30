using System.Net;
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
/// answer, and a fact that cannot be embedded without a vector. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class DeriverStorageContractTests : M3ContractTestBase
{
    private const string Fact = "Alice lives in Paris.";
    private const string Tea = "Alice likes tea.";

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
        host.Logs.ShouldAllBe(entry => !entry.Text.Contains(Fact));
        (await ConclusionsAsync(store, workspace)).ShouldBeEmpty();
        (await store.Conclusions.GetCollectionAsync(workspace, "bob", "alice", Ct)).ShouldBeNull();

        await store.WorkQueue.FailAsync(lease, "incomplete", TimeSpan.Zero, 5, Ct);
        await host.HandleAsync(await AcquireAsync(store));
        (await ConclusionsAsync(store, workspace)).Select(c => (c.ObserverName, c.Content, c.TimesDerived))
            .ShouldBe(Observers.Select(observer => (observer, Fact, 1)), ignoreOrder: true);
    }

    /// <summary>
    /// <see cref="Fact"/> is refused by the embedding provider. It is stored for every observer beside the other fact, waits
    /// for the reconciler, and is recognised by its text alone while it waits and after the reconciler gave up on it.
    /// </summary>
    [Fact]
    public async Task ARefusedFact_IsStoredWithoutAVector_AndRecognisedByItsText()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await using var host = new DeriverHost(store, clock);
        host.EmbeddingFailure = texts => texts.Contains(Fact) ? Refusal() : null;
        host.Answer("stop", await SayAsync(store, workspace, session), Tea, Fact);

        await host.HandleAsync(await AcquireAsync(store));

        await ShouldHoldAsync(store, workspace, times: 1);
        (await PendingAsync(store, workspace)).Select(p => p.Content).ShouldBe([Fact, Fact]);
        var logs = host.Logs.Where(entry => entry.Category == typeof(DeriverService).FullName).Select(entry => entry.Text).ToList();
        logs.ShouldContain(entry => entry.Contains("refused 1 of 2 facts"));
        logs.ShouldAllBe(entry => !entry.Contains(Fact));
        using var embeddings = new DeterministicEmbeddingGenerator();
        foreach (var observer in Observers)
        {
            foreach (var (content, found) in new[] { (Fact, null), (Tea, Tea) })
            {
                var vector = (await embeddings.GenerateAsync([content], cancellationToken: Ct))[0].Vector;
                ((await store.Conclusions.FindNearestAsync(
                    workspace, observer, "alice", ConclusionLevel.Explicit, vector, 0.05, session, Ct))?.Conclusion.Content)
                    .ShouldBe(found, observer);
            }
        }

        // Stated again while it waits.
        host.Answer("stop", await SayAsync(store, workspace, session), Tea, Fact);
        await host.HandleAsync(await AcquireAsync(store));
        await ShouldHoldAsync(store, workspace, times: 2);

        // Stated again, now with a vector, after the reconciler marked it failed: it is not embedded again.
        foreach (var pending in await PendingAsync(store, workspace))
        {
            await store.Embeddings.MarkFailedAsync(pending, Ct);
        }

        host.EmbeddingFailure = null;
        host.Answer("stop", await SayAsync(store, workspace, session), Tea, Fact);
        await host.HandleAsync(await AcquireAsync(store));
        await ShouldHoldAsync(store, workspace, times: 3);
        (await PendingAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusedFact_IsStoredOnce_WhenTheFirstAttemptLosesItsLease()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await using var host = new DeriverHost(store, clock);
        host.EmbeddingFailure = texts => texts.Contains(Fact) ? Refusal() : null;
        var message = await SayAsync(store, workspace, session);
        host.Answer("stop", message, Fact, Tea, Fact);
        host.Answer("stop", message, Fact, Tea, Fact);
        var stale = await AcquireAsync(store);
        clock.Advance(Lease + TimeSpan.FromMinutes(1));
        var current = await AcquireAsync(store);

        await Should.ThrowAsync<LeaseLostException>(() => host.HandleAsync(stale));
        (await ConclusionsAsync(store, workspace)).ShouldBeEmpty();
        await host.HandleAsync(current);

        await ShouldHoldAsync(store, workspace, times: 1);
    }

    /// <summary>One fact is embedded and one refused before the provider throttles the third.</summary>
    [Fact]
    public async Task AThrottledFactAfterARefusedOne_StoresNothing()
    {
        const string Throttled = "Alice owns a cat.";
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await using var host = new DeriverHost(store, clock);
        host.EmbeddingFailure = texts => texts is [Throttled]
            ? new HttpRequestException("slow down", null, HttpStatusCode.TooManyRequests)
            : texts.Contains(Fact) ? Refusal() : null;
        host.Answer("stop", await SayAsync(store, workspace, session), Tea, Fact, Throttled);
        var lease = await AcquireAsync(store);

        (await Should.ThrowAsync<HttpRequestException>(() => host.HandleAsync(lease))).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        (await ConclusionsAsync(store, workspace)).ShouldBeEmpty();
        (await PendingAsync(store, workspace)).ShouldBeEmpty();
    }

    /// <summary>A refusal whose message echoes the refused text, as a provider's can.</summary>
    private static HttpRequestException Refusal() => new($"cannot embed '{Fact}'", null, HttpStatusCode.BadRequest);

    /// <summary>Both facts exactly once in each observer's collection, each derived <paramref name="times"/> times.</summary>
    private static async Task ShouldHoldAsync(IMemoryStore store, string workspace, int times) =>
        (await ConclusionsAsync(store, workspace)).Select(c => (c.ObserverName, c.Content, c.TimesDerived)).ShouldBe(
            Observers.SelectMany(observer => new[] { (observer, Fact, times), (observer, Tea, times) }), ignoreOrder: true);

    private static async Task<IReadOnlyList<PendingEmbedding>> PendingAsync(IMemoryStore store, string workspace) =>
        [.. (await store.Embeddings.ListPendingAsync(100_000, Ct))
            .Where(p => p.WorkspaceName == workspace && p.Kind == PendingEmbeddingKind.Conclusion)];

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
    private sealed class DeriverHost : IAsyncDisposable, ILoggerProvider
    {
        private readonly ScriptedChatClient _chat = new();
        private readonly List<(string Category, string Text)> _logs = [];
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
                .UseEmbeddingGenerator(_ => new RefusingEmbeddings(this), _ => EmbeddingChunking.Cl100kBase())
                .AddDeriver());
            services.Replace(ServiceDescriptor.Singleton(store));
            _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        /// <summary>Every entry logged so far, its exception included.</summary>
        public IReadOnlyList<(string Category, string Text)> Logs => _logs;

        /// <summary>The failure of an embedding request for these texts, or null to embed them.</summary>
        public Func<string[], Exception?>? EmbeddingFailure { get; set; }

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

        public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, _logs);

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        public void Dispose()
        {
        }

        private sealed class Recorder(string category, List<(string Category, string Text)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Add((category, $"{formatter(state, exception)} {exception}"));
        }
    }

    /// <summary>Deterministic embeddings, failing the requests <see cref="DeriverHost.EmbeddingFailure"/> names.</summary>
    private sealed class RefusingEmbeddings(DeriverHost host) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly DeterministicEmbeddingGenerator _inner = new();

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var texts = values.ToArray();
            return host.EmbeddingFailure?.Invoke(texts) is { } failure ? throw failure : _inner.GenerateAsync(texts, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

        public void Dispose() => _inner.Dispose();
    }
}
