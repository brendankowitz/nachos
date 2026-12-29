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
    private static async Task<TranscriptChatClient> DeriveAsync(IMemoryStore store, TimeProvider clock)
    {
        using var chat = new TranscriptChatClient(transcript =>
        [
            new ExtractedFact(PlainFact, [transcript.TargetIds[^1]]),
            .. transcript.Holds(Detail) ? [new ExtractedFact(DetailFact, [transcript.TargetIds[^1]])] : Array.Empty<ExtractedFact>(),
        ]);
        await using var provider = BuildServices(store, clock, chat);
        await using var scope = provider.CreateAsyncScope();
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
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
