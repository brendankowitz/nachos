using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.SqlServer.Storage;
using Nachos.DataLayer.SqlServer.Stores;
using Nachos.Testing;
using Shouldly;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>What a user's deletion locks and how its cost grows, with much kept history and in a large session.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamHistoryLockTests(SqlServerFixture fixture)
{
    private const int BatchSize = 500;

    /// <summary>Below the ten seconds a store waits for an application lock, so a deletion that waits for one fails too.</summary>
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(8);

    private static readonly DateTimeOffset Now = new(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Another workspace's restorable conclusions are locked by another transaction; the deletion never asks for them.</summary>
    [Fact]
    public async Task ADeletionDoesNotWaitForAnotherWorkspacesRestorableRows()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var store = database.CreateStore(new FakeTimeProvider(Now));
        var source = await ArrangeAsync(store, "mine");
        await ArrangeAsync(store, "other");
        await ExecuteAsync(database.ConnectionString, Restorable("mine", "r1", 5) + Restorable("other", "x", 5_000));
        await ExecuteAsync(
            database.ConnectionString,
            $"""
            INSERT dbo.ConclusionSources (DerivedId, Position, SourceId)
            SELECT d.Id, 0, s.Id FROM dbo.Conclusions AS d CROSS JOIN dbo.Conclusions AS s
            WHERE d.PublicId LIKE N'r1-%' AND s.PublicId = N'{source}';
            """);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var hold = new SqlCommand(
            "SELECT COUNT(*) FROM dbo.Conclusions WITH (UPDLOCK, ROWLOCK) WHERE PublicId IN (N'x-1', N'x-2500', N'x-5000')", connection, transaction))
        {
            (await hold.ExecuteScalarAsync()).ShouldBe(3);
        }

        await store.Conclusions.TombstoneAsync("mine", source, Ct).WaitAsync(NoWait);

        await transaction.RollbackAsync();
        (await RestorableCountAsync(database, "r1-%")).ShouldBe(0);
        (await RestorableCountAsync(database, "x-%")).ShouldBe(5_000);
    }

    /// <summary>
    /// Another transaction holds the support lock of one workspace's pair, whose ended rows fill the first page of the purge.
    /// The purge tries that pair once, purges the other workspace's row from the next page, and gets the pair's rows once the
    /// lock is free.
    /// </summary>
    [Fact]
    public async Task ThePurgeLeavesABusyPairOutAndPurgesTheOthers()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var clock = new FakeTimeProvider(Now);
        var store = database.CreateStore(clock);
        await ArrangeAsync(store, "busy");
        await ArrangeAsync(store, "other");
        await ExecuteAsync(
            database.ConnectionString, Restorable("busy", "b", SqlConclusionStore.PurgeBatch) + Restorable("other", "o", 1));
        clock.Advance(TimeSpan.FromDays(31));
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var hold = new SqlCommand(
            """
            DECLARE @resource nvarchar(255) =
                (SELECT CONCAT(N'nachos:support:', CollectionId) FROM dbo.Conclusions WHERE PublicId = N'b-1'), @result int;
            EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """,
            connection,
            transaction))
        {
            (await hold.ExecuteScalarAsync()).ShouldBe(0);
        }

        // One wait for the lock takes ten seconds, a second one would end after this.
        (await store.Conclusions.PurgeTombstonesAsync(TimeSpan.FromHours(24), Ct).WaitAsync(TimeSpan.FromSeconds(19))).ShouldBe(1);

        (await RestorableCountAsync(database, "o-%")).ShouldBe(0);
        (await RestorableCountAsync(database, "b-%")).ShouldBe(SqlConclusionStore.PurgeBatch);
        await transaction.RollbackAsync();
        (await store.Conclusions.PurgeTombstonesAsync(TimeSpan.FromHours(24), Ct)).ShouldBe(SqlConclusionStore.PurgeBatch);
        (await RestorableCountAsync(database, "b-%")).ShouldBe(0);
    }

    /// <summary>
    /// A full batch of runs that each marked 100 conclusions, and one run that marked more than a batch may clear: no batch holds a
    /// lock on the whole table, each clears no more than its budget, and together they leave neither a run nor a mark.
    /// </summary>
    [Fact]
    public async Task PruningRunsWithManyMarksNeverLocksTheTable()
    {
        const int MarksOfARun = 100;
        const int MarksOfTheLast = SqlDreamHistory.MarkBatch + 500;
        const int Marks = (SqlDreamHistory.RunBatch * MarksOfARun) + MarksOfTheLast;
        const string Left = "SELECT COUNT(*) FROM dbo.Conclusions WHERE DreamCreatedRunId IS NOT NULL OR DreamDeletedRunId IS NOT NULL";
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var store = database.CreateStore(new FakeTimeProvider(Now));
        await ArrangeAsync(store, "w");
        await ExecuteAsync(
            database.ConnectionString,
            $"""
            INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, Type, [Trigger], StartedAt, CompletedAt, Outcome)
            SELECT CONCAT(N'r', n.value), c.WorkspaceId, c.CollectionId, -n.value, 0, 0, '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00', 0
            FROM GENERATE_SERIES(1, {SqlDreamHistory.RunBatch + 1}) AS n CROSS JOIN dbo.Conclusions AS c WHERE c.Content = N'source';
            INSERT dbo.Conclusions
                (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt, DeletedAt, DreamCreatedRunId, DreamDeletedRunId, DreamDeleteCause)
            SELECT r.WorkspaceId, CONCAT(N'm-', n.value), r.CollectionId, 1, t.Content, HASHBYTES('SHA2_256', t.Content), 0, r.StartedAt,
                   CASE WHEN n.value % 2 = 0 THEN r.StartedAt END, CASE WHEN n.value % 2 = 1 THEN r.Id END,
                   CASE WHEN n.value % 2 = 0 THEN r.Id END, CASE WHEN n.value % 2 = 0 THEN 2 END
            FROM GENERATE_SERIES(1, {Marks}) AS n
            CROSS APPLY (SELECT CONCAT(N'm ', n.value) AS Content) AS t
            JOIN dbo.DreamRuns AS r ON r.PublicId = CONCAT(N'r', CASE WHEN n.value <= {MarksOfTheLast} THEN {SqlDreamHistory.RunBatch + 1}
                                                                      ELSE (n.value - {MarksOfTheLast} - 1) / {MarksOfARun} + 1 END);
            """);

        var left = Marks;
        while (left > 0)
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (var prune = new SqlCommand(SqlDreamHistory.PruneRunsSql, connection, transaction))
            {
                prune.Parameters.AddRange(
                [
                    SqlParameters.Int("@size", SqlDreamHistory.RunBatch),
                    SqlParameters.Int("@marks", SqlDreamHistory.MarkBatch),
                    SqlParameters.Time("@cutoff", Now.AddDays(-30)),
                ]);
                await prune.ExecuteScalarAsync();
            }

            await using (var held = new SqlCommand(
                """
                SELECT COUNT(*) FROM sys.dm_tran_locks
                WHERE request_session_id = @@SPID AND resource_type = 'OBJECT' AND request_mode = 'X' AND resource_database_id = DB_ID()
                  AND resource_associated_entity_id = OBJECT_ID(N'dbo.Conclusions')
                """,
                connection, transaction))
            {
                (await held.ExecuteScalarAsync()).ShouldBe(0, $"{left} marks left");
            }

            await transaction.CommitAsync();
            var now = await ScalarAsync<int>(database.ConnectionString, Left);
            (left - now).ShouldBeInRange(1, SqlDreamHistory.MarkBatch);
            left = now;
        }

        await store.Dreams.PruneRunsAsync(TimeSpan.FromDays(30), Ct);
        (await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM dbo.DreamRuns")).ShouldBe(0);
    }

    /// <summary>
    /// The first batch of a session's purge removes conclusions of one pair only, so it does not wait for the support lock of
    /// a pair whose conclusions a later batch removes.
    /// </summary>
    [Fact]
    public async Task APurgeBatchLocksOnlyWhatItsOwnConclusionsReach()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var store = database.CreateStore(new FakeTimeProvider(Now));
        await ArrangeAsync(store, "w");
        await store.Conclusions.InsertAsync("w", [.. Enumerable.Range(0, BatchSize).Select(i => Told("alice", $"early {i}"))], Ct);
        await store.Conclusions.InsertAsync("w", [Told("bob", "late")], Ct);
        await ExecuteAsync(database.ConnectionString, "DELETE dbo.Conclusions WHERE Content = N'source';");
        var (lease, target) = await BeginDeleteAsync(store);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var hold = new SqlCommand(
            """
            DECLARE @resource nvarchar(255) =
                (SELECT CONCAT(N'nachos:support:', CollectionId) FROM dbo.Conclusions WHERE Content = N'late'), @result int;
            EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """,
            connection,
            transaction))
        {
            (await hold.ExecuteScalarAsync()).ShouldBe(0);
        }

        (await store.Deletion.PurgeBatchAsync(lease, target, BatchSize, Ct).WaitAsync(NoWait)).ShouldBeTrue();

        (await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM dbo.Conclusions")).ShouldBe(1);
        await transaction.RollbackAsync();
        while (await store.Deletion.PurgeBatchAsync(lease, target, BatchSize, Ct))
        {
        }

        (await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM dbo.Conclusions")).ShouldBe(0);
    }

    /// <summary>
    /// 20,000 conclusions, each with one a dream left restorable that derives from it and one with its text: every batch is done well within a command timeout, the last
    /// ones like the first, and each ends the windows that go with its own.
    /// </summary>
    [Fact]
    public async Task ALargeSessionIsPurgedInBatchesOfConstantCost()
    {
        const int Size = 20_000;
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var store = database.CreateStore(new FakeTimeProvider(Now));
        await ArrangeAsync(store, "w");
        await ExecuteAsync(
            database.ConnectionString,
            $"""
            INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, EmbeddingState, CreatedAt)
            SELECT c.WorkspaceId, CONCAT(N's-', n.value), c.CollectionId, c.SessionId, 0, t.Content, HASHBYTES('SHA2_256', t.Content), 0, c.CreatedAt
            FROM GENERATE_SERIES(1, {Size}) AS n CROSS APPLY (SELECT CONCAT(N't ', n.value) AS Content) AS t
            CROSS JOIN dbo.Conclusions AS c WHERE c.Content = N'source';
            {Restorable("w", "d", Size)}
            {Restorable("w", "t", Size)}
            INSERT dbo.ConclusionSources (DerivedId, Position, SourceId)
            SELECT d.Id, 0, s.Id FROM GENERATE_SERIES(1, {Size}) AS n
            JOIN dbo.Conclusions AS d ON d.PublicId = CONCAT(N'd-', n.value)
            JOIN dbo.Conclusions AS s ON s.PublicId = CONCAT(N's-', n.value);
            """);
        var (lease, target) = await BeginDeleteAsync(store);

        var batches = 1;
        while (await store.Deletion.PurgeBatchAsync(lease, target, BatchSize, Ct).WaitAsync(TimeSpan.FromSeconds(30)))
        {
            if (batches == 1)
            {
                (await RestorableCountAsync(database, "d-%")).ShouldBeInRange(Size - BatchSize, Size - BatchSize + 1);
                (await RestorableCountAsync(database, "t-%")).ShouldBeInRange(Size - BatchSize, Size - BatchSize + 1);
            }

            batches++;
        }

        batches.ShouldBeInRange(Size / BatchSize, (Size / BatchSize) + 3);
        (await RestorableCountAsync(database, "d-%")).ShouldBe(0);
        (await RestorableCountAsync(database, "t-%")).ShouldBe(0);
        (await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM dbo.Conclusions WHERE SessionId IS NOT NULL")).ShouldBe(0);
    }

    /// <summary>A workspace with alice and bob in session "s" and one conclusion "source" of alice about herself.</summary>
    private static async Task<string> ArrangeAsync(SqlMemoryStore store, string workspace)
    {
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, "bob", null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, "s", null, null, null, Ct);
        return (await store.Conclusions.InsertAsync(workspace, [Told("alice", "source")], Ct)).Single().PublicId;
    }

    private static NewConclusion Told(string observer, string content) =>
        new(observer, observer, "s", ConclusionLevel.Explicit, content, null, [], null);

    private static async Task<(WorkLease Lease, DeletionTarget Target)> BeginDeleteAsync(SqlMemoryStore store)
    {
        await store.Deletion.BeginDeleteSessionAsync("w", "s", Ct);
        var lease = await store.WorkQueue.TryAcquireAsync(
            "test",
            new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Deletion] = WorkBatchPolicy.Immediate },
            TimeSpan.FromHours(1),
            Ct);
        return (lease.ShouldNotBeNull(), DeletionTarget.Session("w", "s"));
    }

    /// <summary>SQL that adds restorable tombstones named <c>prefix-1</c>... with the text "prefix 1"... to the workspace's pair, outside any session.</summary>
    private static string Restorable(string workspace, string prefix, int count) => string.Create(
        CultureInfo.InvariantCulture,
        $"""
        INSERT dbo.Conclusions
            (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt, DeletedAt, RestorableUntil)
        SELECT c.WorkspaceId, CONCAT(N'{prefix}-', n.value), c.CollectionId, 1, t.Content, HASHBYTES('SHA2_256', t.Content), 0, c.CreatedAt,
               '2026-03-30T12:00:00+00:00', '2026-04-29T12:00:00+00:00'
        FROM GENERATE_SERIES(1, {count}) AS n CROSS APPLY (SELECT CONCAT(N'{prefix} ', n.value) AS Content) AS t
        CROSS JOIN dbo.Conclusions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
        WHERE c.Content = N'source' AND w.Name = N'{workspace}';

        """);

    private static Task<int> RestorableCountAsync(SqlTestDatabase database, string publicIds) => ScalarAsync<int>(
        database.ConnectionString, $"SELECT COUNT(*) FROM dbo.Conclusions WHERE RestorableUntil IS NOT NULL AND PublicId LIKE N'{publicIds}'");
}
