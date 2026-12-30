using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.SqlServer.Storage;
using Nachos.DataLayer.SqlServer.Stores;
using Nachos.Testing;
using Shouldly;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// The revocation, the purges and the pruning with a month of retained history in the tables: the statements production runs, their actual
/// plans captured with <c>SET STATISTICS XML</c>, seek past what is retained instead of reading it.
/// </summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamHistoryPlanTests(SqlServerFixture fixture)
{
    private const int RetainedConclusions = 20_000;
    private const int RetainedRuns = 5_000;

    /// <summary>Far above what the few due rows cost, far below what is retained.</summary>
    private const long MostRowsRead = 500;

    private static readonly DateTimeOffset Now = new(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);

    /// <param name="stale">Whether the statistics are those of the nearly empty tables, before the history was written.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoStatementReadsWhatIsRetained(bool stale)
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        await SeedAsync(database, stale);
        var workspace = await ScalarAsync<long>(database.ConnectionString, "SELECT Id FROM dbo.Workspaces");
        var dream = await IdsAsync(database, "PublicId IN (N'k1', N'k2', N'k3')");
        var expired = await IdsAsync(database, "PublicId IN (N'd6', N'd7', N'd8')");

        await ShouldSeekAsync(
            database, "revoke", SqlDreamHistory.RevokeSql, SqlParameters.LongText("@ids", dream), SqlParameters.Long("@workspace", workspace));
        // It has the text of k1, one of the 20,000 kept in its collection.
        var same = await IdsAsync(database, "PublicId = N'same'");
        foreach (var sql in new[] { SqlDreamHistory.TwinsSql, SqlDreamHistory.LockTwinsSql })
        {
            await ShouldSeekAsync(
                database, "same text", sql, SqlParameters.LongText("@ids", same), SqlParameters.Long("@workspace", workspace));
        }

        await ShouldSeekAsync(
            database, "keep", SqlDreamHistory.KeepSql,
            SqlParameters.LongText("@ids", dream),
            SqlParameters.Long("@workspace", workspace),
            SqlParameters.OptionalTime("@until", Now.AddDays(30)),
            SqlParameters.Time("@now", Now));
        await ShouldSeekAsync(
            database, "purge by age", SqlConclusionStore.PurgeSql,
            SqlParameters.Int("@size", SqlConclusionStore.PurgeBatch), SqlParameters.Time("@cutoff", Now.AddDays(-1)));
        await ShouldSeekAsync(
            database, "ended windows", SqlDreamHistory.ExpiredSql,
            SqlParameters.Int("@size", SqlConclusionStore.PurgeBatch),
            SqlParameters.Time("@now", Now),
            SqlParameters.Time("@cutoff", Now.AddDays(-1)));
        foreach (var sql in new[] { SqlDreamHistory.LockExpiredSql, SqlDreamHistory.DeleteExpiredSql })
        {
            await ShouldSeekAsync(
                database, "purge of ended windows", sql,
                SqlParameters.LongText("@ids", expired),
                SqlParameters.Time("@now", Now),
                SqlParameters.Time("@cutoff", Now.AddDays(-1)));
        }

        await ShouldSeekAsync(
            database, "run pruning", SqlDreamHistory.PruneRunsSql,
            SqlParameters.Int("@size", 50), SqlParameters.Time("@cutoff", Now.AddDays(-30)));
    }

    /// <summary>The same through the store: only what is due goes.</summary>
    [Fact]
    public async Task OnlyWhatIsDueGoes()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        await SeedAsync(database, stale: false);
        var store = database.CreateStore(new FakeTimeProvider(Now));

        (await store.Conclusions.PurgeTombstonesAsync(TimeSpan.FromHours(24), default)).ShouldBe(8, "five by age and three by window");
        (await store.Dreams.PruneRunsAsync(TimeSpan.FromDays(30), default)).ShouldBe(4);

        (await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM dbo.Conclusions WHERE DeletedAt IS NOT NULL")).ShouldBe(RetainedConclusions);
        (await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM dbo.DreamRuns")).ShouldBe(RetainedRuns);
        (await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, default)).ShouldBe(2, "a kept tombstone is not pending");
    }

    /// <summary>
    /// Two live conclusions, one of them with the text of a tombstone; <see cref="RetainedConclusions"/> tombstones spread over the last 29 days, each restorable for 30
    /// from its deletion and marked by one of <see cref="RetainedRuns"/> runs; and what is due: five tombstones without a window,
    /// three whose window has ended, and four old runs, two of which never completed.
    /// </summary>
    private static async Task SeedAsync(SqlTestDatabase database, bool stale)
    {
        var store = database.CreateStore(new FakeTimeProvider(Now));
        await store.Workspaces.GetOrCreateAsync("w", null, null, default);
        await store.Peers.GetOrCreateAsync("w", "p", null, null, default);
        await store.Conclusions.InsertAsync("w", [new NewConclusion("p", "p", null, ConclusionLevel.Explicit, "live", null, [], null)], default);
        if (stale)
        {
            await ExecuteAsync(
                database.ConnectionString,
                """
                ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
                UPDATE STATISTICS dbo.Conclusions WITH FULLSCAN;
                UPDATE STATISTICS dbo.DreamRuns WITH FULLSCAN;
                """);
        }

        await ExecuteAsync(database.ConnectionString, $"""
            DECLARE @now datetimeoffset(7) = '2026-03-31T12:00:00+00:00';
            DECLARE @w bigint = (SELECT Id FROM dbo.Workspaces);
            DECLARE @c bigint = (SELECT Id FROM dbo.Collections);
            INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, Type, [Trigger], StartedAt, CompletedAt, Outcome)
            SELECT CONCAT(N'r', n.value), @w, @c, -n.value, 0, 0, DATEADD(second, -400 * n.value, @now), DATEADD(second, -400 * n.value, @now), 0
            FROM GENERATE_SERIES(1, {RetainedRuns}) AS n;
            INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, Type, [Trigger], StartedAt, CompletedAt, Outcome)
            SELECT CONCAT(N'old', n.value), @w, @c, -1000000 - n.value, 0, 0, DATEADD(day, -31, @now),
                   CASE WHEN n.value <= 2 THEN DATEADD(day, -31, @now) END, CASE WHEN n.value <= 2 THEN 0 END
            FROM GENERATE_SERIES(1, 4) AS n;
            INSERT dbo.Conclusions
                (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt, DeletedAt, DreamDeletedRunId, RestorableUntil)
            SELECT @w, CONCAT(N'k', n.value), @c, 0, t.Content, HASHBYTES('SHA2_256', t.Content), 0, DATEADD(day, -40, @now),
                   d.DeletedAt, r.Id, DATEADD(day, 30, d.DeletedAt)
            FROM GENERATE_SERIES(1, {RetainedConclusions}) AS n
            CROSS APPLY (SELECT DATEADD(second, -125 * n.value, @now) AS DeletedAt) AS d
            CROSS APPLY (SELECT CONCAT(N'kept ', n.value) AS Content) AS t
            JOIN dbo.DreamRuns AS r ON r.PublicId = CONCAT(N'r', (n.value - 1) % {RetainedRuns} + 1);
            INSERT dbo.Conclusions
                (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt, DeletedAt, RestorableUntil)
            SELECT @w, CONCAT(N'd', n.value), @c, 0, N'due', HASHBYTES('SHA2_256', N'due'), 0, DATEADD(day, -40, @now),
                   DATEADD(day, -31, @now), CASE WHEN n.value > 5 THEN DATEADD(day, -1, @now) END
            FROM GENERATE_SERIES(1, 8) AS n;
            INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt)
            SELECT @w, N'same', @c, 1, N'kept 1', HASHBYTES('SHA2_256', N'kept 1'), 0, @now;
            """);
        if (!stale)
        {
            await ExecuteAsync(
                database.ConnectionString,
                "UPDATE STATISTICS dbo.Conclusions WITH FULLSCAN; UPDATE STATISTICS dbo.DreamRuns WITH FULLSCAN;");
        }
    }

    /// <summary>The ids of the conclusions <paramref name="where"/> (fixed SQL) names, as a JSON array.</summary>
    private static async Task<string> IdsAsync(SqlTestDatabase database, string where) =>
        (await ScalarAsync<string>(
            database.ConnectionString, $"SELECT CONCAT('[', STRING_AGG(Id, ','), ']') FROM dbo.Conclusions WHERE {where}")).ShouldNotBeNull();

    /// <summary>
    /// Runs the statement in a transaction that is rolled back, and checks every access its actual plans make to the two tables:
    /// none is a scan, and together they read few rows.
    /// </summary>
    private static async Task ShouldSeekAsync(SqlTestDatabase database, string because, string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        var plans = new List<XDocument>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        plans.Add(XDocument.Parse(text));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        await transaction.RollbackAsync();
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var accesses = plans.Descendants(ns + "RelOp")
            .Select(op => (
                Operator: (string)op.Attribute("PhysicalOp")!,
                // The operator's own object, not one of an operator below it.
                Table: (string?)op.Elements().Where(e => e.Name != ns + "RelOp").Elements(ns + "Object").FirstOrDefault()?.Attribute("Table"),
                Read: op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                    .Sum(t => long.Parse((string?)t.Attribute("ActualRowsRead") ?? (string)t.Attribute("ActualRows")!, CultureInfo.InvariantCulture))))
            .Where(access => access.Table is "[Conclusions]" or "[DreamRuns]")
            .ToList();
        accesses.ShouldNotBeEmpty(because);
        accesses.ShouldAllBe(access => !access.Operator.Contains("Scan", StringComparison.Ordinal), because);
        accesses.Sum(access => access.Read).ShouldBeLessThan(MostRowsRead, because);
    }
}
