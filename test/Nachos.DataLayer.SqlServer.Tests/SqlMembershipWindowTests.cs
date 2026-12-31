using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Schema;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// The SQL Server side of <c>Seq</c>-based membership windows (spec §9.4, entries 18–19): the fence that keeps a session
/// written by an earlier build on its timestamp windows for the messages it already had, the <c>JoinedAt</c>/<c>LeftAt</c>
/// projection that writers still maintain, the additive upgrade, and the purge. The roster timestamps do not define
/// post-fence history, but <c>LeftAt</c> still guards open windows: a native leave or rejoin discards an open window
/// left behind by an earlier build's leave rather than guessing its end.
/// </summary>
[Collection(SqlServerDockerGroup.Name)]
public sealed partial class SqlMembershipWindowTests(SqlServerFixture fixture)
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static DateTimeOffset At(int minutes) => T0.AddMinutes(minutes);

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static NewMessage Msg(string peer, string content, DateTimeOffset? createdAt = null) => new(peer, content, 1, null, createdAt);

    private static Dictionary<string, SessionPeerConfig> Members(string name, bool observeOthers = false) =>
        new() { [name] = new SessionPeerConfig(ObserveOthers: observeOthers ? true : null) };

    private async Task<(SqlTestDatabase Database, IMemoryStore Store, FakeTimeProvider Clock)> NewStoreAsync()
    {
        var database = await SqlTestDatabase.GetAsync(fixture, "membership-windows");
        var clock = new FakeTimeProvider(T0);
        return (database, database.CreateStore(clock), clock);
    }

    /// <summary>The contents <paramref name="peer"/> finds for <paramref name="term"/>, ordinal-sorted (rank order is not under test).</summary>
    private static async Task<List<string>> SeenByAsync(IMemoryStore store, string workspace, string peer, string term) =>
        [.. (await store.Search.LexicalAsync(
                new MessageSearchRequest(workspace, new MessageSearchScope.PeerPerspective(peer), null), [term], 100, Ct))
            .Select(hit => hit.Message.Content)
            .Order(StringComparer.Ordinal)];

    private static async Task ExecuteAsync(SqlTestDatabase database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(SqlTestDatabase database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(Ct);
        return result is DBNull ? null : result;
    }

    /// <summary>The <c>SessionPeers</c> row of <paramref name="peer"/> in <paramref name="session"/>, as (JoinedAt, LeftAt).</summary>
    private static async Task<(DateTimeOffset JoinedAt, DateTimeOffset? LeftAt)> ProjectionAsync(
        SqlTestDatabase database, string workspace, string session, string peer)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT sp.JoinedAt, sp.LeftAt
            FROM dbo.SessionPeers AS sp
            JOIN dbo.Workspaces AS w ON w.Id = sp.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = sp.SessionId
            JOIN dbo.Peers AS p ON p.Id = sp.PeerId
            WHERE w.Name = @workspace AND s.Name = @session AND p.Name = @peer
            """,
            connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@session", session);
        command.Parameters.AddWithValue("@peer", peer);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return (reader.GetDateTimeOffset(0), reader.IsDBNull(1) ? null : reader.GetDateTimeOffset(1));
    }

    /// <summary>What a build without window history does when a former member rejoins: rewrites the row, writes no window.</summary>
    private static Task OldStyleRejoinAsync(SqlTestDatabase database, string workspace, string session, string peer, DateTimeOffset joinedAt) =>
        RosterAsync(database, workspace, session, peer, joinedAt, leftAt: null);

    /// <summary>What a build without window history does when a member leaves: stamps <c>LeftAt</c>, closes no window.</summary>
    private static Task OldStyleLeaveAsync(SqlTestDatabase database, string workspace, string session, string peer, DateTimeOffset leftAt) =>
        ExecuteAsync(
            database,
            """
            UPDATE sp SET LeftAt = @leftAt
            FROM dbo.SessionPeers AS sp
            JOIN dbo.Workspaces AS w ON w.Id = sp.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = sp.SessionId
            JOIN dbo.Peers AS p ON p.Id = sp.PeerId
            WHERE w.Name = @workspace AND s.Name = @session AND p.Name = @peer AND sp.LeftAt IS NULL
            """,
            ("@leftAt", leftAt),
            ("@workspace", workspace),
            ("@session", session),
            ("@peer", peer));

    /// <summary>Overwrites the roster row of <paramref name="peer"/>, as only a build without window history writes it.</summary>
    private static Task RosterAsync(
        SqlTestDatabase database, string workspace, string session, string peer, DateTimeOffset joinedAt, DateTimeOffset? leftAt) =>
        ExecuteAsync(
            database,
            """
            UPDATE sp SET JoinedAt = @joinedAt, LeftAt = @leftAt
            FROM dbo.SessionPeers AS sp
            JOIN dbo.Workspaces AS w ON w.Id = sp.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = sp.SessionId
            JOIN dbo.Peers AS p ON p.Id = sp.PeerId
            WHERE w.Name = @workspace AND s.Name = @session AND p.Name = @peer
            """,
            ("@joinedAt", joinedAt),
            ("@leftAt", (object?)leftAt ?? DBNull.Value),
            ("@workspace", workspace),
            ("@session", session),
            ("@peer", peer));

    /// <summary>
    /// Turns a session this build wrote into one an earlier build left: unfenced, with no window and no frozen copy, and
    /// <paramref name="roster"/> as its timestamp membership. Its messages keep their <c>Seq</c> and <c>CreatedAt</c>.
    /// </summary>
    private static async Task AsAnEarlierBuildLeftItAsync(
        SqlTestDatabase database,
        string workspace,
        string session,
        params (string Peer, DateTimeOffset JoinedAt, DateTimeOffset? LeftAt)[] roster)
    {
        await ExecuteAsync(
            database,
            """
            DECLARE @s BIGINT = (
                SELECT s.Id FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId
                WHERE w.Name = @workspace AND s.Name = @session);
            DELETE dbo.SessionPeerWindows WHERE SessionId = @s;
            UPDATE dbo.SessionPeers SET LegacyJoinedAt = NULL, LegacyLeftAt = NULL WHERE SessionId = @s;
            UPDATE dbo.Sessions SET MembershipFenceSeq = NULL WHERE Id = @s;
            """,
            ("@workspace", workspace),
            ("@session", session));
        foreach (var (peer, joinedAt, leftAt) in roster)
        {
            await RosterAsync(database, workspace, session, peer, joinedAt, leftAt);
        }
    }

    /// <summary>The windows of <paramref name="peer"/> in <paramref name="session"/>, by <c>FromSeq</c>.</summary>
    private static async Task<List<(long FromSeq, long? ToSeq)>> WindowsAsync(
        SqlTestDatabase database, string workspace, string session, string peer)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT r.FromSeq, r.ToSeq
            FROM dbo.SessionPeerWindows AS r
            JOIN dbo.Workspaces AS w ON w.Id = r.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = r.SessionId
            JOIN dbo.Peers AS p ON p.Id = r.PeerId
            WHERE w.Name = @workspace AND s.Name = @session AND p.Name = @peer
            ORDER BY r.FromSeq
            """,
            connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@session", session);
        command.Parameters.AddWithValue("@peer", peer);
        var windows = new List<(long, long?)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            windows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1)));
        }

        return windows;
    }

    /// <summary>The frozen timestamp membership of <paramref name="peer"/>, as (LegacyJoinedAt, LegacyLeftAt).</summary>
    private static async Task<(DateTimeOffset? JoinedAt, DateTimeOffset? LeftAt)> FrozenAsync(
        SqlTestDatabase database, string workspace, string session, string peer)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT sp.LegacyJoinedAt, sp.LegacyLeftAt
            FROM dbo.SessionPeers AS sp
            JOIN dbo.Workspaces AS w ON w.Id = sp.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = sp.SessionId
            JOIN dbo.Peers AS p ON p.Id = sp.PeerId
            WHERE w.Name = @workspace AND s.Name = @session AND p.Name = @peer
            """,
            connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@session", session);
        command.Parameters.AddWithValue("@peer", peer);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return (reader.IsDBNull(0) ? null : reader.GetDateTimeOffset(0), reader.IsDBNull(1) ? null : reader.GetDateTimeOffset(1));
    }

    /// <summary>Claims and completes every due representation item, returning each message's snapshotted observers.</summary>
    private static async Task<Dictionary<string, IReadOnlyList<string>>> DrainObserversAsync(IMemoryStore store)
    {
        var observers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        while (await store.WorkQueue.TryAcquireAsync(
                   "w",
                   new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = WorkBatchPolicy.Immediate },
                   Lease,
                   Ct) is { } lease)
        {
            foreach (var item in lease.Items)
            {
                observers.Add(item.MessageId.ShouldNotBeNull(), RepresentationPayload.Read(item.Payload).Observers);
            }

            await store.WorkQueue.CompleteAsync(lease, Ct);
        }

        return observers;
    }

    private static async Task<string> SayAsync(
        IMemoryStore store, string workspace, string session, string peer, string content, DateTimeOffset? createdAt = null) =>
        (await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg(peer, content, createdAt)], Derive: [DeriveIntent.Derive]), Ct))
        .Single().PublicId;

    private static async Task<List<string>> ActiveMembersAsync(IMemoryStore store, string workspace, string session) =>
        [.. (await store.Sessions.ListPeersAsync(workspace, session, new PageRequest(), Ct)).Items.Select(peer => peer.Name).Order(StringComparer.Ordinal)];

    private static Task<object?> WindowCountAsync(SqlTestDatabase database, string workspace, string? session = null) =>
        ScalarAsync(
            database,
            """
            SELECT COUNT(*) FROM dbo.SessionPeerWindows AS r
            WHERE r.WorkspaceId = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace)
              AND (@session IS NULL OR r.SessionId = (SELECT s.Id FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId WHERE w.Name = @workspace AND s.Name = @session))
            """,
            ("@workspace", workspace),
            ("@session", (object?)session ?? DBNull.Value));

    [Fact]
    public async Task OldStyleRejoin_AfterTheFence_GrantsNoVisibilityAndNoObservation()
    {
        var (database, store, clock) = await NewStoreAsync();
        await database.ResetQueueAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        clock.SetUtcNow(At(10));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", observeOthers: true), Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "otter in the window")]), Ct);
        clock.SetUtcNow(At(20));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "otter in the gap", At(25))]), Ct);

        await OldStyleRejoinAsync(database, workspace, session, "alice", T0);
        var after = await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg("bob", "otter after the old-style rejoin")], Derive: [DeriveIntent.Derive]), Ct);

        (await SeenByAsync(store, workspace, "alice", "otter")).ShouldBe(["otter in the window"]);
        var lease = (await store.WorkQueue.TryAcquireAsync(
                "w",
                new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = WorkBatchPolicy.Immediate },
                Lease,
                Ct))
            .ShouldNotBeNull();
        var item = lease.Items.ShouldHaveSingleItem();
        item.MessageId.ShouldBe(after.Single().PublicId);
        RepresentationPayload.Read(item.Payload).Observers.ShouldBe(["bob"]);
    }

    [Fact]
    public async Task FormerMemberOfAnEarlierBuild_KeepsOnlyItsFrozenInterval_WhenAnAppendFences()
    {
        var (database, store, clock) = await NewStoreAsync();
        await database.ResetQueueAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("carol", observeOthers: true), Ct);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "heron dated inside carol's interval", At(15)), Msg("bob", "heron dated after carol left", At(25))]),
            Ct);
        await AsAnEarlierBuildLeftItAsync(database, workspace, session, ("carol", At(10), At(20)), ("bob", T0, null));

        // bob's append fences the session; carol, a former member, gets no window, whatever the new messages' dates.
        clock.SetUtcNow(At(30));
        var appended = await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
                [Msg("bob", "heron after the upgrade"), Msg("bob", "heron backdated into carol's interval", At(15))],
                Derive: [DeriveIntent.Derive, DeriveIntent.Derive]),
            Ct);

        (await SeenByAsync(store, workspace, "carol", "heron")).ShouldBe(["heron dated inside carol's interval"]);
        var observers = await DrainObserversAsync(store);
        observers.Count.ShouldBe(2);
        foreach (var message in appended)
        {
            observers[message.PublicId].ShouldBe(["bob"]);
        }

        (await WindowsAsync(database, workspace, session, "carol")).ShouldBeEmpty();
        (await FrozenAsync(database, workspace, session, "carol")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)At(20)));
        (await ProjectionAsync(database, workspace, session, "carol")).ShouldBe((At(10), (DateTimeOffset?)At(20)));
        (await ActiveMembersAsync(store, workspace, session)).ShouldBe(["bob"]);
    }

    [Fact]
    public async Task MixedBatchFence_OpensEachSendersWindowAtItsFirstMessage_AndKeepsTheFormerMembersFrozenInterval()
    {
        var (database, store, clock) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("carol", observeOthers: true), Ct);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "ibis inside carol's interval", At(15)), Msg("bob", "ibis after carol left", At(25))]),
            Ct);
        await AsAnEarlierBuildLeftItAsync(database, workspace, session, ("carol", At(10), At(20)), ("bob", T0, null));

        // Seq 3..7: carol, a former member, rejoins at 4 and dave, a new one, joins at 6; every date is in carol's old interval or before.
        clock.SetUtcNow(At(40));
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
            [
                Msg("bob", "ibis before carol returns", At(12)),
                Msg("carol", "ibis carol returns", At(11)),
                Msg("bob", "ibis between them", At(5)),
                Msg("dave", "ibis dave arrives", At(13)),
                Msg("bob", "ibis after both", At(14)),
            ]),
            Ct);

        (await SeenByAsync(store, workspace, "carol", "ibis")).ShouldBe(
            ["ibis after both", "ibis between them", "ibis carol returns", "ibis dave arrives", "ibis inside carol's interval"]);
        (await SeenByAsync(store, workspace, "dave", "ibis")).ShouldBe(["ibis after both", "ibis dave arrives"]);
        (await WindowsAsync(database, workspace, session, "carol")).ShouldBe(new (long, long?)[] { (4, null) });
        (await WindowsAsync(database, workspace, session, "dave")).ShouldBe(new (long, long?)[] { (6, null) });
        (await FrozenAsync(database, workspace, session, "carol")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)At(20)));
        (await FrozenAsync(database, workspace, session, "dave")).ShouldBe(((DateTimeOffset?)null, (DateTimeOffset?)null));
        (await ProjectionAsync(database, workspace, session, "carol")).ShouldBe((At(11), (DateTimeOffset?)null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MembershipWriteFence_KeepsTheRemovedMembersOldHistory_AndExcludesLaterAppends(bool viaSet)
    {
        var (database, store, clock) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice"), Ct);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "kite while alice is a member", At(15)), Msg("bob", "kite before alice joined", At(5))]),
            Ct);
        await AsAnEarlierBuildLeftItAsync(database, workspace, session, ("alice", At(10), null), ("bob", T0, null));

        clock.SetUtcNow(At(30));
        if (viaSet)
        {
            await store.Sessions.SetPeersAsync(workspace, session, Members("bob"), Ct);
        }
        else
        {
            await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        }

        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "kite after alice left"), Msg("bob", "kite backdated into her interval", At(15))]),
            Ct);

        (await SeenByAsync(store, workspace, "alice", "kite")).ShouldBe(["kite while alice is a member"]);
        (await ScalarAsync(
                database,
                "SELECT s.MembershipFenceSeq FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId WHERE w.Name = @workspace AND s.Name = @session",
                ("@workspace", workspace),
                ("@session", session)))
            .ShouldBe(3L);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBeEmpty();
        (await FrozenAsync(database, workspace, session, "alice")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)null));
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(10), (DateTimeOffset?)At(30)));
    }

    /// <summary>
    /// An earlier build's leave in a fenced session stamps <c>LeftAt</c> but leaves the window open, with no <c>Seq</c>
    /// to close it at. Readers trust that open window only while the roster says the peer is a member, and a native rejoin
    /// discards it rather than turn it into history, so the peer keeps its closed and frozen history and gains only the
    /// fresh window. <paramref name="rejoin"/> is the native way back: <c>add</c>, <c>set</c> or <c>append</c>.
    /// </summary>
    [Theory]
    [InlineData("add")]
    [InlineData("set")]
    [InlineData("append")]
    public async Task OldStyleLeave_OpensNothingToLaterAppends_AndANativeRejoinGrantsOnlyItsFreshWindow(string rejoin)
    {
        var (database, store, clock) = await NewStoreAsync();
        await database.ResetQueueAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice", observeOthers: true), Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "plover legacy inside", At(15))]), Ct);
        await AsAnEarlierBuildLeftItAsync(database, workspace, session, ("alice", At(10), null), ("bob", T0, null));

        // Fenced at 2: a closed window [2, 3), then an open one from 4.
        clock.SetUtcNow(At(20));
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "plover first window")]), Ct);
        clock.SetUtcNow(At(25));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "plover gap")]), Ct);
        clock.SetUtcNow(At(30));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", observeOthers: true), Ct);
        var inOpenWindow = await SayAsync(store, workspace, session, "bob", "plover second window");

        // (a) An earlier build's leave: later appends, dated or not, reach alice neither by search nor by observation.
        await OldStyleLeaveAsync(database, workspace, session, "alice", At(35));
        clock.SetUtcNow(At(36));
        var afterOldLeave = await SayAsync(store, workspace, session, "bob", "plover after the old-style leave");
        var backdated = await SayAsync(store, workspace, session, "bob", "plover backdated into the open window", At(31));
        string[] history = ["plover first window", "plover legacy inside"];
        (await SeenByAsync(store, workspace, "alice", "plover")).ShouldBe(history);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (2, 3), (4, null) });

        // (b) A native rejoin at Seq 7 drops the stale window and opens a fresh one; closed and frozen history stay.
        clock.SetUtcNow(At(40));
        string[] own = [];
        switch (rejoin)
        {
            case "add":
                await store.Sessions.AddPeersAsync(workspace, session, Members("alice", observeOthers: true), Ct);
                break;
            case "set":
                await store.Sessions.SetPeersAsync(
                    workspace,
                    session,
                    new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveOthers: true), ["bob"] = new() },
                    Ct);
                break;
            default:
                await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("alice", "plover alice is back")]), Ct);
                own = ["plover alice is back"];
                break;
        }

        var afterRejoin = await SayAsync(store, workspace, session, "bob", "plover after the native rejoin");

        (await SeenByAsync(store, workspace, "alice", "plover")).ShouldBe(
            [.. own.Concat(["plover after the native rejoin", .. history]).Order(StringComparer.Ordinal)]);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (2, 3), (7, null) });
        (await FrozenAsync(database, workspace, session, "alice")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)null));
        var observers = await DrainObserversAsync(store);
        observers.Count.ShouldBe(4);
        observers[inOpenWindow].ShouldBe(["alice", "bob"]);
        observers[afterOldLeave].ShouldBe(["bob"]);
        observers[backdated].ShouldBe(["bob"]);
        observers[afterRejoin].ShouldBe(["alice", "bob"]);
    }

    /// <summary>
    /// An earlier build's leave stamps <c>LeftAt</c> and leaves the window open. A native leave that follows discards that
    /// stale window: its true end is unknown, and closing it at this write would turn messages the peer never saw as a
    /// member into its history. An earlier build's rejoin after that only clears <c>LeftAt</c>; with the window gone, it
    /// can neither resurrect the stale visibility nor make the peer an observer.
    /// </summary>
    [Fact]
    public async Task NativeLeave_AfterAnOldStyleLeave_DiscardsTheStaleWindow_AndALaterOldStyleRejoinResurrectsNothing()
    {
        var (database, store, clock) = await NewStoreAsync();
        await database.ResetQueueAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice", observeOthers: true), Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "snipe while alice is a member")]), Ct);
        clock.SetUtcNow(At(20));
        await OldStyleLeaveAsync(database, workspace, session, "alice", At(20));
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "snipe after the old-style leave")]), Ct);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (1, null) });

        clock.SetUtcNow(At(30));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "snipe after the native leave")]), Ct);

        (await SeenByAsync(store, workspace, "alice", "snipe")).ShouldBeEmpty();
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBeEmpty();
        // The native leave finds her already left: LeftAt keeps the earlier build's stamp.
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((T0, (DateTimeOffset?)At(20)));

        // The earlier build brings her back: no window to resurrect, so the gap and later messages stay out of reach.
        await OldStyleRejoinAsync(database, workspace, session, "alice", At(40));
        clock.SetUtcNow(At(41));
        var later = await SayAsync(store, workspace, session, "bob", "snipe after the old-style rejoin");

        (await SeenByAsync(store, workspace, "alice", "snipe")).ShouldBeEmpty();
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBeEmpty();
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(40), (DateTimeOffset?)null));
        var observers = await DrainObserversAsync(store);
        observers.Count.ShouldBe(1);
        observers[later].ShouldBe(["bob"]);
    }

    /// <summary>
    /// <c>SetPeersAsync</c> omits an inactive peer whose open window an earlier build's leave left stale. Like a native
    /// leave, the omission discards the stale window (its true end is unknown) and keeps the peer's closed window and the
    /// earlier build's <c>LeftAt</c>. The peer's search visibility is the same before and after the write, and an earlier
    /// build's rejoin afterwards cannot bring the discarded window back.
    /// </summary>
    [Fact]
    public async Task SetPeers_OmittingAnInactivePeerWithAStaleWindow_DiscardsIt_AndALaterOldStyleRejoinResurrectsNothing()
    {
        var (database, store, clock) = await NewStoreAsync();
        await database.ResetQueueAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice", observeOthers: true), Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "heron legacy inside", At(15))]), Ct);
        await AsAnEarlierBuildLeftItAsync(database, workspace, session, ("alice", At(10), null), ("bob", T0, null));

        // Fenced at 2: a closed window [2, 3), then an open one from 4.
        clock.SetUtcNow(At(20));
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "heron first window")]), Ct);
        clock.SetUtcNow(At(25));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "heron gap")]), Ct);
        clock.SetUtcNow(At(30));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", observeOthers: true), Ct);
        var inOpenWindow = await SayAsync(store, workspace, session, "bob", "heron second window");

        // An earlier build's leave strands the open window; alice is inactive and sees only her closed and frozen history.
        await OldStyleLeaveAsync(database, workspace, session, "alice", At(35));
        clock.SetUtcNow(At(36));
        var afterOldLeave = await SayAsync(store, workspace, session, "bob", "heron after the old-style leave");
        string[] history = ["heron first window", "heron legacy inside"];
        (await SeenByAsync(store, workspace, "alice", "heron")).ShouldBe(history);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (2, 3), (4, null) });

        // The native SetPeers omits her: the stale window goes, nothing else changes for her.
        clock.SetUtcNow(At(40));
        await store.Sessions.SetPeersAsync(workspace, session, Members("bob"), Ct);
        var afterSet = await SayAsync(store, workspace, session, "bob", "heron after the native set");

        (await SeenByAsync(store, workspace, "alice", "heron")).ShouldBe(history);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (2, 3) });
        (await ProjectionAsync(database, workspace, session, "alice")).LeftAt.ShouldBe(At(35));
        (await FrozenAsync(database, workspace, session, "alice")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)null));

        // The earlier build brings her back: no window to resurrect, so she stays out of every later message.
        await OldStyleRejoinAsync(database, workspace, session, "alice", At(45));
        clock.SetUtcNow(At(46));
        var afterRejoin = await SayAsync(store, workspace, session, "bob", "heron after the old-style rejoin");

        (await SeenByAsync(store, workspace, "alice", "heron")).ShouldBe(history);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (2, 3) });
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(45), (DateTimeOffset?)null));
        var observers = await DrainObserversAsync(store);
        observers.Count.ShouldBe(4);
        observers[inOpenWindow].ShouldBe(["alice", "bob"]);
        observers[afterOldLeave].ShouldBe(["bob"]);
        observers[afterSet].ShouldBe(["bob"]);
        observers[afterRejoin].ShouldBe(["bob"]);
    }

    [Fact]
    public async Task AddPeers_AsTheFirstFencingWrite_FreezesTheTimestampMembership_AndGrantsTheNewPeerOnlyItsFreshWindow()
    {
        var (database, store, clock) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(
            workspace,
            session,
            null,
            null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new(), ["carol"] = new() },
            Ct);
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "kite one", At(15)), Msg("bob", "kite two", At(25))]),
            Ct);
        await AsAnEarlierBuildLeftItAsync(database, workspace, session, ("alice", At(10), null), ("carol", At(10), At(20)), ("bob", T0, null));

        // No append has fenced the session: the membership write is the first write that does.
        clock.SetUtcNow(At(30));
        await store.Sessions.AddPeersAsync(workspace, session, Members("dave"), Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "kite after")]), Ct);

        (await SeenByAsync(store, workspace, "alice", "kite")).ShouldBe(["kite after", "kite one", "kite two"]);
        (await SeenByAsync(store, workspace, "carol", "kite")).ShouldBe(["kite one"]);
        (await SeenByAsync(store, workspace, "dave", "kite")).ShouldBe(["kite after"]);
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (3, null) });
        (await WindowsAsync(database, workspace, session, "carol")).ShouldBeEmpty();
        (await WindowsAsync(database, workspace, session, "dave")).ShouldBe(new (long, long?)[] { (3, null) });
        (await FrozenAsync(database, workspace, session, "alice")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)null));
        (await FrozenAsync(database, workspace, session, "carol")).ShouldBe(((DateTimeOffset?)At(10), (DateTimeOffset?)At(20)));
        (await FrozenAsync(database, workspace, session, "dave")).ShouldBe(((DateTimeOffset?)null, (DateTimeOffset?)null));
    }

    [Fact]
    public async Task WindowTable_RejectsASecondOpenWindow_AnEmptyClosedWindow_ANonPositiveSeq_AndADuplicateClosedToSeq()
    {
        var (database, store, _) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice"), Ct);

        // Each statement rewrites alice's one open window [1, open) into a shape the table must refuse.
        const string Alice =
            """
            FROM dbo.SessionPeerWindows AS w
            JOIN dbo.Workspaces AS ws ON ws.Id = w.WorkspaceId
            JOIN dbo.Sessions AS s ON s.WorkspaceId = w.WorkspaceId AND s.Id = w.SessionId
            JOIN dbo.Peers AS p ON p.WorkspaceId = w.WorkspaceId AND p.Id = w.PeerId
            WHERE ws.Name = @workspace AND s.Name = @session AND p.Name = N'alice' AND w.ToSeq IS NULL
            """;
        async Task<SqlException> RefusedAsync(string statement) =>
            await Should.ThrowAsync<SqlException>(
                () => ExecuteAsync(database, statement + Alice, ("@workspace", workspace), ("@session", session)));

        (await RefusedAsync(
                "INSERT dbo.SessionPeerWindows (WorkspaceId, SessionId, PeerId, FromSeq) SELECT w.WorkspaceId, w.SessionId, w.PeerId, w.FromSeq + 1 "))
            .Message.ShouldContain("UX_SessionPeerWindows_Open");
        (await RefusedAsync("UPDATE w SET ToSeq = w.FromSeq ")).Message.ShouldContain("CK_SessionPeerWindows_Range");
        (await RefusedAsync(
                "INSERT dbo.SessionPeerWindows (WorkspaceId, SessionId, PeerId, FromSeq, ToSeq) SELECT w.WorkspaceId, w.SessionId, w.PeerId, 0, 1 "))
            .Message.ShouldContain("CK_SessionPeerWindows_FromSeq");
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (1, null) });

        // The unique index is over ToSeq as well, so two windows cannot close at the same Seq either.
        await ExecuteAsync(database, "UPDATE w SET ToSeq = 5 " + Alice, ("@workspace", workspace), ("@session", session));
        (await Should.ThrowAsync<SqlException>(
                () => ExecuteAsync(
                    database,
                    """
                    INSERT dbo.SessionPeerWindows (WorkspaceId, SessionId, PeerId, FromSeq, ToSeq)
                    SELECT w.WorkspaceId, w.SessionId, w.PeerId, 2, 5
                    FROM dbo.SessionPeerWindows AS w
                    JOIN dbo.Workspaces AS ws ON ws.Id = w.WorkspaceId
                    JOIN dbo.Sessions AS s ON s.WorkspaceId = w.WorkspaceId AND s.Id = w.SessionId
                    JOIN dbo.Peers AS p ON p.WorkspaceId = w.WorkspaceId AND p.Id = w.PeerId
                    WHERE ws.Name = @workspace AND s.Name = @session AND p.Name = N'alice' AND w.ToSeq = 5
                    """,
                    ("@workspace", workspace),
                    ("@session", session))))
            .Message.ShouldContain("UX_SessionPeerWindows_Open");
        (await WindowsAsync(database, workspace, session, "alice")).ShouldBe(new (long, long?)[] { (1, 5) });
    }

    [Fact]
    public async Task SessionFromAnEarlierBuild_KeepsItsFrozenTimestampWindowsForOlderMessages()
    {
        var (database, store, clock) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);

        // As an earlier build left it: alice a member from t10 by the server clock, messages dated around that time.
        await ExecuteAsync(
            database,
            """
            DECLARE @w BIGINT = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace);
            INSERT dbo.Peers (WorkspaceId, Name, CreatedAt) VALUES (@w, N'alice', @t0), (@w, N'bob', @t0);
            INSERT dbo.Sessions (WorkspaceId, Name, LifecycleState, NextMessageSeq, CreatedAt) VALUES (@w, @session, 0, 4, @t0);
            DECLARE @s BIGINT = SCOPE_IDENTITY();
            INSERT dbo.SessionPeers (WorkspaceId, SessionId, PeerId, JoinedAt)
                SELECT @w, @s, Id, CASE Name WHEN N'alice' THEN @t10 ELSE @t0 END FROM dbo.Peers WHERE WorkspaceId = @w;
            INSERT dbo.Messages (WorkspaceId, SessionId, PeerId, PublicId, Seq, Content, TokenCount, CreatedAt)
                SELECT @w, @s, p.Id, CONCAT(N'legacy', v.Seq, N'_', @s), v.Seq, v.Content, 1, v.CreatedAt
                FROM dbo.Peers AS p
                CROSS JOIN (VALUES (1, N'newt before alice', @t5), (2, N'newt dated inside her window', @t12), (3, N'newt dated before her window', @t3)) AS v (Seq, Content, CreatedAt)
                WHERE p.WorkspaceId = @w AND p.Name = N'bob';
            """,
            ("@workspace", workspace),
            ("@session", session),
            ("@t0", T0),
            ("@t3", At(3)),
            ("@t5", At(5)),
            ("@t10", At(10)),
            ("@t12", At(12)));
        (await SeenByAsync(store, workspace, "alice", "newt")).ShouldBe(["newt dated inside her window"]);

        // The first write fences the session: older messages keep the old rule, frozen; newer ones follow arrival order.
        clock.SetUtcNow(At(20));
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "newt after the upgrade", At(1))]), Ct);
        string[] visible = ["newt after the upgrade", "newt dated inside her window"];
        (await SeenByAsync(store, workspace, "alice", "newt")).ShouldBe(visible);

        // Rewriting the projection does not move the frozen window.
        await OldStyleRejoinAsync(database, workspace, session, "alice", T0);
        (await SeenByAsync(store, workspace, "alice", "newt")).ShouldBe(visible);

        clock.SetUtcNow(At(25));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "newt in the gap", At(26))]), Ct);
        clock.SetUtcNow(At(30));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "newt after rejoining", At(31))]), Ct);

        (await SeenByAsync(store, workspace, "alice", "newt")).ShouldBe(["newt after rejoining", "newt after the upgrade", "newt dated inside her window"]);
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(30), (DateTimeOffset?)null));
    }

    [Fact]
    public async Task Writers_KeepMaintainingTheJoinedAtProjection_AndNewSessionsAreFencedAtOne()
    {
        var (database, store, clock) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        (await ScalarAsync(
                database,
                "SELECT s.MembershipFenceSeq FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId WHERE w.Name = @workspace AND s.Name = @session",
                ("@workspace", workspace),
                ("@session", session)))
            .ShouldBe(1L);

        clock.SetUtcNow(At(60));
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "a", At(40)), Msg("bob", "b", At(30))]), Ct);
        (await ProjectionAsync(database, workspace, session, "bob")).ShouldBe((At(30), (DateTimeOffset?)null));

        await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(60), (DateTimeOffset?)null));
        clock.SetUtcNow(At(70));
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", observeOthers: true), Ct);
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(60), (DateTimeOffset?)null));
        await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(60), (DateTimeOffset?)At(70)));

        clock.SetUtcNow(At(80));
        await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "c"), Msg("alice", "d", At(50))]), Ct);
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(50), (DateTimeOffset?)null));
        (await store.Sessions.GetPeerConfigAsync(workspace, session, "alice", Ct)).ObserveOthers.ShouldBe(true);

        clock.SetUtcNow(At(90));
        await store.Sessions.SetPeersAsync(workspace, session, Members("bob"), Ct);
        (await ProjectionAsync(database, workspace, session, "alice")).ShouldBe((At(50), (DateTimeOffset?)At(90)));
        (await ProjectionAsync(database, workspace, session, "bob")).ShouldBe((At(30), (DateTimeOffset?)null));
    }

    [Fact]
    public async Task Deletion_PurgesTheWindowHistory_OfTheSessionAndOfTheWorkspace()
    {
        var (database, store, _) = await NewStoreAsync();
        await database.ResetQueueAsync();
        var workspace = Unique("ws");
        var deleted = Unique("sess");
        var kept = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        foreach (var session in new[] { deleted, kept })
        {
            await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice"), Ct);
            await store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "hello")]), Ct);
            await store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct);
            await store.Sessions.AddPeersAsync(workspace, session, Members("alice"), Ct);
        }

        (await WindowCountAsync(database, workspace, deleted)).ShouldBe(3);

        await store.Deletion.BeginDeleteSessionAsync(workspace, deleted, Ct);
        await RunDeletionAsync(store, DeletionTarget.Session(workspace, deleted));
        (await WindowCountAsync(database, workspace)).ShouldBe(3);

        await store.Sessions.GetOrCreateAsync(workspace, deleted, null, null, null, Ct);
        await store.Messages.AppendAsync(workspace, deleted, new MessageAppend([Msg("bob", "hello again")]), Ct);
        (await SeenByAsync(store, workspace, "alice", "again")).ShouldBeEmpty();

        // Workspace deletion requires inactive sessions. Keep their membership rows so workspace purge exercises them.
        await ExecuteAsync(
            database,
            "UPDATE s SET LifecycleState = @inactive FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId WHERE w.Name = @workspace",
            ("@inactive", (byte)LifecycleState.Inactive),
            ("@workspace", workspace));
        (await WindowCountAsync(database, workspace)).ShouldBe(4);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        await RunDeletionAsync(store, DeletionTarget.Workspace(workspace));
        (await ScalarAsync(database, "SELECT COUNT(*) FROM dbo.Workspaces WHERE Name = @workspace", ("@workspace", workspace)))
            .ShouldBe(0);
        (await ScalarAsync(database, "SELECT COUNT(*) FROM dbo.SessionPeerWindows AS r WHERE NOT EXISTS (SELECT 1 FROM dbo.Workspaces AS w WHERE w.Id = r.WorkspaceId)"))
            .ShouldBe(0);
    }

    private static async Task RunDeletionAsync(IMemoryStore store, DeletionTarget target)
    {
        var lease = (await store.WorkQueue.TryAcquireAsync(
                "w", new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Deletion] = WorkBatchPolicy.Immediate }, Lease, Ct))
            .ShouldNotBeNull();
        await store.Deletion.CancelOtherWorkAsync(lease, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(lease, target, 2, Ct))
        {
        }

        await store.Deletion.RemoveAsync(lease, target, Ct);
    }

    /// <summary>
    /// Creates the database as M3 left it, from the pinned DacFx creation script (<c>script-m3-pinned-create.sql</c>, whose
    /// header gives its provenance). The script is SQLCMD: the <c>:</c> directives, the SQLCMD-mode check and
    /// <c>USE [$(DatabaseName)]</c> (the connection already names the database) are dropped, every other batch runs as is.
    /// The script carries tables only; the database option the M3 bootstrap applied, <c>READ_COMMITTED_SNAPSHOT</c>, is set
    /// separately so the upgrade report shows the schema change alone, as it does for a real M3 database.
    /// </summary>
    private static async Task CreateM3DatabaseAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        foreach (var batch in BatchSeparator().Split(Fixtures.Read("script-m3-pinned-create.sql")))
        {
            if (batch.Contains("__IsSqlCmdEnabled", StringComparison.Ordinal))
            {
                continue;
            }

            var sql = string.Join(
                '\n',
                batch.Split('\n').Where(line => !line.StartsWith(':')).Select(line => line.Replace("USE [$(DatabaseName)];", "", StringComparison.Ordinal)));
            sql.ShouldNotContain("$(", Case.Sensitive);
            if (string.IsNullOrWhiteSpace(sql))
            {
                continue;
            }

            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var option = new SqlCommand("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE", connection);
        await option.ExecuteNonQueryAsync(Ct);
    }

    [GeneratedRegex(@"^GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BatchSeparator();

    [Fact]
    public async Task DatabaseWithoutWindowHistory_UpgradesAutoSafe_WithoutTouchingARow()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        await CreateM3DatabaseAsync(connectionString);
        await SchemaTestSql.ExecuteAsync(
            connectionString,
            """
            INSERT [dbo].[Workspaces] ([Name], [LifecycleState], [CreatedAt]) VALUES (N'kept', 0, SYSDATETIMEOFFSET());
            INSERT [dbo].[Sessions] ([WorkspaceId], [Name], [LifecycleState], [CreatedAt]) SELECT [Id], N'old', 0, SYSDATETIMEOFFSET() FROM [dbo].[Workspaces];
            INSERT [dbo].[Peers] ([WorkspaceId], [Name], [CreatedAt]) SELECT [Id], N'former', SYSDATETIMEOFFSET() FROM [dbo].[Workspaces];
            -- A membership of the earlier shape: a timestamp interval, no Legacy* columns, no window rows.
            INSERT [dbo].[SessionPeers] ([WorkspaceId], [SessionId], [PeerId], [JoinedAt], [LeftAt])
                SELECT s.[WorkspaceId], s.[Id], p.[Id], '2026-01-01T00:00:00+00:00', '2026-01-02T00:00:00+00:00'
                FROM [dbo].[Sessions] AS s JOIN [dbo].[Peers] AS p ON p.[WorkspaceId] = s.[WorkspaceId];
            -- A card of the earlier shape: no EntrySources column.
            INSERT [dbo].[PeerCards] ([WorkspaceId], [ObserverPeerId], [ObservedPeerId], [Entries], [UpdatedAt], [UpdatedBy])
                SELECT [WorkspaceId], [Id], [Id], N'["IDENTITY: Al"]', '2026-01-01T00:00:00+00:00', 1 FROM [dbo].[Peers];
            """);
        var deployer = Deployer(connectionString);

        var report = await deployer.ReportAsync(Ct);
        report.HasPendingChanges.ShouldBeTrue();
        report.Classification.ShouldBe(DeployClassification.AutoSafe, string.Join(' ', report.Reasons));

        // The report itself, not only its classification: additive, no rebuild, no advisory of any kind.
        XNamespace dac = "http://schemas.microsoft.com/sqlserver/dac/DeployReport/2012/02";
        var root = XDocument.Parse(report.ReportXml).Root.ShouldNotBeNull();
        root.Element(dac + "Alerts").ShouldNotBeNull().Elements().ShouldBeEmpty();
        root.Descendants(dac + "Alert").ShouldBeEmpty();
        root.Descendants().Where(e => (string?)e.Attribute("Name") is "TableRebuild" or "DataMotion").ShouldBeEmpty();
        var operations = root.Element(dac + "Operations").ShouldNotBeNull().Elements(dac + "Operation")
            .ToDictionary(
                operation => (string)operation.Attribute("Name")!,
                operation => operation.Elements(dac + "Item")
                    .Select(item => (Value: (string)item.Attribute("Value")!, Type: (string)item.Attribute("Type")!))
                    .ToList());
        operations.Keys.ShouldBe(["Alter", "Create"], ignoreOrder: true);
        operations["Alter"].ShouldBe(
            [("[dbo].[Conclusions]", "SqlTable"), ("[dbo].[PeerCards]", "SqlTable"), ("[dbo].[SessionPeers]", "SqlTable"), ("[dbo].[Sessions]", "SqlTable")],
            ignoreOrder: true);
        operations["Create"].ShouldBe(
            [
                ("[dbo].[CK_DreamRuns_CardAfter_IsJsonObject]", "SqlCheckConstraint"),
                ("[dbo].[CK_DreamRuns_CardBefore_IsJsonObject]", "SqlCheckConstraint"),
                ("[dbo].[CK_DreamRuns_Outcome]", "SqlCheckConstraint"),
                ("[dbo].[CK_DreamRuns_Trigger]", "SqlCheckConstraint"),
                ("[dbo].[CK_DreamRuns_Type]", "SqlCheckConstraint"),
                ("[dbo].[CK_SessionPeerWindows_FromSeq]", "SqlCheckConstraint"),
                ("[dbo].[CK_SessionPeerWindows_Range]", "SqlCheckConstraint"),
                ("[dbo].[Collections].[IX_Collections_DreamDue]", "SqlIndex"),
                ("[dbo].[Conclusions].[IX_Conclusions_DreamCreatedRunId]", "SqlIndex"),
                ("[dbo].[Conclusions].[IX_Conclusions_DreamDeletedRunId]", "SqlIndex"),
                ("[dbo].[Conclusions].[IX_Conclusions_EmbeddingState_DeletedAt]", "SqlIndex"),
                ("[dbo].[Conclusions].[IX_Conclusions_RestorableUntil_DeletedAt]", "SqlIndex"),
                ("[dbo].[DreamRuns].[IX_DreamRuns_CompletedAt_StartedAt]", "SqlIndex"),
                ("[dbo].[DreamRuns].[IX_DreamRuns_Workspace_Collection_StartedAt]", "SqlIndex"),
                ("[dbo].[DreamRuns]", "SqlTable"),
                ("[dbo].[FencingTokens]", "SqlTable"),
                ("[dbo].[FK_DreamRuns_Collections]", "SqlForeignKeyConstraint"),
                ("[dbo].[FK_SessionPeerWindows_SessionPeers]", "SqlForeignKeyConstraint"),
                ("[dbo].[SessionPeerWindows].[UX_SessionPeerWindows_Open]", "SqlIndex"),
                ("[dbo].[SessionPeerWindows]", "SqlTable"),
                ("[dbo].[Scopes]", "SqlTable"),
                ("[dbo].[ScopeSessions]", "SqlTable"),
                ("[dbo].[ScopeSessions].[IX_ScopeSessions_Scope_AddedAt]", "SqlIndex"),
                ("[dbo].[ScopeSessions].[IX_ScopeSessions_Workspace_Session]", "SqlIndex"),
                ("[dbo].[DF_Scopes_Revision]", "SqlDefaultConstraint"),
                ("[dbo].[DF_Scopes_RemovalRevision]", "SqlDefaultConstraint"),
                ("[dbo].[DF_Scopes_Metadata]", "SqlDefaultConstraint"),
                ("[dbo].[DF_Scopes_PurgedRevision]", "SqlDefaultConstraint"),
                ("[dbo].[DF_ScopeSessions_DocsCopied]", "SqlDefaultConstraint"),
                ("[dbo].[DF_ScopeSessions_BackfillCursor]", "SqlDefaultConstraint"),
                ("[dbo].[FK_Scopes_Peers]", "SqlForeignKeyConstraint"),
                ("[dbo].[FK_Scopes_Workspaces]", "SqlForeignKeyConstraint"),
                ("[dbo].[FK_ScopeSessions_Sessions]", "SqlForeignKeyConstraint"),
                ("[dbo].[FK_ScopeSessions_Scopes]", "SqlForeignKeyConstraint"),
                ("[dbo].[CK_Scopes_Metadata_IsJsonObject]", "SqlCheckConstraint"),
                ("[dbo].[CK_ScopeSessions_BackfillState]", "SqlCheckConstraint"),
            ],
            ignoreOrder: true);

        (await deployer.DeployAsync(DeployApproval.AutoSafeOnly, allowDataLoss: false, adoptUnstamped: false, Ct)).Applied.ShouldBeTrue();

        (await SchemaTestSql.ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*) FROM [dbo].[PeerCards]
            WHERE [Entries] = N'["IDENTITY: Al"]' AND [UpdatedAt] = '2026-01-01T00:00:00+00:00' AND [UpdatedBy] = 1
              AND [EntrySources] IS NULL
            """)).ShouldBe(1);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM [dbo].[Workspaces] WHERE [Name] = N'kept'")).ShouldBe(1);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM [dbo].[Sessions] WHERE [Name] = N'old' AND [MembershipFenceSeq] IS NULL")).ShouldBe(1);
        // The legacy membership survives with its interval intact; the added Legacy* columns are nullable and unset.
        (await SchemaTestSql.ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*) FROM [dbo].[SessionPeers]
            WHERE [JoinedAt] = '2026-01-01T00:00:00+00:00' AND [LeftAt] = '2026-01-02T00:00:00+00:00'
              AND [LegacyJoinedAt] IS NULL AND [LegacyLeftAt] IS NULL
            """)).ShouldBe(1);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM [dbo].[SessionPeers]")).ShouldBe(1);
        (await SchemaTestSql.ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID(N'dbo.SessionPeers') AND [name] IN (N'LegacyJoinedAt', N'LegacyLeftAt') AND [is_nullable] = 1"))
            .ShouldBe(2);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM [dbo].[SessionPeerWindows]")).ShouldBe(0);
        (await deployer.ReportAsync(Ct)).HasPendingChanges.ShouldBeFalse();
        await Gate(connectionString).EnsureAsync(Ct);
    }
}
