using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Shouldly;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary>A Seq range read tests only the messages of its range, and returns what testing every message would.</summary>
public sealed class InMemorySeqRangeReadTests
{
    private const string W = "w";

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] Sessions = ["s1", "s2", "deleting", "never", "missing"];

    private static readonly string[] Peers = ["alice", "bob", "carol", "nobody"];

    private static CancellationToken Ct => CancellationToken.None;

    private static FilterNode.Field Eq(string column, string value) => new(column, FilterOp.Eq, JsonValue.Create(value));

    private static Dictionary<string, SessionPeerConfig> Members(params string[] peers) => peers.ToDictionary(peer => peer, _ => new SessionPeerConfig());

    /// <summary>
    /// Bob and alice talk in every session; carol, who joins, leaves and rejoins twice in s1, joins s2 late and stays out of
    /// "never". CreatedAt runs against Seq.
    /// </summary>
    private static async Task<InMemoryMemoryStore> StoreAsync()
    {
        var store = new InMemoryMemoryStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync(W, null, null, Ct);
        foreach (var session in Sessions[..^1])
        {
            await store.Sessions.GetOrCreateAsync(W, session, null, null, Members("alice", "bob"), Ct);
            for (var i = 1; i <= 12; i++)
            {
                switch (session, i)
                {
                    case ("s1", 3 or 7 or 11) or ("s2", 5) or ("deleting", 1):
                        await store.Sessions.AddPeersAsync(W, session, Members("carol"), Ct);
                        break;
                    case ("s1", 5 or 9):
                        await store.Sessions.RemovePeersAsync(W, session, ["carol"], Ct);
                        break;
                }

                await store.Messages.AppendAsync(W, session, new MessageAppend([
                    new NewMessage(i % 3 == 0 ? "bob" : "alice", $"{session} {i} {(i % 2 == 0 ? "even" : "odd")}", 1,
                        new JsonObject { ["n"] = i }, Start.AddMinutes(-i))]), Ct);
            }
        }

        // Carol's own message is visible to her outside her windows; appending would open one, so it is seeded.
        await store.Sessions.RemovePeersAsync(W, "s1", ["carol"], Ct);
        store.SeedMessage(W, "s1", "own", "carol", "s1 13 odd", 1, Start, []);
        await store.Messages.AppendAsync(W, "s1", new MessageAppend([new NewMessage("bob", "s1 14 even", 1, null, Start)]), Ct);
        await store.Deletion.BeginDeleteSessionAsync(W, "deleting", Ct);
        return store;
    }

    [Fact]
    public async Task ListAsync_SeqRange_ReturnsWhatMatchingEverythingFirstWould()
    {
        var store = await StoreAsync();
        MessageSearchScope[] scopes =
        [
            new MessageSearchScope.Workspace(),
            .. Sessions.Select(session => new MessageSearchScope.Session(session)),
            .. Peers.Select(peer => new MessageSearchScope.PeerPerspective(peer)),
        ];
        FilterNode?[] filters =
        [
            null,
            Eq(FilterColumns.PeerId, "alice"),
            Eq(FilterColumns.SessionId, "s2"),
            new FilterNode.Field(FilterColumns.Content, FilterOp.Contains, JsonValue.Create("even")),
            new FilterNode.Not([Eq(FilterColumns.PeerId, "alice")]),
            new FilterNode.MetadataPath(["n"], FilterOp.Gte, JsonValue.Create(6)),
        ];
        (long From, long To)[] ranges =
            [(1, long.MaxValue), (0, 0), (long.MinValue, 2), (3, 8), (4, 4), (9, 14), (14, 15), (15, 20), (8, 3), (long.MinValue, long.MaxValue)];

        var nonEmpty = 0;
        foreach (var scope in scopes)
        {
            foreach (var filter in filters)
            {
                // The reference: every message in scope that matches, through the Time window, which has no range.
                var everything = await store.Search.ListAsync(
                    new MessageSearchRequest(W, scope, filter), new MessageWindow.Time(null, null, NewestFirst: false), 100, Ct);
                everything.Count.ShouldBeLessThan(100, "the reference read must not be cut");
                foreach (var session in Sessions)
                {
                    foreach (var (from, to) in ranges)
                    {
                        var expected = everything
                            .Where(m => m.SessionName == session && m.Seq >= from && m.Seq <= to)
                            .OrderBy(m => m.Seq).Select(Describe).ToList();
                        nonEmpty += expected.Count > 0 ? 1 : 0;
                        foreach (var newestFirst in new[] { false, true })
                        {
                            foreach (var take in new[] { 2, 100 })
                            {
                                var read = await store.Search.ListAsync(
                                    new MessageSearchRequest(W, scope, filter),
                                    new MessageWindow.SeqRange(session, from, to, newestFirst),
                                    take,
                                    Ct);
                                read.Select(Describe).ShouldBe(
                                    (newestFirst ? expected.AsEnumerable().Reverse() : expected).Take(take),
                                    $"{scope}, filter {Array.IndexOf(filters, filter)}, {session} {from}..{to}, newest first: {newestFirst}, take {take}");
                            }
                        }
                    }
                }
            }
        }

        nonEmpty.ShouldBeGreaterThan(100);

        static string Describe(MessageRecord m) =>
            $"{m.PublicId}|{m.SessionName}|{m.Seq}|{m.PeerName}|{m.Content}|{m.CreatedAt:O}|{m.Metadata.ToJsonString()}";
    }

    [Fact]
    public async Task ListAsync_SeqRange_ReturnsNothing_WhileTheWorkspaceIsBeingDeleted()
    {
        // Seeded inactive, because a workspace with an active session cannot be deleted. The session itself is not being deleted.
        var store = new InMemoryMemoryStore(TimeProvider.System);
        store.SeedWorkspace(W, Start, []);
        store.SeedPeer(W, "alice", Start, []);
        store.SeedSession(W, "s1", Start, isActive: false, []);
        store.SeedMember(W, "s1", "alice", active: true);
        store.SeedMessage(W, "s1", "m1", "alice", "hello", 1, Start, []);
        MessageSearchScope[] scopes =
            [new MessageSearchScope.Workspace(), new MessageSearchScope.Session("s1"), new MessageSearchScope.PeerPerspective("alice")];

        foreach (var scope in scopes)
        {
            (await ReadAsync(scope)).Count.ShouldBe(1, scope.ToString());
        }

        await store.Deletion.BeginDeleteWorkspaceAsync(W, Ct);

        foreach (var scope in scopes)
        {
            (await ReadAsync(scope)).ShouldBeEmpty(scope.ToString());
        }

        Task<IReadOnlyList<MessageRecord>> ReadAsync(MessageSearchScope scope) => store.Search.ListAsync(
            new MessageSearchRequest(W, scope, null), new MessageWindow.SeqRange("s1", 1, 100, NewestFirst: false), 100, Ct);
    }

    /// <summary>The filter's second branch throws on any message its first does not accept, so it shows which were tested.</summary>
    [Fact]
    public async Task ListAsync_SeqRange_TestsNoMessageOutsideTheRange()
    {
        var store = await StoreAsync();
        var filter = new FilterNode.Or([
            new FilterNode.Field(FilterColumns.Content, FilterOp.In, new JsonArray("s1 3 odd", "s1 4 even")),
            Eq("NoSuchColumn", "x"),
        ]);
        var request = new MessageSearchRequest(W, new MessageSearchScope.PeerPerspective("alice"), filter);

        (await store.Search.ListAsync(request, new MessageWindow.SeqRange("s1", 3, 4, NewestFirst: false), 100, Ct))
            .Select(m => m.Content).ShouldBe(["s1 3 odd", "s1 4 even"]);
        (await store.Search.ListAsync(request, new MessageWindow.SeqRange("missing", 1, 100, NewestFirst: false), 100, Ct)).ShouldBeEmpty();

        await Should.ThrowAsync<Exception>(() =>
            store.Search.ListAsync(request, new MessageWindow.SeqRange("s1", 3, 5, NewestFirst: false), 100, Ct));
    }
}
