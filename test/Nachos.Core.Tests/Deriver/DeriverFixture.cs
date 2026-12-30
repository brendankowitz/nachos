using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Deriver;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.DataLayer.InMemory;
using Nachos.Hosting;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Deriver;

/// <summary>An in-memory host with the Deriver registered, a scripted chat client and an offline embedding generator.</summary>
internal sealed class DeriverFixture : IDisposable
{
    public const string WorkspaceId = "W";
    public const string SessionId = "S";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private readonly ServiceProvider _provider;
    private readonly List<IServiceScope> _scopes = [];

    /// <param name="decorateStore">Wraps the store the Deriver sees; <see cref="Store"/> stays the undecorated one.</param>
    /// <param name="chat">The model to use instead of <see cref="Chat"/>; ignored with <paramref name="configureAi"/>.</param>
    public DeriverFixture(
        Action<NachosBuilder>? configureAi = null,
        Action<NachosOptions>? configureOptions = null,
        Func<IMemoryStore, IMemoryStore>? decorateStore = null,
        IChatClient? chat = null,
        Nachos.Core.Tokens.ITokenCounter? counter = null)
    {
        Store = new InMemoryMemoryStore(Clock);
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Profiles:default:Model"] = "scripted" })
            .Build());
        if (counter is not null)
        {
            services.AddSingleton(counter);
        }

        services.AddNachos(builder =>
        {
            builder.UseInMemory();
            if (configureAi is null)
            {
                builder.UseChatClient((_, _) => chat ?? Chat).UseEmbeddingGenerator(_ => Embeddings, _ => EmbeddingChunking.Cl100kBase());
            }
            else
            {
                configureAi(builder);
            }

            builder.AddDeriver();
        });
        var handlerStore = decorateStore is null ? Store : decorateStore(Store);
        services.Replace(ServiceDescriptor.Singleton(handlerStore));
        if (configureOptions is not null)
        {
            services.Configure(configureOptions);
        }

        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 10, 29, 9, 0, 0, TimeSpan.Zero));

    public ScriptedChatClient Chat { get; } = new();

    public FlakyEmbeddingGenerator Embeddings { get; } = new();

    public IMemoryStore Store { get; }

    public IServiceProvider Services => _provider;

    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>Runs the registered representation handler in a scope of its own, as a worker would.</summary>
    public async Task HandleAsync(WorkLease lease, CancellationToken ct = default)
    {
        using var scope = _provider.CreateScope();
        await Handler(scope.ServiceProvider).HandleAsync(lease, ct);
    }

    /// <summary>The handler, from a scope that lives as long as the fixture.</summary>
    public DeriverService Handler()
    {
        var scope = _provider.CreateScope();
        _scopes.Add(scope);
        return Handler(scope.ServiceProvider);
    }

    private static DeriverService Handler(IServiceProvider services) =>
        services.GetServices<IWorkHandler>().Single(h => h.TaskType == WorkTaskType.Representation).ShouldBeOfType<DeriverService>();

    /// <summary>Workspace W and session S, where bob observes others and alice does not.</summary>
    public async Task SeedAsync()
    {
        await Store.Workspaces.GetOrCreateAsync(WorkspaceId, null, null, Ct);
        await Store.Sessions.GetOrCreateAsync(
            WorkspaceId,
            SessionId,
            null,
            null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new(), ["bob"] = new(ObserveOthers: true) },
            Ct);
    }

    /// <summary>Makes the peers members that observe others, from the session's next message on.</summary>
    public Task JoinAsync(params string[] peers) =>
        Store.Sessions.AddPeersAsync(
            WorkspaceId, SessionId, peers.ToDictionary(peer => peer, _ => new SessionPeerConfig(ObserveOthers: true)), Ct);

    public Task LeaveAsync(string peer) => Store.Sessions.RemovePeersAsync(WorkspaceId, SessionId, [peer], Ct);

    /// <summary>
    /// Appends one message; by default only alice's messages enqueue derivation, so every lease is alice's unit.
    /// </summary>
    public async Task<MessageRecord> SayAsync(string peer, string content, DeriveIntent? intent = null)
    {
        intent ??= peer == "alice" ? DeriveIntent.Derive : DeriveIntent.Skip;
        var message = (await Store.Messages.AppendAsync(
            WorkspaceId, SessionId, [new NewMessage(peer, content, 5, null, Clock.GetUtcNow())], null, [intent], Ct)).Single();
        Clock.Advance(TimeSpan.FromMinutes(1));
        return message;
    }

    public async Task<WorkLease> AcquireAsync(string owner = "worker")
    {
        var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = new(0, TimeSpan.Zero, 1000) };
        return (await Store.WorkQueue.TryAcquireAsync(owner, policy, Lease, Ct)).ShouldNotBeNull();
    }

    public async Task<IReadOnlyList<ConclusionRecord>> ConclusionsAsync(string observer, string observed = "alice") =>
        (await Store.Conclusions.ListAsync(WorkspaceId, null, ConclusionOrder.CreatedAt, new(Size: 100), Ct)).Items
            .Where(c => c.ObserverName == observer && c.ObservedName == observed)
            .ToList();

    public async Task<QueueCounts> QueueAsync() =>
        (await Store.WorkQueue.GetStatusAsync(WorkspaceId, null, null, null, Ct)).Totals;

    public ScriptedChatClient Facts(params (string Content, string[] Sources)[] facts) =>
        Chat.EnqueueJson(new ExtractionResult([.. facts.Select(f => new ExtractedFact(f.Content, f.Sources))]));

    public void Dispose()
    {
        foreach (var scope in _scopes)
        {
            scope.Dispose();
        }

        _provider.Dispose();
    }
}

/// <summary>
/// A <see cref="DeterministicEmbeddingGenerator"/> that can be told to fail its next call, and to return chosen vectors for
/// chosen texts (hash vectors never make two different texts similar).
/// </summary>
internal sealed class FlakyEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly DeterministicEmbeddingGenerator _inner = new();

    public bool FailNext { get; set; }

    /// <summary>The number of the call that fails, counted from 1 over the generator's life.</summary>
    public int? FailOnCall { get; set; }

    /// <summary>The number of the call whose answer lacks its last vector, counted as <see cref="FailOnCall"/> is.</summary>
    public int? ShortAnswerOnCall { get; set; }

    public Dictionary<string, float[]> Vectors { get; } = new(StringComparer.Ordinal);

    /// <summary>A unit vector along <paramref name="axis"/>, tilted towards axis 1 by <paramref name="tilt"/>.</summary>
    public static float[] Axis(int axis, float tilt = 0)
    {
        var vector = new float[VectorSpace.Dimensions];
        vector[axis] = 1;
        vector[1] += tilt;
        return vector;
    }

    public int Calls { get; private set; }

    public List<string> Inputs { get; } = [];

    public List<int> RequestSizes { get; } = [];

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        Calls++;
        if (FailNext || Calls == FailOnCall)
        {
            FailNext = false;
            throw new HttpRequestException("embedding service unavailable");
        }

        var texts = values.ToList();
        Inputs.AddRange(texts);
        RequestSizes.Add(texts.Count);
        var generated = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var text in texts)
        {
            generated.Add(Vectors.TryGetValue(text, out var vector)
                ? new Embedding<float>(vector)
                : (await _inner.GenerateAsync([text], options, cancellationToken))[0]);
        }

        if (Calls == ShortAnswerOnCall)
        {
            generated.RemoveAt(generated.Count - 1);
        }

        return generated;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

    public void Dispose() => _inner.Dispose();
}
