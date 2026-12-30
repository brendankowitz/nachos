using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// Behavioural contract of <see cref="IMessageSearch"/>: scopes, filters and ranking of both candidate lists. A provider's
/// test project derives from this class and supplies the store.
/// </summary>
public abstract class SearchContractTests : M3ContractTestBase
{
    private static MessageSearchRequest Request(string workspace, MessageSearchScope? scope = null, FilterNode? filter = null) =>
        new(workspace, scope ?? new MessageSearchScope.Workspace(), filter);

    private static async Task<List<string>> LexicalAsync(IMemoryStore store, MessageSearchRequest request, params string[] terms) =>
        [.. (await store.Search.LexicalAsync(request, terms, 100, Ct)).Select(hit => hit.Message.Content)];

    private static async Task<List<string>> VectorAsync(IMemoryStore store, MessageSearchRequest request, float[] query, int take = 100) =>
        [.. (await store.Search.VectorAsync(request, query, take, null, Ct)).Select(hit => hit.Message.Content)];

    private static async Task<List<string>> ListAsync(IMemoryStore store, MessageSearchRequest request, MessageWindow window, int take = 100) =>
        [.. (await store.Search.ListAsync(request, window, take, Ct)).Select(message => message.Content)];

    private static MessageWindow.Time All(bool newestFirst = false) => new(null, null, newestFirst);

    private static MessageWindow.SeqRange WholeSession(string session, bool newestFirst = false) => new(session, 1, long.MaxValue, newestFirst);

    private static async Task<MessageRecord> AppendAsync(IMemoryStore store, string workspace, string session, NewMessage message) =>
        (await store.Messages.AppendAsync(workspace, session, new MessageAppend([message]), Ct)).Single();

    /// <summary>Appends one message whose single chunk is its content, embedded as <paramref name="vector"/>.</summary>
    private static async Task<MessageRecord> AppendEmbeddedAsync(
        IMemoryStore store, string workspace, string session, NewMessage message, float[] vector)
    {
        var record = (await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([message], Chunks: [[message.Content]]), Ct)).Single();
        await EmbedChunksAsync(store, new Dictionary<(string, int), float[]> { [(record.PublicId, 0)] = vector });
        return record;
    }

    [Fact]
    public async Task Search_SessionScope_ExcludesOtherSessions()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "apple in session"), Vector(0));
        await AppendEmbeddedAsync(store, workspace, other, Msg("bob", "apple elsewhere"), Vector(0));

        var scoped = Request(workspace, new MessageSearchScope.Session(session));
        (await LexicalAsync(store, scoped, "apple")).ShouldBe(["apple in session"]);
        (await VectorAsync(store, scoped, Vector(0))).ShouldBe(["apple in session"]);
        (await LexicalAsync(store, Request(workspace), "apple")).Count.ShouldBe(2);
        (await LexicalAsync(store, Request(workspace, new MessageSearchScope.Session(Unique("missing"))), "apple")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Search_SessionScope_FilterCannotEscapeIt()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "plum in session"), Vector(0));
        await AppendEmbeddedAsync(store, workspace, other, Msg("bob", "plum elsewhere"), Vector(0));

        // An OR naming the other session must still be confined to the scope's session.
        var escape = FilterParser.Parse(new JsonObject
        {
            ["OR"] = new JsonArray(new JsonObject { ["session_id"] = other }, new JsonObject { ["peer_id"] = "bob" }),
        }, ResourceKind.Message);
        var scoped = Request(workspace, new MessageSearchScope.Session(session), escape);
        (await LexicalAsync(store, scoped, "plum")).ShouldBe(["plum in session"]);
        (await VectorAsync(store, scoped, Vector(0))).ShouldBe(["plum in session"]);
    }

    [Fact]
    public async Task Search_PeerPerspective_RespectsMembershipWindows()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, first) = await NewSessionAsync(store);
        var second = Unique("sess");
        var never = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, second, null, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, never, null, null, null, Ct);

        // alice is a member of `first` from t1 to t2, then of `second` from t3 on; she sends nothing.
        var t1 = Start.AddMinutes(10);
        var t2 = Start.AddMinutes(20);
        var t3 = Start.AddMinutes(30);
        await AppendEmbeddedAsync(store, workspace, first, Msg("bob", "zebra before joining", Start.AddMinutes(5)), Vector(0));
        clock.SetUtcNow(t1);
        await store.Sessions.AddPeersAsync(workspace, first, Members("alice"), Ct);
        await AppendEmbeddedAsync(store, workspace, first, Msg("bob", "zebra at joining", t1), Vector(0));
        await AppendEmbeddedAsync(store, workspace, first, Msg("bob", "zebra while member", Start.AddMinutes(15)), Vector(0));
        clock.SetUtcNow(t2);
        await store.Sessions.RemovePeersAsync(workspace, first, ["alice"], Ct);
        await AppendEmbeddedAsync(store, workspace, first, Msg("bob", "zebra at leaving", t2), Vector(0));
        await AppendEmbeddedAsync(store, workspace, second, Msg("bob", "zebra elsewhere before rejoining", Start.AddMinutes(25)), Vector(0));
        clock.SetUtcNow(t3);
        await store.Sessions.AddPeersAsync(workspace, second, Members("alice"), Ct);
        await AppendEmbeddedAsync(store, workspace, second, Msg("bob", "zebra elsewhere after rejoining", Start.AddMinutes(35)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, never, Msg("bob", "zebra never attended", Start.AddMinutes(35)), Vector(0));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        string[] visible = ["zebra elsewhere after rejoining", "zebra while member", "zebra at joining"];
        (await LexicalAsync(store, perspective, "zebra")).ShouldBe(visible);
        (await VectorAsync(store, perspective, Vector(0))).ShouldBe(visible);
        (await LexicalAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective(Unique("nobody"))), "zebra")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Search_PeerPerspective_BackdatedImport_IsVisibleToTheImporter()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, joinsByAppend) = await NewSessionAsync(store);
        var alreadyMember = Unique("sess");
        var rejoinsByAppend = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, alreadyMember, null, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, rejoinsByAppend, null, null, null, Ct);
        clock.SetUtcNow(Start.AddMinutes(30));
        await store.Sessions.AddPeersAsync(workspace, rejoinsByAppend, Members("alice"), Ct);
        await store.Sessions.RemovePeersAsync(workspace, rejoinsByAppend, ["alice"], Ct);
        await store.Sessions.AddPeersAsync(workspace, alreadyMember, Members("alice"), Ct);

        // Each import is dated before alice's first membership of any session, and before now.
        clock.SetUtcNow(Start.AddMinutes(60));
        await AppendEmbeddedAsync(store, workspace, joinsByAppend, Msg("alice", "walrus joined by importing", Start.AddMinutes(1)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, alreadyMember, Msg("alice", "walrus imported as member", Start.AddMinutes(2)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, rejoinsByAppend, Msg("alice", "walrus rejoined by importing", Start.AddMinutes(3)), Vector(0));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        string[] visible = ["walrus rejoined by importing", "walrus imported as member", "walrus joined by importing"];
        (await LexicalAsync(store, perspective, "walrus")).ShouldBe(visible);
        (await VectorAsync(store, perspective, Vector(0))).ShouldBe(visible);
    }

    [Fact]
    public async Task Search_PeerPerspective_JoiningByAppend_OpensTheWindowAtTheSendersFirstMessageOfTheBatch()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        clock.SetUtcNow(Start.AddMinutes(60));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "ibex before the import", Start.AddMinutes(5)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "ibex dated inside the import", Start.AddMinutes(15)), Vector(0));
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("alice", "late import", Start.AddMinutes(20)), Msg("alice", "early import", Start.AddMinutes(10))]),
            Ct);

        // Arrived after alice joined, though dated before any of her messages.
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "ibex after the import", Start.AddMinutes(1)), Vector(0));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        (await LexicalAsync(store, perspective, "ibex")).ShouldBe(["ibex after the import"]);
        (await VectorAsync(store, perspective, Vector(0))).ShouldBe(["ibex after the import"]);
    }

    [Fact]
    public async Task Search_PeerPerspective_AMessageArrivingInsideTheWindow_IsVisibleWhateverItsDate()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        clock.SetUtcNow(Start.AddMinutes(60));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "yak imported before alice", Start.AddMinutes(72)), Vector(0));
        clock.SetUtcNow(Start.AddMinutes(70));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "yak backdated after alice joined", Start.AddMinutes(5)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "yak while alice is a member", Start.AddMinutes(75)), Vector(0));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        string[] visible = ["yak while alice is a member", "yak backdated after alice joined"];
        (await LexicalAsync(store, perspective, "yak")).ShouldBe(visible);
        (await VectorAsync(store, perspective, Vector(0))).ShouldBe(visible);
        (await LexicalAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective("bob")), "yak")).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Search_PeerPerspective_Rejoining_KeepsEveryEarlierWindowAndHidesTheGaps()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        clock.SetUtcNow(Start.AddMinutes(10));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "quail in the first window", Start.AddMinutes(10)), Vector(0));
        clock.SetUtcNow(Start.AddMinutes(20));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);

        // A membership that ends before any message arrives covers nothing.
        clock.SetUtcNow(Start.AddMinutes(22));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await store.Sessions.SetPeersAsync(workspace, session, Members("bob"), Ct);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "quail in the gap", Start.AddMinutes(25)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "quail in the gap dated inside the first window", Start.AddMinutes(12)), Vector(0));
        clock.SetUtcNow(Start.AddMinutes(30));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "quail in the second window", Start.AddMinutes(35)), Vector(0));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        string[] visible = ["quail in the second window", "quail in the first window"];
        (await LexicalAsync(store, perspective, "quail")).ShouldBe(visible);
        (await VectorAsync(store, perspective, Vector(0))).ShouldBe(visible);
    }

    [Fact]
    public async Task Search_PeerPerspective_MixedBatch_JoinsAtTheSendersFirstInput()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        clock.SetUtcNow(Start.AddMinutes(60));
        NewMessage[] batch =
        [
            Msg("bob", "xerus before alice speaks", Start.AddMinutes(50)),
            Msg("alice", "alice speaks", Start.AddMinutes(40)),
            Msg("bob", "xerus after alice speaks", Start.AddMinutes(45)),
        ];
        var records = await store.Messages.AppendAsync(
            workspace, session, new MessageAppend(batch, Chunks: [.. batch.Select(message => (IReadOnlyList<string>)[message.Content])]), Ct);
        await EmbedChunksAsync(store, records.ToDictionary(record => (record.PublicId, 0), _ => Vector(0)));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        (await LexicalAsync(store, perspective, "xerus")).ShouldBe(["xerus after alice speaks"]);
        (await VectorAsync(store, perspective, Vector(0))).ShouldBe(["xerus after alice speaks", "alice speaks"]);
    }

    [Fact]
    public async Task Search_Filter_UsesMessageAllowlist()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "kiwi from bob"), Vector(0));
        await AppendEmbeddedAsync(store, workspace, session, Msg("carol", "kiwi from carol"), Vector(0));
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([new NewMessage("bob", "kiwi tagged", 3, new JsonObject { ["topic"] = "fruit" }, null)]),
            Ct);

        var byPeer = FilterParser.Parse(new JsonObject { ["peer_id"] = "carol" }, ResourceKind.Message);
        var byMetadata = FilterParser.Parse(
            new JsonObject { ["metadata"] = new JsonObject { ["topic"] = "fruit" } }, ResourceKind.Message);

        (await LexicalAsync(store, Request(workspace, filter: byPeer), "kiwi")).ShouldBe(["kiwi from carol"]);
        (await VectorAsync(store, Request(workspace, filter: byPeer), Vector(0))).ShouldBe(["kiwi from carol"]);
        (await LexicalAsync(store, Request(workspace, filter: byMetadata), "kiwi")).ShouldBe(["kiwi tagged"]);
        (await VectorAsync(store, Request(workspace, filter: byMetadata), Vector(0))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Lexical_AnyTermCaseInsensitive_RankedByTermsMatchedThenRecency()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
            [
                Msg("bob", "Lemon and LIME", Start.AddMinutes(1)),
                Msg("bob", "lemon lemon lime", Start.AddMinutes(2)),
                Msg("bob", "only lemon here", Start.AddMinutes(3)),
                Msg("bob", "lime, then lemon", Start.AddMinutes(4)),
                Msg("bob", "100% [lemon_lime]", Start.AddMinutes(5)),
                Msg("bob", "no citrus at all", Start.AddMinutes(6)),
            ]),
            Ct);

        var hits = await store.Search.LexicalAsync(Request(workspace), ["lemon", "lime"], 100, Ct);

        // Occurrences do not count: "lemon lemon lime" matches two terms, like the newer messages ahead of it.
        hits.Select(hit => hit.Message.Content).ShouldBe(
            ["100% [lemon_lime]", "lime, then lemon", "lemon lemon lime", "Lemon and LIME", "only lemon here"]);
        hits.Select(hit => hit.Rank).ShouldBe([1, 2, 3, 4, 5]);
        (await store.Search.LexicalAsync(Request(workspace), ["lemon", "lime"], 2, Ct)).Select(hit => hit.Message.Content)
            .ShouldBe(["100% [lemon_lime]", "lime, then lemon"]);

        // Terms equal but for case count once, so "only" does not outweigh "lime".
        (await LexicalAsync(store, Request(workspace), "only", "ONLY", "Only", "lime")).ShouldBe(
            ["100% [lemon_lime]", "lime, then lemon", "only lemon here", "lemon lemon lime", "Lemon and LIME"]);

        (await LexicalAsync(store, Request(workspace))).ShouldBeEmpty();
        (await LexicalAsync(store, Request(workspace), "%")).ShouldBe(["100% [lemon_lime]"]);
        (await LexicalAsync(store, Request(workspace), new string('%', IMessageSearch.MaxTermLength))).ShouldBeEmpty();
        await Should.ThrowAsync<ArgumentException>(
            () => store.Search.LexicalAsync(Request(workspace), [new string('a', IMessageSearch.MaxTermLength + 1)], 10, Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.Search.LexicalAsync(Request(workspace), [""], 10, Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.Search.LexicalAsync(Request(workspace), ["lemon", ""], 10, Ct));
    }

    [Fact]
    public async Task Lexical_AnyTerm_FindsAMessageWithOnlyOneOfTheTerms()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "I like lemons", Start)]), Ct);

        (await LexicalAsync(store, Request(workspace), "what", "user", "say", "lemons")).ShouldBe(["I like lemons"]);
        (await LexicalAsync(store, Request(workspace), "what", "user")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Lexical_MoreTermsMatched_OutranksANewerMessage()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "a red apple", Start.AddMinutes(1)), Msg("bob", "a red car", Start.AddMinutes(2))]),
            Ct);

        (await LexicalAsync(store, Request(workspace), "red", "apple")).ShouldBe(["a red apple", "a red car"]);
        (await LexicalAsync(store, Request(workspace), "red")).ShouldBe(["a red car", "a red apple"]);
    }

    [Fact]
    public async Task Vector_RanksByBestChunk_AndSkipsUnembedded()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var appended = await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
                [Msg("bob", "two chunks", Start.AddMinutes(1)), Msg("bob", "near", Start.AddMinutes(2)), Msg("bob", "tied", Start.AddMinutes(3)), Msg("bob", "pending", Start.AddMinutes(4))],
                Chunks: [["far part", "exact part"], ["near"], ["tied"], ["pending"]]),
            Ct);
        await EmbedChunksAsync(store, new Dictionary<(string, int), float[]>
        {
            [(appended[0].PublicId, 0)] = Vector(1),
            [(appended[0].PublicId, 1)] = Vector(0),
            [(appended[1].PublicId, 0)] = Vector(0, 1, 0.5f),
            [(appended[2].PublicId, 0)] = Vector(0, 1, 0.5f),
        });

        var hits = await store.Search.VectorAsync(Request(workspace), Vector(0), 100, null, Ct);

        hits.Select(hit => hit.Message.Content).ShouldBe(["two chunks", "tied", "near"]);
        hits.Select(hit => hit.Rank).ShouldBe([1, 2, 3]);
        (await VectorAsync(store, Request(workspace), Vector(0), take: 1)).ShouldBe(["two chunks"]);
        await Should.ThrowAsync<ArgumentException>(() => store.Search.VectorAsync(Request(workspace), new float[2], 10, null, Ct));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.Search.VectorAsync(Request(workspace), Vector(0), 0, null, Ct));
        await Should.ThrowAsync<NotFoundException>(() => store.Search.LexicalAsync(Request(Unique("ws")), ["x"], 10, Ct));
    }

    [Fact]
    public async Task Vector_CandidateCap_ComparesOnlyTheMostRecentlyStoredChunksInScope()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.GetOrCreateAsync(workspace, "other", null, null, null, Ct);
        // Stored first but dated last: the cap follows storage order, not CreatedAt, which a caller may backdate.
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "stored first, exact", Start.AddHours(1)), Vector(0));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "stored second, far", Start), Vector(1));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "stored third, near", Start), Vector(0, 1, 0.5f));
        await AppendEmbeddedAsync(store, workspace, "other", Msg("bob", "other session, newest", Start), Vector(0));

        var inSession = Request(workspace, new MessageSearchScope.Session(session));
        async Task<List<string>> CappedAsync(MessageSearchRequest request, int cap) =>
            [.. (await store.Search.VectorAsync(request, Vector(0), 100, cap, Ct)).Select(hit => hit.Message.Content)];

        (await CappedAsync(inSession, 2)).ShouldBe(["stored third, near", "stored second, far"]);
        (await CappedAsync(inSession, 3)).ShouldBe(["stored first, exact", "stored third, near", "stored second, far"]);
        (await CappedAsync(Request(workspace), 1)).ShouldBe(["other session, newest"]);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.Search.VectorAsync(inSession, Vector(0), 10, 0, Ct));
    }

    [Fact]
    public async Task Vector_CandidateCap_CountsOnlyChunksThatPassTheFilter()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "older from bob"), Vector(0));
        await AppendEmbeddedAsync(store, workspace, session, Msg("bob", "newer from bob"), Vector(1));
        await AppendEmbeddedAsync(store, workspace, session, Msg("carol", "newest, from carol"), Vector(0));
        var byBob = FilterParser.Parse(new JsonObject { ["peer_id"] = "bob" }, ResourceKind.Message);

        // The newest chunk is filtered out first, so the one slot goes to the newest chunk that passes the filter.
        var hits = await store.Search.VectorAsync(Request(workspace, filter: byBob), Vector(0), 100, 1, Ct);

        hits.Select(hit => hit.Message.Content).ShouldBe(["newer from bob"]);
    }

    [Fact]
    public async Task Vector_PendingAndFailedChunks_BesideSyncedChunk_UseSyncedOnly()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
                [Msg("bob", "mixed", Start.AddMinutes(1)), Msg("bob", "synced only", Start.AddMinutes(2)), Msg("bob", "never synced", Start.AddMinutes(3))],
                Chunks: [["mixed far", "mixed pending", "mixed failed"], ["synced near"], ["never pending", "never failed"]]),
            Ct);
        var pending = (await store.Embeddings.ListPendingAsync(100_000, Ct)).Where(p => p.WorkspaceName == workspace).ToList();
        await store.Embeddings.SaveAsync(pending.Single(p => p.Content == "mixed far"), Vector(1), "test-model", Ct);
        await store.Embeddings.SaveAsync(pending.Single(p => p.Content == "synced near"), Vector(0, 1, 0.5f), "test-model", Ct);
        await store.Embeddings.MarkFailedAsync(pending.Single(p => p.Content == "mixed failed"), Ct);
        await store.Embeddings.MarkFailedAsync(pending.Single(p => p.Content == "never failed"), Ct);

        // "mixed" ranks by its one synced chunk (far), not by a pending or failed one; "never synced" is no candidate.
        (await VectorAsync(store, Request(workspace), Vector(0))).ShouldBe(["synced only", "mixed"]);
    }

    [Fact]
    public async Task List_TimeWindow_BoundsAndOrder()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        var t10 = Start.AddMinutes(10);
        var t15 = Start.AddMinutes(15);
        var t20 = Start.AddMinutes(20);
        await AppendAsync(store, workspace, session, new NewMessage("bob", "a1 at from", 3, new JsonObject { ["topic"] = "fruit" }, t10));
        var a2 = await AppendAsync(store, workspace, session, Msg("bob", "a2 tie", t15));
        await AppendAsync(store, workspace, session, Msg("bob", "a3 tie", t15));
        await AppendAsync(store, workspace, session, Msg("bob", "a4 at before", t20));
        await AppendAsync(store, workspace, session, Msg("bob", "a5 too early", Start.AddMinutes(5)));
        await AppendAsync(store, workspace, other, Msg("bob", "b1 tie", t15));
        var b2 = await AppendAsync(store, workspace, other, Msg("bob", "b2 tie", t15));

        // a2 and b2 tie on CreatedAt and Seq (2 in each session), so the public id orders them.
        string[] seq2 = string.CompareOrdinal(a2.PublicId, b2.PublicId) < 0 ? ["a2 tie", "b2 tie"] : ["b2 tie", "a2 tie"];
        string[] window = ["a1 at from", "b1 tie", .. seq2, "a3 tie"];
        string[] all = ["a5 too early", .. window, "a4 at before"];
        var request = Request(workspace);

        (await ListAsync(store, request, new MessageWindow.Time(t10, t20, false))).ShouldBe(window);
        (await ListAsync(store, request, new MessageWindow.Time(t10, t20, true))).ShouldBe(Reversed(window));
        (await ListAsync(store, request, new MessageWindow.Time(t10, t20, true), take: 2)).ShouldBe(Reversed(window).Take(2));
        (await ListAsync(store, request, new MessageWindow.Time(t10, t20, false), take: 1)).ShouldBe(["a1 at from"]);
        (await ListAsync(store, request, All())).ShouldBe(all);
        (await ListAsync(store, request, All(newestFirst: true))).ShouldBe(Reversed(all));
        (await ListAsync(store, request, new MessageWindow.Time(t15, null, false))).ShouldBe(["b1 tie", .. seq2, "a3 tie", "a4 at before"]);
        (await ListAsync(store, request, new MessageWindow.Time(null, t10, false))).ShouldBe(["a5 too early"]);
        (await ListAsync(store, request, new MessageWindow.Time(t20, t20, false))).ShouldBeEmpty();

        // The whole record, as the message store reads it.
        var record = (await store.Search.ListAsync(request, new MessageWindow.Time(t10, t15, false), 100, Ct)).Single();
        Describe(record).ShouldBe(Describe((await store.Messages.GetAsync(workspace, session, record.PublicId, Ct))!));
        record.Metadata["topic"]!.GetValue<string>().ShouldBe("fruit");
    }

    [Fact]
    public async Task List_SeqWindow_OneSessionInSeqOrder()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);

        // Dated out of arrival order: a Seq window follows Seq, not CreatedAt.
        int[] minutes = [50, 10, 40, 20, 30];
        foreach (var (minute, i) in minutes.Select((minute, i) => (minute, i)))
        {
            await AppendAsync(store, workspace, session, Msg("bob", $"seq {i + 1}", Start.AddMinutes(minute)));
            await AppendAsync(store, workspace, other, Msg("bob", $"other {i + 1}", Start.AddMinutes(minute)));
        }

        var request = Request(workspace);
        (await ListAsync(store, request, new MessageWindow.SeqRange(session, 2, 4, false))).ShouldBe(["seq 2", "seq 3", "seq 4"]);
        (await ListAsync(store, request, new MessageWindow.SeqRange(session, 2, 4, true))).ShouldBe(["seq 4", "seq 3", "seq 2"]);
        (await ListAsync(store, request, new MessageWindow.SeqRange(session, 2, 4, true), take: 2)).ShouldBe(["seq 4", "seq 3"]);
        (await ListAsync(store, request, new MessageWindow.SeqRange(session, 5, 5, false))).ShouldBe(["seq 5"]);
        (await ListAsync(store, request, new MessageWindow.SeqRange(session, 4, 2, false))).ShouldBeEmpty();
        (await ListAsync(store, request, WholeSession(other, newestFirst: true))).ShouldBe(["other 5", "other 4", "other 3", "other 2", "other 1"]);
        (await ListAsync(store, Request(workspace, new MessageSearchScope.Session(session)), new MessageWindow.SeqRange(session, 1, 2, false)))
            .ShouldBe(["seq 1", "seq 2"]);
    }

    [Fact]
    public async Task List_PeerPerspective_ExcludesOutsideMembership()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var never = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, never, null, null, null, Ct);

        // alice joins, leaves and rejoins; the membership windows are by arrival (Seq), whatever a message's CreatedAt.
        await AppendAsync(store, workspace, session, Msg("bob", "before joining", Start.AddMinutes(5)));
        clock.SetUtcNow(Start.AddMinutes(10));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendAsync(store, workspace, session, Msg("bob", "in the first window", Start.AddMinutes(10)));
        clock.SetUtcNow(Start.AddMinutes(20));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await AppendAsync(store, workspace, session, Msg("bob", "in the gap", Start.AddMinutes(25)));
        await AppendAsync(store, workspace, session, Msg("bob", "in the gap, dated inside the first window", Start.AddMinutes(12)));
        clock.SetUtcNow(Start.AddMinutes(30));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendAsync(store, workspace, session, Msg("bob", "in the second window", Start.AddMinutes(35)));
        await AppendAsync(store, workspace, never, Msg("bob", "never attended", Start.AddMinutes(35)));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        string[] visible = ["in the first window", "in the second window"];
        (await ListAsync(store, perspective, All())).ShouldBe(visible);
        (await ListAsync(store, perspective, All(newestFirst: true))).ShouldBe(Reversed(visible));
        (await ListAsync(store, perspective, new MessageWindow.Time(Start.AddMinutes(11), Start.AddMinutes(13), false))).ShouldBeEmpty();
        (await ListAsync(store, perspective, WholeSession(session))).ShouldBe(visible);
        (await ListAsync(store, perspective, WholeSession(session, newestFirst: true))).ShouldBe(Reversed(visible));
        (await ListAsync(store, perspective, new MessageWindow.SeqRange(session, 3, 4, false))).ShouldBeEmpty();
        (await ListAsync(store, perspective, WholeSession(never))).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective(Unique("nobody"))), All())).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace), All())).Count.ShouldBe(6);
    }

    [Fact]
    public async Task List_PeerPerspective_IncludesOwnMessages()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        clock.SetUtcNow(Start.AddMinutes(60));
        await AppendAsync(store, workspace, session, Msg("bob", "bob before alice", Start.AddMinutes(5)));

        // alice joins by sending: her own messages, a backdated one included, are hers; bob's earlier input is not.
        NewMessage[] batch =
        [
            Msg("bob", "bob earlier in alice's batch", Start.AddMinutes(6)),
            Msg("alice", "alice backdated", Start.AddMinutes(1)),
            Msg("bob", "bob after alice joined", Start.AddMinutes(7)),
        ];
        await store.Messages.AppendAsync(workspace, session, new MessageAppend(batch), Ct);
        await AppendAsync(store, workspace, session, Msg("alice", "alice again", Start.AddMinutes(8)));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await AppendAsync(store, workspace, session, Msg("bob", "bob after alice left", Start.AddMinutes(9)));

        var perspective = Request(workspace, new MessageSearchScope.PeerPerspective("alice"));
        string[] visible = ["alice backdated", "bob after alice joined", "alice again"];
        (await ListAsync(store, perspective, All())).ShouldBe(visible);
        (await ListAsync(store, perspective, WholeSession(session))).ShouldBe(visible);
        var mine = FilterParser.Parse(new JsonObject { ["peer_id"] = "alice" }, ResourceKind.Message);
        (await ListAsync(store, perspective with { Filter = mine }, All(newestFirst: true))).ShouldBe(["alice again", "alice backdated"]);
    }

    [Fact]
    public async Task List_FilterAndScopeCombine()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendAsync(store, workspace, session, Msg("bob", "an APPLE here", Start.AddMinutes(1)));
        await AppendAsync(store, workspace, session, Msg("bob", "a pear here", Start.AddMinutes(2)));
        await AppendAsync(store, workspace, session, Msg("bob", "apple again", Start.AddMinutes(3)));
        await AppendAsync(store, workspace, other, Msg("bob", "an apple elsewhere", Start.AddMinutes(4)));

        var appleInSession = FilterParser.Parse(
            new JsonObject { ["content"] = new JsonObject { ["icontains"] = "apple" }, ["session_id"] = session }, ResourceKind.Message);
        var appleElsewhere = FilterParser.Parse(
            new JsonObject { ["content"] = new JsonObject { ["icontains"] = "Apple" }, ["session_id"] = other }, ResourceKind.Message);
        var anyApple = FilterParser.Parse(
            new JsonObject { ["content"] = new JsonObject { ["icontains"] = "apple" } }, ResourceKind.Message);
        string[] inSession = ["an APPLE here", "apple again"];

        (await ListAsync(store, Request(workspace, filter: appleInSession), All())).ShouldBe(inSession);
        (await ListAsync(store, Request(workspace, filter: anyApple), All(newestFirst: true))).ShouldBe(["an apple elsewhere", "apple again", "an APPLE here"]);
        (await ListAsync(store, Request(workspace, filter: appleElsewhere), All())).ShouldBe(["an apple elsewhere"]);
        (await ListAsync(store, Request(workspace, new MessageSearchScope.Session(session), appleElsewhere), All())).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective("alice"), anyApple), All())).ShouldBe(inSession);
        (await ListAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective("alice"), appleElsewhere), WholeSession(other))).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace, filter: appleInSession), WholeSession(session, newestFirst: true))).ShouldBe(Reversed(inSession));
        (await ListAsync(store, Request(workspace, filter: appleInSession), WholeSession(other))).ShouldBeEmpty();
    }

    [Fact]
    public async Task List_SeqWindowSessionOutsideScope_Empty()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await AppendAsync(store, workspace, session, Msg("bob", "in scope"));
        await AppendAsync(store, workspace, other, Msg("bob", "out of scope"));

        (await ListAsync(store, Request(workspace, new MessageSearchScope.Session(session)), WholeSession(other))).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective("alice")), WholeSession(other))).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace), WholeSession(Unique("missing")))).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace, new MessageSearchScope.Session(session)), WholeSession(session))).ShouldBe(["in scope"]);
        (await ListAsync(store, Request(workspace, new MessageSearchScope.PeerPerspective("alice")), WholeSession(session))).ShouldBe(["in scope"]);
    }

    [Fact]
    public async Task List_DeletingSession_Excluded()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, deleting) = await NewSessionAsync(store);
        var kept = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, kept, null, null, null, Ct);
        await AppendAsync(store, workspace, deleting, Msg("bob", "in the deleted session", Start.AddMinutes(1)));
        await AppendAsync(store, workspace, kept, Msg("bob", "in the kept session", Start.AddMinutes(2)));

        await store.Deletion.BeginDeleteSessionAsync(workspace, deleting, Ct);

        foreach (var scope in new MessageSearchScope[]
        {
            new MessageSearchScope.Workspace(), new MessageSearchScope.PeerPerspective("bob"), new MessageSearchScope.Session(deleting),
        })
        {
            (await ListAsync(store, Request(workspace, scope), All())).ShouldAllBe(content => content == "in the kept session");
            (await ListAsync(store, Request(workspace, scope), WholeSession(deleting))).ShouldBeEmpty();
        }

        (await ListAsync(store, Request(workspace), All())).ShouldBe(["in the kept session"]);

        await store.Deletion.BeginDeleteSessionAsync(workspace, kept, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        (await ListAsync(store, Request(workspace), All())).ShouldBeEmpty();
        (await ListAsync(store, Request(workspace), WholeSession(kept))).ShouldBeEmpty();
    }

    [Fact]
    public async Task List_TakeBounds_Throw()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await AppendAsync(store, workspace, session, Msg("bob", "only"));

        foreach (MessageWindow window in new MessageWindow[] { All(), WholeSession(session) })
        {
            foreach (var take in new[] { int.MinValue, -1, 0, 101, int.MaxValue })
            {
                await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.Search.ListAsync(Request(workspace), window, take, Ct));
            }

            (await ListAsync(store, Request(workspace), window, take: 1)).ShouldBe(["only"]);
            (await ListAsync(store, Request(workspace), window, take: 100)).ShouldBe(["only"]);
        }
    }

    [Fact]
    public async Task List_SeqWindowNullSession_Throws()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await AppendAsync(store, workspace, session, Msg("bob", "only"));

        // A window without a session cannot be built, so no store sees one.
        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await store.Search.ListAsync(Request(workspace), new MessageWindow.SeqRange(null!, 1, 1, false), 1, Ct));
        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await store.Search.ListAsync(Request(workspace), WholeSession(session) with { SessionName = null! }, 1, Ct));
    }

    [Fact]
    public async Task List_MissingWorkspace_NotFound()
    {
        var (store, _) = await NewStoreAsync();
        var missing = Request(Unique("ws"));

        await Should.ThrowAsync<NotFoundException>(() => store.Search.ListAsync(missing, All(), 10, Ct));
        await Should.ThrowAsync<NotFoundException>(() => store.Search.ListAsync(missing, WholeSession(Unique("sess")), 10, Ct));
    }

    /// <summary>A record with every field, metadata as JSON (a <see cref="JsonObject"/> compares by reference).</summary>
    private static string Describe(MessageRecord message) =>
        $"{message.PublicId}|{message.WorkspaceName}|{message.SessionName}|{message.PeerName}|{message.Seq}|{message.Content}|{message.TokenCount}|{message.Metadata.ToJsonString()}|{message.CreatedAt:O}";

    private static string[] Reversed(IEnumerable<string> items) => [.. Enumerable.Reverse(items.ToArray())];
}
