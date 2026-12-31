using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;
using Nachos.DataLayer.SqlServer.Stores;
using Nachos.Testing;
using Shouldly;
using Xunit.Abstractions;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;
using static Nachos.DataLayer.SqlServer.Tests.SqlDreamHistoryPlanTests;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// The history of <see cref="SqlDreamHistoryPlanTests"/> again, under current and stale statistics: the pruning of a run that marked
/// very many conclusions, and the statements of dream commits, run reads, support cascades and session deletions that reach a few
/// conclusions or runs among the retained ones. What each read, and how long it took, is written to the test's output.
/// </summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamRunPlanTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    /// <summary>What the pruned run created, and as many again that it deleted.</summary>
    private const int MarkedEachWay = 5_000;

    /// <summary>The live conclusions of the retained ones' pair: a statement that reaches a few must not read these either.</summary>
    private const int LiveConclusions = 5_000;

    /// <summary>
    /// The pruning loops over the marks of its runs, so a run with many must cost its own marks and nothing of what is retained:
    /// no operator reads more rows than the run marked one way, and all of them together read each mark at most three times (its
    /// index entry, its row, and for a deleted one the check for a restore window).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PruningARunWithManyMarksReadsOnlyThese(bool stale)
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        await SeedAsync(database, stale);
        await ExecuteAsync(database.ConnectionString, $"""
            DECLARE @now datetimeoffset(7) = '2026-03-31T12:00:00+00:00';
            DECLARE @w bigint = (SELECT Id FROM dbo.Workspaces);
            DECLARE @c bigint = (SELECT Id FROM dbo.Collections);
            INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, Type, [Trigger], StartedAt, CompletedAt, Outcome)
            VALUES (N'big', @w, @c, -2000000, 0, 0, DATEADD(day, -31, @now), DATEADD(day, -31, @now), 0);
            DECLARE @run bigint = SCOPE_IDENTITY();
            INSERT dbo.Conclusions
                (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt, DreamCreatedRunId)
            SELECT @w, CONCAT(N'made', n.value), @c, 1, t.Content, HASHBYTES('SHA2_256', t.Content), 0, DATEADD(day, -31, @now), @run
            FROM GENERATE_SERIES(1, {MarkedEachWay}) AS n
            CROSS APPLY (SELECT CONCAT(N'made ', n.value) AS Content) AS t;
            INSERT dbo.Conclusions
                (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt, DeletedAt, DreamDeletedRunId, DreamDeleteCause)
            SELECT @w, CONCAT(N'gone', n.value), @c, 0, t.Content, HASHBYTES('SHA2_256', t.Content), 0, DATEADD(day, -40, @now),
                   DATEADD(day, -31, @now), @run, 0
            FROM GENERATE_SERIES(1, {MarkedEachWay}) AS n
            CROSS APPLY (SELECT CONCAT(N'gone ', n.value) AS Content) AS t;
            """);
        await RefreshStatisticsAsync(database, stale);

        // A budget that covers every mark, so that one batch does all the work and its reads can be counted.
        var plan = await MeasureAsync((2 * MarkedEachWay) + 1);

        var reads = plan.Accesses.Where(access => !access.IsWrite).ToList();
        var total = reads.Sum(access => access.Rows);
        output.WriteLine(
            $"pruning a run with {2 * MarkedEachWay} marks among {RetainedConclusions} retained, {Statistics(stale)}: "
            + $"{total} rows read, {plan.ServerMs} ms in SQL Server, {plan.TotalMs} ms in all");
        foreach (var access in plan.Accesses)
        {
            output.WriteLine($"  {access.Operator} {access.Table}: {access.Rows}");
        }

        plan.Accesses.ShouldAllBe(access => !access.IsScan);
        reads.ShouldAllBe(access => access.Rows <= MarkedEachWay + MostRowsRead);
        total.ShouldBeInRange(2 * MarkedEachWay, (3 * 2 * MarkedEachWay) + MostRowsRead);

        // And one production batch, which stops at its own budget.
        var batch = await MeasureAsync(SqlDreamHistory.MarkBatch);
        batch.Accesses.ShouldAllBe(access => !access.IsScan);
        batch.Accesses.ShouldAllBe(access => access.Rows <= MarkedEachWay + MostRowsRead);

        (await database.CreateStore(new FakeTimeProvider(Now)).Dreams.PruneRunsAsync(TimeSpan.FromDays(30), default))
            .ShouldBe(5, "the run with many marks and the four other old ones");
        (await ScalarAsync<int>(
            database.ConnectionString,
            "SELECT COUNT(*) FROM dbo.Conclusions WHERE DreamCreatedRunId IS NOT NULL OR DreamDeleteCause IS NOT NULL")).ShouldBe(0);

        Task<StatementPlan> MeasureAsync(int marks) => StatementPlan.MeasureAsync(
            database.ConnectionString, SqlDreamHistory.PruneRunsSql,
            SqlParameters.Int("@size", SqlDreamHistory.RunBatch), SqlParameters.Int("@marks", marks), SqlParameters.Time("@cutoff", Now.AddDays(-30)));
    }

    /// <summary>Every statement is measured before any fails the test, so that one run names all that read too much.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoStatementThatReachesAFewReadsWhatIsRetained(bool stale)
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        await SeedAsync(database, stale);
        await SeedFewAsync(database);
        await RefreshStatisticsAsync(database, stale);

        var failures = new List<string>();
        foreach (var (name, sql, parameters, mostRowsRead) in await StatementsAsync(database))
        {
            var plan = await StatementPlan.MeasureAsync(database.ConnectionString, sql, parameters);
            var line = $"{name}, {Statistics(stale)}: {plan}";
            output.WriteLine(line);
            if (plan.Accesses.Count == 0 || plan.Accesses.Any(access => access.IsScan) || plan.RowsRead >= mostRowsRead)
            {
                failures.Add($"{line}; {string.Join(", ", plan.Accesses.Select(access => $"{access.Operator} {access.Table} {access.Rows}"))}");
            }
        }

        failures.ShouldBeEmpty();
    }

    private static string Statistics(bool stale) => stale ? "stale statistics" : "current statistics";

    private static Task RefreshStatisticsAsync(SqlTestDatabase database, bool stale) => stale
        ? Task.CompletedTask
        : ExecuteAsync(
            database.ConnectionString,
            """
            UPDATE STATISTICS dbo.Conclusions WITH FULLSCAN;
            UPDATE STATISTICS dbo.DreamRuns WITH FULLSCAN;
            UPDATE STATISTICS dbo.ConclusionSources WITH FULLSCAN;
            """);

    /// <summary>
    /// Every other retained tombstone derives from the next one, and the pair has <see cref="LiveConclusions"/> live ones. Among them, what the statements are after: a run <c>own</c> of the
    /// same pair that deleted <c>g1</c> and created <c>x1</c> and <c>x2</c>, which derive from it, as <c>f1</c> did, which fell with
    /// it; two live conclusions <c>s1</c> and <c>s2</c>; two of a session; and another pair with three runs, two of which keep a card copy.
    /// </summary>
    private static async Task SeedFewAsync(SqlTestDatabase database)
    {
        await database.CreateStore(new FakeTimeProvider(Now)).Peers.GetOrCreateAsync("w", "q", null, null, default);
        await ExecuteAsync(database.ConnectionString, $"""
            DECLARE @now datetimeoffset(7) = '2026-03-31T12:00:00+00:00';
            DECLARE @w bigint = (SELECT Id FROM dbo.Workspaces);
            DECLARE @c bigint = (SELECT Id FROM dbo.Collections);
            INSERT dbo.ConclusionSources (DerivedId, Position, SourceId)
            SELECT d.Id, 0, s.Id
            FROM GENERATE_SERIES(1, {RetainedConclusions}, 2) AS n
            JOIN dbo.Conclusions AS d ON d.PublicId = CONCAT(N'k', n.value)
            JOIN dbo.Conclusions AS s ON s.PublicId = CONCAT(N'k', n.value + 1);

            INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, Level, Content, ContentHash, EmbeddingState, CreatedAt)
            SELECT @w, CONCAT(N'live', n.value), @c, 0, t.Content, HASHBYTES('SHA2_256', t.Content), 0, @now
            FROM GENERATE_SERIES(1, {LiveConclusions}) AS n
            CROSS APPLY (SELECT CONCAT(N'live ', n.value) AS Content) AS t;

            INSERT dbo.Collections (WorkspaceId, ObserverPeerId, ObservedPeerId, CreatedAt)
            SELECT @w, p.Id, q.Id, @now FROM dbo.Peers AS p, dbo.Peers AS q WHERE p.Name = N'p' AND q.Name = N'q';
            DECLARE @other bigint = SCOPE_IDENTITY();
            INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, Type, [Trigger], StartedAt, CompletedAt, Outcome)
            SELECT CONCAT(N'other', n.value), @w, @other, -3000000 - n.value, 0, 0, @now, @now, 0 FROM GENERATE_SERIES(1, 3) AS n;
            INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, Type, [Trigger], StartedAt)
            VALUES (N'own', @w, @c, -2000000, 0, 0, @now);
            DECLARE @run bigint = SCOPE_IDENTITY();
            INSERT dbo.Sessions (WorkspaceId, Name, LifecycleState, CreatedAt) VALUES (@w, N'leaving', {WriteAdmission.Deleting}, @now);
            DECLARE @session bigint = SCOPE_IDENTITY();

            INSERT dbo.Conclusions
                (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, EmbeddingState, CreatedAt,
                 DeletedAt, DreamCreatedRunId, DreamDeletedRunId, DreamDeleteCause, RestorableUntil)
            SELECT @w, v.Id, @c, v.Session, v.Level, t.Content, HASHBYTES('SHA2_256', t.Content), 0, @now,
                   v.DeletedAt, v.Creator, v.Deleter, v.Cause, CASE WHEN v.Deleter IS NOT NULL THEN DATEADD(day, 30, @now) END
            FROM (VALUES
                (N's1', NULL, 0, NULL, NULL, NULL, NULL),
                (N's2', NULL, 0, NULL, NULL, NULL, NULL),
                (N'g1', NULL, 0, @now, NULL, @run, 1),
                (N'f1', NULL, 1, @now, NULL, @run, 2),
                (N'x1', NULL, 1, NULL, @run, NULL, NULL),
                (N'x2', NULL, 1, NULL, @run, NULL, NULL),
                (N'e1', @session, 0, NULL, NULL, NULL, NULL),
                (N'e2', @session, 0, NULL, NULL, NULL, NULL)) AS v (Id, Session, Level, DeletedAt, Creator, Deleter, Cause)
            CROSS APPLY (SELECT CONCAT(N'text of ', v.Id) AS Content) AS t;
            UPDATE dbo.Conclusions SET DreamReplacedById = (SELECT Id FROM dbo.Conclusions WHERE PublicId = N's2') WHERE PublicId = N'g1';
            INSERT dbo.ConclusionSources (DerivedId, Position, SourceId)
            SELECT d.Id, v.Position, s.Id
            FROM (VALUES (N'f1', 0, N'g1'), (N'x1', 0, N'g1'), (N'x2', 0, N'g1'), (N'x2', 1, N's2')) AS v (Derived, Position, Source)
            JOIN dbo.Conclusions AS d ON d.PublicId = v.Derived
            JOIN dbo.Conclusions AS s ON s.PublicId = v.Source;
            """);
        await ExecuteAsync(
            database.ConnectionString,
            """
            UPDATE dbo.DreamRuns SET CardAfterUpdatedAt = CompletedAt,
                CardAfter = CASE PublicId WHEN N'other1' THEN N'{"entries":["A"],"entry_sources":{"A":["s1","s2"]}}'
                                          ELSE N'{"entries":["B"],"entry_sources":{"B":["purged"]}}' END
            WHERE PublicId IN (N'other1', N'other2');
            """);
    }

    private static async Task<IReadOnlyList<Statement>> StatementsAsync(SqlTestDatabase database)
    {
        var workspace = await IdAsync("Workspaces", "Name = N'w'");
        var collection = await IdAsync("DreamRuns", "PublicId = N'own'", "CollectionId");
        var other = await IdAsync("DreamRuns", "PublicId = N'other1'", "CollectionId");
        var run = await IdAsync("DreamRuns", "PublicId = N'own'");
        var session = await IdAsync("Sessions", "Name = N'leaving'");
        var s1 = await IdAsync("Conclusions", "PublicId = N's1'");
        var s2 = await IdAsync("Conclusions", "PublicId = N's2'");
        var gone = await IdsAsync(database, "PublicId = N'g1'");
        var marked = await IdsAsync(database, "PublicId IN (N'g1', N'x1', N'x2')");
        var leaving = await IdsAsync(database, "PublicId IN (N'e1', N'e2')");
        const string PublicIds = """["g1","s2","x1"]""";
        var list = SqlDreamRunReader.ListSql
            .Replace("{0}", "@workspace", StringComparison.Ordinal).Replace("{1}", "@collection", StringComparison.Ordinal);

        return
        [
            new("the reach of a deletion", SqlDreamHistory.ReachSql, [Text("@ids", marked), Workspace()]),
            new("the reach of a commit", SqlDreamHistory.ReachWithAncestorsSql, [Text("@ids", marked), Workspace()]),
            new("the choice of a session's purge", SqlDreamHistory.SessionBatchSql,
                [SqlParameters.Int("@size", 100), Workspace(), SqlParameters.Long("@session", session)]),
            new("a session's purge", SqlDeletionStore.SessionPurge,
                [
                    SqlParameters.Int("@batch", 100), Workspace(), SqlParameters.Long("@session", session), Text("@chosen", leaving),
                    SqlParameters.Text("@own", "none"),
                ]),
            new("the card copies a deletion clears", SqlDreamHistory.ForgetCardsSql, [Text("@ids", $"[{other}]"), Workspace()]),
            new("the stale card copies a purge clears", SqlDreamHistory.ForgetStaleCardsSql, [Text("@ids", $"[{other}]"), Workspace()]),
            new("whether a card copy cites", SqlDreamHistory.CardsCiteSql,
                [Workspace(), Collection(other), SqlParameters.Text("@cited", "\"g1\"")]),

            // As EF composes them (Paging.ToPageAsync).
            new("the count of a pair's runs", $"SELECT COUNT_BIG(*) FROM ({list}) AS r", [Workspace(), Collection(other)]),
            new("a page of a pair's runs", $"SELECT * FROM ({list}) AS r ORDER BY r.StartedAt DESC, r.Id DESC OFFSET 0 ROWS FETCH NEXT 50 ROWS ONLY",
                [Workspace(), Collection(other)]),
            new("a run", SqlDreamRunReader.RunSql, [Workspace(), SqlParameters.Text("@run", "own")]),
            new("what a run created", SqlDreamRunReader.CreatedSql, [Run(), Workspace()]),
            new("what a run deleted", SqlDreamRunReader.DeletedSql, [Run(), Workspace()]),

            new("the run of an item", SqlDreamRunWriter.IdSql, [SqlParameters.Long("@item", -2_000_000)]),
            new("the card copies of a run", SqlDreamRunWriter.CardSql, [SqlParameters.Long("@id", run)]),
            new("the write of a run's card copies", SqlDreamRunWriter.RecordCardSql,
                [
                    SqlParameters.OptionalLongText("@before", null), SqlParameters.OptionalLongText("@after", null),
                    SqlParameters.OptionalTime("@updatedAt", Now), SqlParameters.Long("@id", run),
                ]),
            new("the end of a run", SqlDreamRunWriter.CompleteSql,
                [Time(), SqlParameters.Byte("@outcome", 0), SqlParameters.Long("@item", -2_000_000)]),
            new("what a card's citations rest on", SqlDreamRunWriter.StandingSql, [Text("@ids", PublicIds), Workspace(), Collection(collection), Run()]),

            new("the deletions of a commit", SqlDreamStore.TombstoneSql,
                [
                    Time(), Collection(collection),
                    Text("@targets", $$"""
                        [{"Id":{{s1}},"Hash":"{{Convert.ToHexString(ContentHash.Of("text of s1"))}}"},
                         {"Id":{{s2}},"Hash":"{{Convert.ToHexString(ContentHash.Of("text of s2"))}}"}]
                        """),
                ]),
            new("the marks of a commit", SqlDreamStore.MarkSql, [Run(), Text("@marks", $$"""[{"Id":{{s1}},"ReplacedById":{{s2}},"Cause":1}]""")]),
            new("the source locks of a commit", SqlDreamStore.LockSourcesSql, [Text("@ids", marked)]),
            new("the live twin of a creation", SqlDreamStore.LiveTwinSql,
                [
                    Collection(collection), SqlParameters.Byte("@level", 1), SqlParameters.Binary("@hash", ContentHash.Of("text of x2")),
                    Text("@content", "text of x2"),
                ]),
            new("the live ones of public ids", SqlDreamStore.LiveIdsSql, [Text("@ids", PublicIds), Workspace(), Collection(collection)]),
            new("the public ids of a commit", SqlDreamStore.ResolveSql, [Text("@ids", PublicIds), Workspace()]),

            new("the support cascade", ConclusionSupportCascade.Round,
                [
                    Text("@frontier", gone), Workspace(), Time(), SqlParameters.OptionalLong("@dreamRun", run),
                    SqlParameters.Byte("@unsupported", (byte)DreamDeleteCause.Unsupported),
                ]),
            new("what the cascade reached", SqlConclusionStore.FallenSql, [Text("@frontier", gone), Workspace(), Time()]),
            new("the sources of an insert", SqlConclusionStore.ResolveSourcesSql, [Text("@ids", PublicIds), Workspace()]),
            new("the targets of a derivation", SqlConclusionStore.ResolveTargetsSql, [Text("@ids", PublicIds), Workspace()]),
            new("the sources of a page", SqlConclusionStore.SourceLinksSql, [Text("@ids", marked), Workspace()]),
            new("what derives from a few", SqlConclusionStore.DerivedFromSql,
                [SqlParameters.Int("@limit", 50), Collection(collection), Workspace(), Text("@ids", """["g1","s2"]""")],
                // It checks each live conclusion of the pair for such a source: its index entry, its row and its source.
                MostRowsRead: (3 * LiveConclusions) + SqlDreamHistoryPlanTests.MostRowsRead),
        ];

        SqlParameter Workspace() => SqlParameters.Long("@workspace", workspace);
        SqlParameter Run() => SqlParameters.Long("@run", run);
        static SqlParameter Collection(long id) => SqlParameters.Long("@collection", id);
        static SqlParameter Text(string name, string value) => SqlParameters.LongText(name, value);
        static SqlParameter Time() => SqlParameters.Time("@now", Now);
        Task<long> IdAsync(string table, string where, string column = "Id") =>
            ScalarAsync<long>(database.ConnectionString, $"SELECT {column} FROM dbo.{table} WHERE {where}");
    }

    private sealed record Statement(
        string Name, string Sql, SqlParameter[] Parameters, long MostRowsRead = SqlDreamHistoryPlanTests.MostRowsRead);
}
