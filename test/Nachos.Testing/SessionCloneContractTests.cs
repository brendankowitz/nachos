using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>What <see cref="ISessionStore.CloneAsync"/> copies, leaves behind and refuses, on both providers.</summary>
public abstract class SessionCloneContractTests : M3ContractTestBase
{
    [Fact]
    public async Task Clone_CopiesTheSessionThroughTheNamedMessage_WithNewIds()
    {
        var (store, clock) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var source = Unique("sess");
        await store.Sessions.GetOrCreateAsync(
            workspace, source, new JsonObject { ["topic"] = "tea" }, new JsonObject { ["summary"] = new JsonObject() }, null, Ct);
        var stored = await store.Messages.AppendAsync(
            workspace,
            source,
            new MessageAppend(
                [
                    new NewMessage("alice", "one", 1, new JsonObject { ["n"] = 1 }, Start.AddMinutes(-5)),
                    Msg("bob", "two"),
                    Msg("alice", "three"),
                ],
                Chunks: [["one"], ["two"], ["three"]]),
            Ct);
        await EmbedChunksAsync(store, new Dictionary<(string, int), float[]> { [(stored[0].PublicId, 0)] = Vector(0) });
        clock.Advance(TimeSpan.FromHours(1));

        var clone = await CloneAsync(store, workspace, source, stored[1].PublicId);

        clone.State.ShouldBe(LifecycleState.Active);
        clone.CreatedAt.ShouldBe(clock.GetUtcNow());
        clone.Metadata.ToJsonString().ShouldBe("{\"topic\":\"tea\"}");
        clone.Configuration.ContainsKey("summary").ShouldBeTrue();
        var copies = await MessagesAsync(store, workspace, clone.Name);
        copies.Select(m => (m.Seq, m.PeerName, m.Content, m.TokenCount, m.Metadata.ToJsonString(), m.CreatedAt))
            .ShouldBe(stored.Take(2).Select(m => (m.Seq, m.PeerName, m.Content, m.TokenCount, m.Metadata.ToJsonString(), m.CreatedAt)));
        copies.Select(m => m.PublicId).Intersect(stored.Select(m => m.PublicId)).ShouldBeEmpty();

        // The synced vector came along; the pending chunk is still pending, and nothing was queued.
        var request = new MessageSearchRequest(workspace, new MessageSearchScope.Session(clone.Name), null);
        (await store.Search.VectorAsync(request, Vector(0), 10, null, Ct)).Select(hit => hit.Message.Content).ShouldBe(["one"]);
        (await store.Embeddings.ListPendingAsync(1000, Ct))
            .Count(pending => pending.SourceId == copies[1].PublicId).ShouldBe(1);
        (await AcquireAsync(store, WorkTaskType.Representation)).ShouldBeNull();

        // Its own session from here: the next message takes the next Seq, and the source is as it was.
        var next = await store.Messages.AppendAsync(workspace, clone.Name, [Msg("bob", "new")], null, Ct);
        next.Single().Seq.ShouldBe(3);
        (await MessagesAsync(store, workspace, source)).Select(m => m.Content).ShouldBe(["one", "two", "three"]);
    }

    [Fact]
    public async Task Clone_ShowsNoMemberMoreThanTheSourceDid()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await SayAsync(store, workspace, source, "heron before anyone");
        await store.Sessions.AddPeersAsync(workspace, source, Members("stays", "leaves", "returns", "goes"), Ct);
        await SayAsync(store, workspace, source, "heron with all three");
        await store.Sessions.RemovePeersAsync(workspace, source, ["leaves", "returns"], Ct);
        await SayAsync(store, workspace, source, "heron while two are away");
        await store.Sessions.AddPeersAsync(workspace, source, Members("returns"), Ct);
        var cut = await SayAsync(store, workspace, source, "heron last copied");
        // "late" joins past the message that follows the cut, so its window starts beyond what is copied.
        await SayAsync(store, workspace, source, "heron after the cut");
        await store.Sessions.AddPeersAsync(workspace, source, Members("late"), Ct);
        await SayAsync(store, workspace, source, "heron after the cut");
        await store.Sessions.RemovePeersAsync(workspace, source, ["goes"], Ct);
        for (var visit = 0; visit < 2; visit++)
        {
            await store.Sessions.AddPeersAsync(workspace, source, Members("visits"), Ct);
            await SayAsync(store, workspace, source, "heron after the cut");
            await store.Sessions.RemovePeersAsync(workspace, source, ["visits"], Ct);
        }

        var clone = (await CloneAsync(store, workspace, source, cut.PublicId)).Name;

        foreach (var peer in new[] { "stays", "leaves", "returns", "late", "goes", "visits" })
        {
            var inSource = await VisibleAsync(store, workspace, peer, source);
            var inClone = await VisibleAsync(store, workspace, peer, clone);
            inClone.ShouldBe(inSource.Where(content => content != "heron after the cut"), ignoreOrder: true, peer);
        }

        // Membership of the clone's future is the source's current one.
        await store.Messages.AppendAsync(workspace, clone, [Msg("bot", "heron new in the clone")], null, Ct);
        foreach (var (peer, sees) in new[] { ("stays", true), ("leaves", false), ("returns", true), ("late", true), ("goes", false), ("visits", false) })
        {
            (await VisibleAsync(store, workspace, peer, clone)).Contains("heron new in the clone").ShouldBe(sees, peer);
        }
    }

    [Fact]
    public async Task Clone_MoreMessagesThanTheLimit_IsRefusedAndCreatesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        var first = await SayAsync(store, workspace, source, "one");
        await SayAsync(store, workspace, source, "two");
        await SayAsync(store, workspace, source, "three");

        var refused = await Should.ThrowAsync<NachosValidationException>(
            () => store.Sessions.CloneAsync(workspace, new SessionClone(source, "copy", null, 2), Ct));

        refused.Message.ShouldContain("Nachos:Clone:MaxMessages");
        refused.Message.ShouldContain("2");
        (await store.Sessions.GetAsync(workspace, "copy", Ct)).ShouldBeNull();
        (await store.Sessions.CloneAsync(workspace, new SessionClone(source, "copy", first.PublicId, 2), Ct)).Name.ShouldBe("copy");
    }

    [Fact]
    public async Task Clone_OfAnEmptySession_IsEmptyAndTakesSeqOne()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, source, Members("alice"), Ct);

        var clone = (await CloneAsync(store, workspace, source)).Name;

        (await MessagesAsync(store, workspace, clone)).ShouldBeEmpty();
        (await store.Sessions.IsActiveMemberAsync(workspace, clone, "alice", Ct)).ShouldBeTrue();
        (await SayAsync(store, workspace, clone, "one")).Seq.ShouldBe(1);
    }

    [Fact]
    public async Task Clone_RefusesAMissingSourceOrMessage_ATakenName_AndASessionBeingDeleted()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        var elsewhere = await SayAsync(store, workspace, other, "elsewhere");

        await Should.ThrowAsync<NotFoundException>(() => CloneAsync(store, workspace, Unique("missing")));
        await Should.ThrowAsync<NotFoundException>(() => CloneAsync(store, workspace, source, elsewhere.PublicId));
        await Should.ThrowAsync<ConflictException>(
            () => store.Sessions.CloneAsync(workspace, new SessionClone(source, other, null, 10), Ct));
        (await MessagesAsync(store, workspace, other)).Count.ShouldBe(1);

        await store.Deletion.BeginDeleteSessionAsync(workspace, source, Ct);
        await ShouldConflictAsync(() => CloneAsync(store, workspace, source), "session is being deleted");
    }

    [Fact]
    public async Task Clone_StoresItsIdempotencyRecordWithTheSession_AndASecondUseCreatesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await SayAsync(store, workspace, source, "one");
        var key = Unique("key");
        var hash = new string('a', 64);
        var write = new SessionIdempotencyWrite(key, hash, 201, session => session.Name, TimeSpan.FromHours(1));

        await store.Sessions.CloneAsync(workspace, new SessionClone(source, "first", null, 10) { Idempotency = write }, Ct);

        var record = (await store.Idempotency.TryGetAsync(workspace, key, Ct)).ShouldNotBeNull();
        (record.RequestHash, record.ResponseStatus, record.ResponseBody).ShouldBe((hash, 201, "first"));
        await Should.ThrowAsync<IdempotencyDuplicateException>(
            () => store.Sessions.CloneAsync(workspace, new SessionClone(source, "second", null, 10) { Idempotency = write }, Ct));
        (await store.Sessions.GetAsync(workspace, "second", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Clone_WhileMessagesArrive_IsAlwaysAWholePrefix()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await SayAsync(store, workspace, source, "0");

        for (var round = 0; round < 10; round++)
        {
            var append = store.Messages.AppendAsync(
                workspace, source, [Msg("alice", $"{round}a"), Msg("alice", $"{round}b")], null, Ct);
            var cloning = CloneAsync(store, workspace, source);
            await Task.WhenAll(append, cloning);

            var copies = await MessagesAsync(store, workspace, (await cloning).Name);
            var all = await MessagesAsync(store, workspace, source);
            (copies.Count % 2).ShouldBe(1, "a batch is copied whole or not at all");
            copies.Select(m => m.Content).ShouldBe(all.Take(copies.Count).Select(m => m.Content));
        }
    }

    private static Task<SessionRecord> CloneAsync(IMemoryStore store, string workspace, string source, string? through = null) =>
        store.Sessions.CloneAsync(workspace, new SessionClone(source, Unique("clone"), through, 1000), Ct);

    private static async Task<MessageRecord> SayAsync(IMemoryStore store, string workspace, string session, string content) =>
        (await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg("bot", content)], Chunks: [[content]]), Ct)).Single();

    private static async Task<IReadOnlyList<MessageRecord>> MessagesAsync(IMemoryStore store, string workspace, string session) =>
        await store.Messages.ListRangeAsync(workspace, session, 1, long.MaxValue, Ct);

    private static async Task<List<string>> VisibleAsync(IMemoryStore store, string workspace, string peer, string session) =>
        [.. (await store.Search.LexicalAsync(
                new MessageSearchRequest(workspace, new MessageSearchScope.PeerPerspective(peer), null), ["heron"], 100, Ct))
            .Where(hit => hit.Message.SessionName == session)
            .Select(hit => hit.Message.Content)];
}
