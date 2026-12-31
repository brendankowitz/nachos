using System.Collections.Concurrent;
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
        (await store.Embeddings.ListPendingAsync(100_000, Ct))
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Clone_OfARandomHistory_ShowsTheSameAtEveryCut(int seed)
    {
        var random = new Random(seed);
        var (store, clock) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        string[] peers = ["a", "b", "c", "d"];
        var said = new List<MessageRecord> { await SayAsync(store, workspace, source, "heron 0") };
        for (var step = 0; step < 45; step++)
        {
            clock.Advance(TimeSpan.FromSeconds(random.Next(0, 3)));
            var peer = peers[random.Next(peers.Length)];
            switch (random.Next(4))
            {
                case 0:
                    await store.Sessions.AddPeersAsync(workspace, source, Members(peer), Ct);
                    break;
                case 1:
                    if (await store.Sessions.IsActiveMemberAsync(workspace, source, peer, Ct))
                    {
                        await store.Sessions.RemovePeersAsync(workspace, source, [peer], Ct);
                    }

                    break;
                case 2:
                    said.Add(await SayAsync(store, workspace, source, $"heron {said.Count}"));
                    break;
                default:
                    var text = $"heron {said.Count}";
                    said.Add((await store.Messages.AppendAsync(
                        workspace, source, new MessageAppend([Msg(peer, text)], Chunks: [[text]]), Ct)).Single());
                    break;
            }
        }

        var bySource = new Dictionary<string, List<string>>();
        var active = new Dictionary<string, bool>();
        foreach (var peer in peers)
        {
            bySource[peer] = await VisibleAsync(store, workspace, peer, source);
            active[peer] = await store.Sessions.IsActiveMemberAsync(workspace, source, peer, Ct);
        }

        for (var cut = 0; cut < said.Count; cut += 1 + random.Next(4))
        {
            var clone = (await CloneAsync(store, workspace, source, said[cut].PublicId)).Name;
            var kept = said.Take(cut + 1).Select(m => m.Content).ToHashSet();
            await store.Messages.AppendAsync(
                workspace, clone, new MessageAppend([Msg("bot", "heron new")], Chunks: [["heron new"]]), Ct);
            foreach (var peer in peers)
            {
                var expected = bySource[peer].Where(kept.Contains).ToList();
                if (active[peer])
                {
                    expected.Add("heron new");
                }

                (await VisibleAsync(store, workspace, peer, clone)).ShouldBe(expected, ignoreOrder: true, $"cut {cut} peer {peer}");
                (await store.Sessions.IsActiveMemberAsync(workspace, clone, peer, Ct)).ShouldBe(active[peer]);
            }

            // A clone of a clone, and later membership changes in it, work as in any session.
            var second = (await CloneAsync(store, workspace, clone)).Name;
            await store.Sessions.AddPeersAsync(workspace, second, Members(peers), Ct);
            await store.Sessions.RemovePeersAsync(workspace, second, peers, Ct);
            foreach (var peer in peers)
            {
                (await VisibleAsync(store, workspace, peer, second))
                    .ShouldBe(await VisibleAsync(store, workspace, peer, clone), ignoreOrder: true);
            }
        }
    }

    [Fact]
    public async Task Clone_WithOneKeyManyTimesAtOnce_MakesOne_AndAFailedResponseLeavesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await SayAsync(store, workspace, source, "one");
        for (var round = 0; round < 5; round++)
        {
            var write = new SessionIdempotencyWrite(Unique("key"), new string('a', 64), 201, s => s.Name, TimeSpan.FromHours(1));
            var attempts = Enumerable.Range(0, 8).Select(i => Task.Run(() => store.Sessions.CloneAsync(
                workspace, new SessionClone(source, $"race-{round}-{i}", null, 100) { Idempotency = write }, Ct))).ToArray();
            await Should.ThrowAsync<IdempotencyDuplicateException>(() => Task.WhenAll(attempts));

            attempts.Count(t => t.IsCompletedSuccessfully).ShouldBe(1);
            attempts.Where(t => t.IsFaulted).ShouldAllBe(t => t.Exception!.InnerException is IdempotencyDuplicateException);
        }

        var bad = new SessionIdempotencyWrite(
            "bad", new string('a', 64), 201, _ => throw new InvalidOperationException("boom"), TimeSpan.FromHours(1));
        await Should.ThrowAsync<InvalidOperationException>(
            () => store.Sessions.CloneAsync(workspace, new SessionClone(source, "bad", null, 100) { Idempotency = bad }, Ct));
        (await store.Sessions.GetAsync(workspace, "bad", Ct)).ShouldBeNull();
        (await store.Idempotency.TryGetAsync(workspace, "bad", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Clone_AmongAppendsMembershipChangesAndDeletions_NeverFails()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await SayAsync(store, workspace, source, "one");
        var failures = new ConcurrentBag<string>();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);
            for (var i = 0; i < 30; i++)
            {
                var name = $"copy-{worker}-{i}";
                var peer = $"p{random.Next(6)}";
                try
                {
                    switch (random.Next(5))
                    {
                        case 0:
                            var write = new SessionIdempotencyWrite(name, new string('a', 64), 201, s => s.Name, TimeSpan.FromHours(1));
                            await store.Sessions.CloneAsync(workspace, new SessionClone(source, name, null, 5000) { Idempotency = write }, Ct);
                            break;
                        case 1:
                            await store.Messages.AppendAsync(workspace, source, [Msg(peer, "x")], null, Ct);
                            break;
                        case 2:
                            await store.Sessions.AddPeersAsync(workspace, source, Members(peer), Ct);
                            break;
                        case 3:
                            await store.Sessions.CloneAsync(workspace, new SessionClone(source, name, null, 5000), Ct);
                            await store.Deletion.BeginDeleteSessionAsync(workspace, name, Ct);
                            break;
                        default:
                            await store.Sessions.RemovePeersAsync(workspace, source, [peer], Ct);
                            break;
                    }
                }
                catch (Exception ex) when (ex is ConflictException or NotFoundException)
                {
                }
                catch (Exception ex)
                {
                    failures.Add(ex.ToString());
                }
            }
        })));

        failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task Clone_QueuesItsWaitingChunksBehindThoseThatAlreadyWait()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        var (other, session) = await NewSessionAsync(store);
        await SayAsync(store, workspace, source, "older");
        clock.Advance(TimeSpan.FromMinutes(1));
        await SayAsync(store, other, session, "waiting");
        clock.Advance(TimeSpan.FromMinutes(1));

        var clone = (await CloneAsync(store, workspace, source)).Name;

        var copied = (await MessagesAsync(store, workspace, clone)).Single().PublicId;
        var waiting = (await MessagesAsync(store, other, session)).Single().PublicId;
        var queue = (await store.Embeddings.ListPendingAsync(100_000, 0, Ct)).Select(item => item.SourceId).ToList();
        queue.IndexOf(waiting).ShouldBeGreaterThanOrEqualTo(0);
        queue.IndexOf(waiting).ShouldBeLessThan(queue.IndexOf(copied));
    }

    [Fact]
    public async Task Clone_BoundToAnEarlierSourceOfTheSameName_IsRefused()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        var created = (await store.Sessions.GetAsync(workspace, source, Ct))!.CreatedAt;
        var write = new SessionIdempotencyWrite(Unique("key"), new string('a', 64), 201, s => s.Name, TimeSpan.FromHours(1))
        {
            SessionCreatedAt = created.AddTicks(-1),
        };

        await Should.ThrowAsync<NotFoundException>(
            () => store.Sessions.CloneAsync(workspace, new SessionClone(source, "copy", null, 10) { Idempotency = write }, Ct));
        (await store.Sessions.GetAsync(workspace, "copy", Ct)).ShouldBeNull();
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
                new MessageSearchRequest(workspace, new MessageSearchScope.PeerPerspective(peer), null), ["heron"], 100_000, Ct))
            .Where(hit => hit.Message.SessionName == session)
            .Select(hit => hit.Message.Content)];
}
