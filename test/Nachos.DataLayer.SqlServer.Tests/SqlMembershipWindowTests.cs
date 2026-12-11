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
/// projection that writers still maintain but readers no longer trust, the additive upgrade, and the purge.
/// </summary>
[Collection(SqlServerDockerGroup.Name)]
public sealed class SqlMembershipWindowTests(SqlServerFixture fixture)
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
        ExecuteAsync(
            database,
            """
            UPDATE sp SET JoinedAt = @joinedAt, LeftAt = NULL
            FROM dbo.SessionPeers AS sp
            JOIN dbo.Workspaces AS w ON w.Id = sp.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = sp.SessionId
            JOIN dbo.Peers AS p ON p.Id = sp.PeerId
            WHERE w.Name = @workspace AND s.Name = @session AND p.Name = @peer
            """,
            ("@joinedAt", joinedAt),
            ("@workspace", workspace),
            ("@session", session),
            ("@peer", peer));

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

        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        await RunDeletionAsync(store, DeletionTarget.Workspace(workspace));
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

    [Fact]
    public async Task DatabaseWithoutWindowHistory_UpgradesAutoSafe_WithoutTouchingARow()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        await DeployAsync(connectionString);
        await SchemaTestSql.ExecuteAsync(
            connectionString,
            """
            INSERT [dbo].[Workspaces] ([Name], [LifecycleState], [CreatedAt]) VALUES (N'kept', 0, SYSDATETIMEOFFSET());
            DROP TABLE [dbo].[SessionPeerWindows];
            ALTER TABLE [dbo].[SessionPeers] DROP COLUMN [LegacyJoinedAt], [LegacyLeftAt];
            ALTER TABLE [dbo].[Sessions] DROP COLUMN [MembershipFenceSeq];
            INSERT [dbo].[Sessions] ([WorkspaceId], [Name], [LifecycleState], [CreatedAt]) SELECT [Id], N'old', 0, SYSDATETIMEOFFSET() FROM [dbo].[Workspaces];
            """);
        var deployer = Deployer(connectionString);

        var report = await deployer.ReportAsync(Ct);
        report.HasPendingChanges.ShouldBeTrue();
        report.Classification.ShouldBe(DeployClassification.AutoSafe, string.Join(' ', report.Reasons));
        (await deployer.DeployAsync(DeployApproval.AutoSafeOnly, allowDataLoss: false, adoptUnstamped: false, Ct)).Applied.ShouldBeTrue();

        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM [dbo].[Workspaces] WHERE [Name] = N'kept'")).ShouldBe(1);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM [dbo].[Sessions] WHERE [Name] = N'old' AND [MembershipFenceSeq] IS NULL")).ShouldBe(1);
        (await deployer.ReportAsync(Ct)).HasPendingChanges.ShouldBeFalse();
        await Gate(connectionString).EnsureAsync(Ct);
    }
}
