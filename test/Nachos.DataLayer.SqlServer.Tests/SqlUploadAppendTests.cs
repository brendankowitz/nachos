using Microsoft.Data.SqlClient;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;
using Xunit;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The append an upload makes: many more messages than a posted batch, each with a record of its origin.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlUploadAppendTests(SqlServerFixture fixture) : M3ContractTestBase, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "upload-append");
        // Statistics stay as they were when the tables were empty, so the plans are not helped by fresh ones.
        await ExecuteAsync("ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF; ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    [Fact]
    public async Task FiveHundredMessagesInOneAppend_KeepTheirOrderAndOrigin_AndQueueOneWorkItemEach()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var messages = Enumerable.Range(0, 500)
            .Select(i => Msg("alice", $"part {i}") with { InternalMetadata = new() { ["part"] = i + 1 } })
            .ToArray();

        var stored = await store.Messages.AppendAsync(
            workspace, session, new MessageAppend(messages, Derive: [.. messages.Select(_ => new DeriveIntent(true, null, null))]), Ct);

        stored.Select(message => message.Content).ShouldBe(messages.Select(message => message.Content));
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(
                (SELECT COUNT(*) FROM dbo.Messages AS m WHERE m.SessionId = s.Id
                 AND JSON_VALUE(m.InternalMetadata, '$.part') = CAST(m.Seq AS nvarchar(20))), ' ',
                (SELECT COUNT(*) FROM dbo.WorkItems AS w WHERE w.SessionId = s.Id))
            FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId
            WHERE w.Name = @workspace AND s.Name = @session
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@session", session);
        (await command.ExecuteScalarAsync(Ct)).ShouldBe("500 500");
    }

    [Fact]
    public async Task TheLargestUpload_HeldOpen_TakesNoWideLock_AndOtherWorkspacesGoOn()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var (elsewhere, other) = await NewSessionAsync(store);
        var (quiet, silent) = await NewSessionAsync(store);
        // 5,000,000 characters in 500 messages of six chunks each, with 5,000 of metadata and 5,000 of instructions on
        // each message.
        var chunk = new string('h', 1_666);
        var metadata = new string('m', Metadata);
        var instructions = new string('i', Instructions);
        var messages = Enumerable.Range(0, 500)
            .Select(_ => Msg("alice", new string('h', 10_000)) with { Metadata = new() { ["m"] = metadata } })
            .ToArray();
        using var written = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var write = new IdempotencyWrite(Unique("key"), new string('a', 64), 201, _ =>
        {
            written.Set();
            release.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
            return "{}";
        }, TimeSpan.FromHours(1));

        var uploading = Task.Run(() => store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
                messages,
                write,
                [.. messages.Select(_ => new DeriveIntent(true, null, instructions))],
                [.. messages.Select(_ => (IReadOnlyList<string>)[.. Enumerable.Repeat(chunk, 6)])]),
            Ct));
        written.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
        var wide = await ScalarAsync(WideLocks);
        var appends = Task.WhenAll(
            Task.Run(() => store.Messages.AppendAsync(
                elsewhere, other,
                new MessageAppend([Msg("alice", "one")], Derive: [new DeriveIntent(true, null, null)], Chunks: [["one"]]), Ct)),
            Task.Run(() => store.Messages.AppendAsync(
                quiet, silent,
                new MessageAppend([Msg("alice", "two")], new IdempotencyWrite(Unique("key"), new string('b', 64), 201, _ => "{}", TimeSpan.FromHours(1))),
                Ct)));
        var waited = await Task.WhenAny(appends, Task.Delay(TimeSpan.FromSeconds(10), Ct)) != appends;
        release.Set();
        (await uploading).Count.ShouldBe(500);
        await appends;

        waited.ShouldBeFalse("an append in another workspace waited for the upload");
        wide.ShouldBe("");
    }

    [Fact]
    public async Task AnAppendWhoseKeyIsTakenWhileItWrites_IsADuplicate_AndLeavesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        // The sender is a member of both already, so neither append creates it under the other.
        foreach (var target in new[] { session, other })
        {
            await store.Messages.AppendAsync(workspace, target, new MessageAppend([Msg("alice", "first")]), Ct);
        }

        var key = Unique("key");
        using var written = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = new IdempotencyWrite(key, new string('a', 64), 201, _ =>
        {
            written.Set();
            release.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
            return "{}";
        }, TimeSpan.FromHours(1));

        var late = Task.Run(() => store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("alice", "late")], held), Ct));
        written.Wait(TimeSpan.FromMinutes(1), Ct).ShouldBeTrue();
        await store.Messages.AppendAsync(
            workspace, other,
            new MessageAppend([Msg("alice", "winner")], new IdempotencyWrite(key, new string('a', 64), 201, _ => "{}", TimeSpan.FromHours(1))),
            Ct);
        release.Set();

        await Should.ThrowAsync<IdempotencyDuplicateException>(() => late);
        (await store.Messages.ListRangeAsync(workspace, session, 1, long.MaxValue, Ct)).Count.ShouldBe(1);
    }

    private const int Metadata = 5_000;

    private const int Instructions = 5_000;

    // Table locks, and page locks on rows and index entries. The pages of a large value are left out: they are new and
    // belong to that value alone.
    private const string WideLocks =
        """
        SELECT ISNULL(STRING_AGG(CONCAT(x.n, ' ', x.t, ' ', x.m), '; '), '') FROM (
            SELECT DISTINCT OBJECT_NAME(CASE WHEN l.resource_type = 'OBJECT' THEN l.resource_associated_entity_id END) AS n, l.resource_type AS t, l.request_mode AS m
            FROM sys.dm_tran_locks AS l
            WHERE l.resource_database_id = DB_ID() AND l.resource_type = 'OBJECT' AND l.request_mode IN ('S', 'U', 'SIX', 'X')
                  AND OBJECT_SCHEMA_NAME(CASE WHEN l.resource_type = 'OBJECT' THEN l.resource_associated_entity_id END) = 'dbo'
            UNION
            SELECT OBJECT_NAME(page.object_id), info.page_type_desc, page.mode
            FROM (
                SELECT p.object_id, l.request_mode AS mode,
                       CAST(LEFT(l.resource_description, CHARINDEX(':', l.resource_description) - 1) AS int) AS file_id,
                       CAST(RTRIM(SUBSTRING(l.resource_description, CHARINDEX(':', l.resource_description) + 1, 20)) AS int) AS page_id
                FROM sys.dm_tran_locks AS l JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id
                WHERE l.resource_database_id = DB_ID() AND l.resource_type = 'PAGE' AND l.request_mode IN ('S', 'U', 'SIX', 'X')
            ) AS page
            CROSS APPLY sys.dm_db_page_info(DB_ID(), page.file_id, page.page_id, 'DETAILED') AS info
            WHERE info.page_type_desc NOT LIKE 'TEXT%'
        ) AS x
        """;

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();
}
