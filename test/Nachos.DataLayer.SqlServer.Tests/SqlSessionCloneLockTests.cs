using Microsoft.Data.SqlClient;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;
using Xunit;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// What a clone at the default limit holds while it is open, and that nothing outside its source waits for it.
/// Statistics are left as they were when the tables were empty, so the plans are not helped by fresh ones.
/// </summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlSessionCloneLockTests(SqlServerFixture fixture) : M3ContractTestBase, IAsyncLifetime
{
    private const int Limit = 10_000;

    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "session-clone-locks");
        await ExecuteAsync("ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF; ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    [Fact]
    public async Task ACloneAtTheLimit_HeldOpen_TakesNoWideLock_AndOtherWorkspacesGoOn()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await SeedAsync(store, Limit);
        foreach (var names in Enumerable.Range(0, 6000).Select(i => $"member-{i}").Chunk(500))
        {
            await store.Sessions.AddPeersAsync(workspace, source, Members(names), Ct);
        }

        var (elsewhere, other) = await NewSessionAsync(store);
        var (quiet, silent) = await NewSessionAsync(store);
        using var copied = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var write = Write(Unique("key"), _ =>
        {
            copied.Set();
            release.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
            return "{}";
        });

        var cloning = Task.Run(() => store.Sessions.CloneAsync(
            workspace, new SessionClone(source, "copy", null, Limit) { Idempotency = write }, Ct));
        copied.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
        var wide = await ScalarAsync(
            """
            SELECT ISNULL(STRING_AGG(CONCAT(x.n, ' ', x.t, ' ', x.m), '; '), '') FROM (
                SELECT DISTINCT OBJECT_NAME(ISNULL(p.object_id, l.resource_associated_entity_id)) AS n,
                       l.resource_type AS t, l.request_mode AS m
                FROM sys.dm_tran_locks AS l
                LEFT JOIN sys.partitions AS p ON l.resource_type <> 'OBJECT' AND p.hobt_id = l.resource_associated_entity_id
                WHERE l.resource_database_id = DB_ID() AND l.resource_type IN ('OBJECT', 'PAGE') AND l.request_mode IN ('S', 'SIX', 'X')
            ) AS x
            WHERE x.n IN ('Messages', 'MessageEmbeddings', 'SessionPeers', 'SessionPeerWindows')
            """);
        // One append with a key, in a workspace that holds no idempotency record, and one without.
        var appends = Task.WhenAll(
            Task.Run(() => store.Messages.AppendAsync(elsewhere, other, new MessageAppend([Msg("alice", "one")], Chunks: [["one"]]), Ct)),
            Task.Run(() => store.Messages.AppendAsync(
                quiet, silent,
                new MessageAppend([Msg("alice", "two")], new IdempotencyWrite(Unique("key"), new string('b', 64), 201, _ => "{}", TimeSpan.FromHours(1))),
                Ct)));
        var waited = await Task.WhenAny(appends, Task.Delay(TimeSpan.FromSeconds(10), Ct)) != appends;
        release.Set();
        await cloning;
        await appends;

        wide.ShouldBe("");
        waited.ShouldBeFalse("an append in another workspace waited for the clone");
        (await store.Messages.ListRangeAsync(workspace, "copy", 1, long.MaxValue, Ct)).Count.ShouldBe(Limit);
        (await ScalarAsync(CopiedRows, workspace)).ShouldBe("10000 12500 6001");
    }

    [Fact]
    public async Task ClonesOfFourSessionsAtOnce_AllSucceed()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, first) = await SeedAsync(store, Limit);
        List<string> sources = [first];
        for (var i = 1; i < 4; i++)
        {
            sources.Add((await SeedAsync(store, Limit, workspace)).Session);
        }

        var clones = await Task.WhenAll(sources.Select((source, i) => Task.Run(() => store.Sessions.CloneAsync(
            workspace, new SessionClone(source, $"copy-{i}", null, Limit), Ct))));

        clones.Length.ShouldBe(4);
    }

    [Fact]
    public async Task ACloneThatFailsInALaterBatch_LeavesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await SeedAsync(store, 2500);
        await ExecuteAsync(
            """
            CREATE TRIGGER dbo.TR_Test_RefuseLateRow ON dbo.Messages AFTER INSERT AS
            IF EXISTS (SELECT 1 FROM inserted WHERE Seq = 2400) THROW 50000, 'refused', 1;
            """);
        try
        {
            await Should.ThrowAsync<Exception>(
                () => store.Sessions.CloneAsync(workspace, new SessionClone(source, "copy", null, Limit), Ct));
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER dbo.TR_Test_RefuseLateRow;");
        }

        (await store.Sessions.GetAsync(workspace, "copy", Ct)).ShouldBeNull();
        (await ScalarAsync(CopiedRows, workspace)).ShouldBe("0 0 0");
    }

    [Fact]
    public async Task ACloneWhoseKeyIsTakenWhileItCopies_IsADuplicate_AndLeavesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await SeedAsync(store, 10);
        var (_, second) = await SeedAsync(store, 10, workspace);
        var key = Unique("key");
        using var copied = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = Write(key, _ =>
        {
            copied.Set();
            release.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
            return "{}";
        });

        var late = Task.Run(() => store.Sessions.CloneAsync(
            workspace, new SessionClone(source, "copy", null, Limit) { Idempotency = held }, Ct));
        copied.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
        await store.Sessions.CloneAsync(workspace, new SessionClone(second, "winner", null, Limit) { Idempotency = Write(key, _ => "{}") }, Ct);
        release.Set();

        await Should.ThrowAsync<IdempotencyDuplicateException>(() => late);
        (await store.Sessions.GetAsync(workspace, "copy", Ct)).ShouldBeNull();
    }

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();

    // The messages, chunks and memberships of the session named "copy" in the workspace.
    private const string CopiedRows =
        """
        SELECT CONCAT(
            (SELECT COUNT(*) FROM dbo.Messages WHERE SessionId = s.Id), ' ',
            (SELECT COUNT(*) FROM dbo.MessageEmbeddings WHERE SessionId = s.Id), ' ',
            (SELECT COUNT(*) FROM dbo.SessionPeers WHERE SessionId = s.Id))
        FROM (SELECT 1 AS one) AS o
        LEFT JOIN (SELECT c.Id FROM dbo.Sessions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
                   WHERE w.Name = @workspace AND c.Name = N'copy') AS s ON 1 = 1
        """;

    private static SessionIdempotencyWrite Write(string key, Func<SessionRecord, string> serialize) =>
        new(key, new string('a', 64), 201, serialize, TimeSpan.FromHours(1));

    // Messages with one chunk each, every fourth with two, all with a vector.
    private async Task<(string Workspace, string Session)> SeedAsync(IMemoryStore store, int messages, string? workspace = null)
    {
        string session;
        if (workspace is null)
        {
            (workspace, session) = await NewSessionAsync(store);
        }
        else
        {
            session = Unique("sess");
            await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        }

        foreach (var batch in Enumerable.Range(0, messages).Chunk(100))
        {
            await store.Messages.AppendAsync(
                workspace,
                session,
                new MessageAppend(
                    [.. batch.Select(i => Msg("bot", $"heron {i}"))],
                    Chunks: [.. batch.Select(i => i % 4 == 0 ? (IReadOnlyList<string>)["heron", "egret"] : ["heron"])]),
                Ct);
        }

        await ExecuteAsync(
            """
            DECLARE @vector VECTOR(1536) = CAST('[' + REPLICATE(CAST('0.5,' AS VARCHAR(MAX)), 1535) + '0.5]' AS VECTOR(1536));
            UPDATE e SET Embedding = @vector, SyncState = 1
            FROM dbo.MessageEmbeddings AS e JOIN dbo.Sessions AS s ON s.Id = e.SessionId WHERE s.Name = @session;
            """,
            ("@session", session));
        return (workspace, session);
    }

    private async Task ExecuteAsync(string sql, params (string Name, string Value)[] parameters)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<string> ScalarAsync(string sql, string? workspace = null)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (workspace is not null)
        {
            command.Parameters.AddWithValue("@workspace", workspace);
        }

        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }
}
