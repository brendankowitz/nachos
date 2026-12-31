using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
/// The Deriver over a provider's membership windows (spec §11.2): an observer never receives a fact extracted from a model
/// input that held a message it could not read. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class DeriverVisibilityContractTests : M3ContractTestBase
{
    private const string Detail = "Do you still live in Lisbon?";
    private const string Assent = "Yes, that's right. And I am a nurse.";
    private const string DetailFact = "Alice lives in Lisbon.";
    private const string PlainFact = "Alice is a nurse.";

    [Fact]
    public async Task LateJoiner_GetsNoDetailSaidBeforeItJoined()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await JoinAsync(store, workspace, session, "alice", "bob");
        await SayAsync(store, workspace, session, "bob", Detail);
        await JoinAsync(store, workspace, session, "carol");
        await SayAsync(store, workspace, session, "alice", Assent);

        var chat = await DeriveAsync(store, clock);

        (await FactsAsync(store, workspace, "alice")).ShouldBe([DetailFact, PlainFact], ignoreOrder: true);
        (await FactsAsync(store, workspace, "bob")).ShouldBe([DetailFact, PlainFact], ignoreOrder: true);
        (await FactsAsync(store, workspace, "carol")).ShouldBe([PlainFact]);
        chat.Transcripts.Select(t => t.Holds(Detail)).ShouldBe([true, false]);
    }

    [Fact]
    public async Task RejoinedMember_GetsNothingFromItsGap_ButKeepsItsEarlierWindow()
    {
        const string Before = "Alice, how was work?";
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await JoinAsync(store, workspace, session, "alice", "bob", "carol");
        await SayAsync(store, workspace, session, "bob", Before);
        await store.Sessions.RemovePeersAsync(workspace, session, ["carol"], Ct);
        await SayAsync(store, workspace, session, "bob", Detail);
        await JoinAsync(store, workspace, session, "carol");
        await SayAsync(store, workspace, session, "alice", Assent);

        var chat = await DeriveAsync(store, clock);

        (await FactsAsync(store, workspace, "bob")).ShouldBe([DetailFact, PlainFact], ignoreOrder: true);
        (await FactsAsync(store, workspace, "carol")).ShouldBe([PlainFact]);
        chat.Transcripts.Select(t => t.Contents).ShouldBe([[Before, Detail, Assent], [Before, Assent]]);
    }

    /// <summary>Neither another session of the workspace nor another workspace lends its membership or its messages.</summary>
    [Fact]
    public async Task SameNamedObserverElsewhere_LendsNothing()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var otherSession = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, otherSession, null, null, null, Ct);
        var (otherWorkspace, foreignSession) = await NewSessionAsync(store);
        const string Elsewhere = "Is Porto still your home town?";
        foreach (var (w, s) in new[] { (workspace, otherSession), (otherWorkspace, foreignSession) })
        {
            await JoinAsync(store, w, s, "alice", "bob", "carol");
            await SayAsync(store, w, s, "bob", Elsewhere);
        }

        await JoinAsync(store, workspace, session, "alice", "bob");
        await SayAsync(store, workspace, session, "bob", Detail);
        await JoinAsync(store, workspace, session, "carol");
        await SayAsync(store, workspace, session, "alice", Assent);

        var chat = await DeriveAsync(store, clock);

        (await FactsAsync(store, workspace, "carol")).ShouldBe([PlainFact]);
        (await FactsAsync(store, otherWorkspace, "carol")).ShouldBeEmpty();
        chat.Transcripts.Select(t => t.Contents).ShouldBe([[Detail, Assent], [Assent]]);
    }

    [Fact]
    public async Task ObserversThatSawTheSame_ShareOneCall()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await JoinAsync(store, workspace, session, "alice", "bob", "carol");
        await SayAsync(store, workspace, session, "bob", Detail);
        await SayAsync(store, workspace, session, "alice", Assent);

        var chat = await DeriveAsync(store, clock);

        chat.Transcripts.ShouldHaveSingleItem().Contents.ShouldBe([Detail, Assent]);
        foreach (var observer in new[] { "alice", "bob", "carol" })
        {
            (await FactsAsync(store, workspace, observer)).ShouldBe([DetailFact, PlainFact], ignoreOrder: true);
        }
    }

    /// <summary>
    /// Six views of three targets, so there is one call per target. Every fact holds the whole transcript it came from, which
    /// is checked against who was a member when; o0 leaves before the last target.
    /// </summary>
    [Fact]
    public async Task MoreViewsThanTheBound_ServeEachObserverEachOfItsTargetsOnce_FromWhatItCouldRead()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var members = new HashSet<string> { "alice", "bob" };
        var seenBy = new Dictionary<string, string[]>();
        async Task JoinsAsync(string peer)
        {
            await JoinAsync(store, workspace, session, peer);
            members.Add(peer);
        }

        async Task SaysAsync(string peer, string content)
        {
            await SayAsync(store, workspace, session, peer, content);
            seenBy[content] = [.. members];
        }

        await JoinAsync(store, workspace, session, "alice", "bob");
        await SaysAsync("bob", "line0");
        await JoinsAsync("o0");
        await SaysAsync("bob", "line1");
        await JoinsAsync("o1");
        await SaysAsync("bob", "line2");
        await SaysAsync("alice", "target0");
        await JoinsAsync("o2");
        await SaysAsync("bob", "line3");
        await JoinsAsync("o3");
        await SaysAsync("bob", "line4");
        await SaysAsync("alice", "target1");
        await JoinsAsync("o4");
        await store.Sessions.RemovePeersAsync(workspace, session, ["o0"], Ct);
        members.Remove("o0");
        await SaysAsync("bob", "line5");
        await SaysAsync("alice", "target2");

        var chat = await DeriveAsync(store, clock, transcript =>
            [.. transcript.TargetIds.Select(id => new ExtractedFact($"{transcript.ContentOf(id)} {string.Join(' ', transcript.Contents)}", [id]))]);

        chat.Transcripts.Select(t => t.Contents).ShouldBe([["line2", "target0"], ["line4", "target1"], ["line5", "target2"]]);
        chat.Transcripts.ShouldAllBe(t => t.TargetIds.Count == 1);
        foreach (var observer in new[] { "alice", "bob", "o0", "o1", "o2", "o3", "o4" })
        {
            var facts = (await FactsAsync(store, workspace, observer)).Select(fact => fact.Split(' ')).ToList();
            facts.Select(fact => fact[0]).ShouldBe(
                seenBy.Keys.Where(content => content.StartsWith("target", StringComparison.Ordinal) && seenBy[content].Contains(observer)),
                ignoreOrder: true,
                observer);
            facts.SelectMany(fact => fact).ShouldAllBe(content => seenBy[content].Contains(observer), observer);
        }
    }

    /// <summary>
    /// The store returns at most 100 messages per read. Carol joins and dave is away only after the first hundred, so a
    /// read that stopped there would hide the detail from bob and the welcome from carol.
    /// </summary>
    [Fact]
    public async Task MembershipChangesAfterTheFirstHundredMessages_AreRead()
    {
        const int Early = 105;
        const string Welcome = "Welcome, Carol.";
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await JoinAsync(store, workspace, session, "alice", "bob", "dave");
        foreach (var batch in Enumerable.Range(0, Early).Chunk(100))
        {
            await store.Messages.AppendAsync(
                workspace, session, [.. batch.Select(i => Msg("alice", $"early {i}"))], null, [.. batch.Select(_ => DeriveIntent.Derive)], Ct);
        }

        await store.Sessions.RemovePeersAsync(workspace, session, ["dave"], Ct);
        await SayAsync(store, workspace, session, "bob", Detail);
        await JoinAsync(store, workspace, session, "carol", "dave");
        await SayAsync(store, workspace, session, "bob", Welcome);
        await SayAsync(store, workspace, session, "alice", Assent);

        var chat = await DeriveAsync(store, clock);

        (await FactsAsync(store, workspace, "bob")).ShouldBe([DetailFact, PlainFact], ignoreOrder: true);
        (await FactsAsync(store, workspace, "carol")).ShouldBe([PlainFact]);
        (await FactsAsync(store, workspace, "dave")).ShouldBe([PlainFact]);
        var early = Enumerable.Range(0, Early).Select(i => $"early {i}").ToList();
        chat.Transcripts.Select(t => t.Contents).ShouldBe(
            [[.. early, Detail, Welcome, Assent], [Welcome, Assent], [.. early, Welcome, Assent]]);
    }

    /// <summary>A scope's observer is no member, and reads all of a session its scope holds, from before the add too.</summary>
    [Fact]
    public async Task AScope_IsShownTheWholeSession_AndGetsFactsOnlyOfTheMessagesThatNamedIt()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await JoinAsync(store, workspace, session, "alice", "bob");
        await SayAsync(store, workspace, session, "bob", Detail);
        await SayAsync(store, workspace, session, "alice", "before");
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await SayAsync(store, workspace, session, "alice", Assent);

        var chat = await DeriveAsync(store, clock, transcript =>
            [.. transcript.TargetIds.Select(id => new ExtractedFact(
                $"{transcript.ContentOf(id)}{(transcript.Holds(Detail) ? " (heard)" : string.Empty)}", [id]))]);

        (await FactsAsync(store, workspace, "scope.team")).ShouldBe([$"{Assent} (heard)"]);
        (await FactsAsync(store, workspace, "bob")).ShouldBe(["before (heard)", $"{Assent} (heard)"], ignoreOrder: true);
        chat.Transcripts.ShouldHaveSingleItem();
    }

    private static Task JoinAsync(IMemoryStore store, string workspace, string session, params string[] peers) =>
        store.Sessions.AddPeersAsync(
            workspace, session, peers.ToDictionary(peer => peer, peer => new SessionPeerConfig(ObserveOthers: peer != "alice")), Ct);

    /// <summary>Appends one message; only alice's enqueue derivation.</summary>
    private static async Task SayAsync(IMemoryStore store, string workspace, string session, string peer, string content) =>
        await store.Messages.AppendAsync(
            workspace, session, [Msg(peer, content)], null, [peer == "alice" ? DeriveIntent.Derive : DeriveIntent.Skip], Ct);

    /// <summary>
    /// Derives the one waiting unit with a model that states <see cref="PlainFact"/>, and <see cref="DetailFact"/> only when
    /// its transcript holds <see cref="Detail"/>.
    /// </summary>
    private static Task<TranscriptChatClient> DeriveAsync(IMemoryStore store, TimeProvider clock) =>
        DeriveAsync(store, clock, transcript =>
        [
            new ExtractedFact(PlainFact, [transcript.TargetIds[^1]]),
            .. transcript.Holds(Detail) ? [new ExtractedFact(DetailFact, [transcript.TargetIds[^1]])] : Array.Empty<ExtractedFact>(),
        ]);

    /// <summary>Derives all waiting messages of the one waiting unit in one batch, with a model that gives <paramref name="answer"/>.</summary>
    private static async Task<TranscriptChatClient> DeriveAsync(
        IMemoryStore store, TimeProvider clock, Func<DeriverTranscript, IReadOnlyList<ExtractedFact>> answer)
    {
        using var chat = new TranscriptChatClient(answer);
        await using var provider = BuildServices(store, clock, chat);
        await using var scope = provider.CreateAsyncScope();
        var policies = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = new(0, TimeSpan.Zero, 100_000) };
        var lease = (await store.WorkQueue.TryAcquireAsync("worker-1", policies, Lease, Ct)).ShouldNotBeNull();
        await scope.ServiceProvider.GetServices<IWorkHandler>()
            .Single(handler => handler.TaskType == WorkTaskType.Representation)
            .HandleAsync(lease, Ct);
        return chat;
    }

    private static ServiceProvider BuildServices(IMemoryStore store, TimeProvider clock, IChatClient chat)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Profiles:default:Model"] = "scripted" })
            .Build());
        services.AddNachos(builder => builder
            .UseChatClient((_, _) => chat)
            .UseEmbeddingGenerator(_ => new DeterministicEmbeddingGenerator(), _ => EmbeddingChunking.Cl100kBase())
            .AddDeriver());
        services.Replace(ServiceDescriptor.Singleton(store));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<IReadOnlyList<string>> FactsAsync(IMemoryStore store, string workspace, string observer) =>
        [.. (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new(Size: 100), Ct)).Items
            .Where(conclusion => conclusion.ObserverName == observer && conclusion.ObservedName == "alice")
            .Select(conclusion => conclusion.Content)];
}

/// <summary>
/// A Deriver model whose answer is a function of the transcript it was sent, so a test can tell which transcript a stored
/// fact came from whatever the number and order of the calls. Records every transcript.
/// </summary>
public sealed class TranscriptChatClient(Func<DeriverTranscript, IReadOnlyList<ExtractedFact>> answer) : IChatClient
{
    private readonly List<DeriverTranscript> _transcripts = [];

    public IReadOnlyList<DeriverTranscript> Transcripts => _transcripts;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transcript = DeriverTranscript.Parse(messages.Last(message => message.Role == ChatRole.User).Text);
        _transcripts.Add(transcript);
        var json = JsonSerializer.Serialize(new ExtractionResult(answer(transcript)), AIJsonUtilities.DefaultOptions);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json)));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The Deriver does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>The Deriver's user message as the model reads it.</summary>
/// <param name="Instructions">The <c>message_instructions</c>; empty when the field is absent.</param>
/// <param name="Messages">The messages in transcript order; <c>Id</c> is null for context.</param>
public sealed record DeriverTranscript(
    IReadOnlyList<string> Instructions, IReadOnlyList<(string? Id, string Speaker, string Content)> Messages)
{
    public IReadOnlyList<string> Contents => [.. Messages.Select(message => message.Content)];

    public IReadOnlyList<string> TargetIds => [.. Messages.Select(message => message.Id).OfType<string>()];

    /// <summary>The content of the target <paramref name="id"/>.</summary>
    public string ContentOf(string id) => Messages.Single(message => message.Id == id).Content;

    public bool Holds(string content) => Messages.Any(message => message.Content == content);

    public static DeriverTranscript Parse(string json)
    {
        var transcript = JsonNode.Parse(json)!.AsObject();
        return new DeriverTranscript(
            [.. (transcript["message_instructions"]?.AsArray() ?? []).Select(node => node!.GetValue<string>())],
            [.. transcript["messages"]!.AsArray().Select(node => (
                node!["id"]?.GetValue<string>(), node["speaker"]!.GetValue<string>(), node["content"]!.GetValue<string>()))]);
    }
}
