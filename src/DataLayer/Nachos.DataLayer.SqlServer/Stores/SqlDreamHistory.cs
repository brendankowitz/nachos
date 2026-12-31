using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <summary>
/// Which tombstones a dream leaves restorable (<c>RestorableUntil</c>), what ends that, and how the history is purged. The
/// invariant: a restorable conclusion never derives, through any of its sources and transitively, from one that is purged or
/// was deleted without being restorable. Nor does one keep the text of a conclusion of its pair that a user deleted after it.
/// And every conclusion that a run's card copy cites is live or restorable: what ends that for one also removes the copy.
/// </summary>
/// <remarks>
/// <para>
/// <b>Locks.</b> Every transaction that opens or ends a restore window first takes the support locks
/// (<see cref="SqlConclusionStore.LockSupportAsync"/>) of every collection holding a row it can reach, in one ascending pass:
/// a deletion those of what derives from its rows and their twins (<see cref="LockDeletionAsync"/>), a dream commit those of what derives from its targets and of everything
/// these derive from. A window opened on a row and a deletion of anything it derives from therefore share the lock of the
/// row's collection, so one runs after the other and reads what the other committed.
/// </para>
/// <para>
/// The pass sits where the single support lock always sat: after the lease row and the workspace and session admission,
/// before any refresh application lock, work item, collection, conclusion, run or card row. All holders take the locks in the
/// same place and the same order and take none later, so no cycle can pass through them. A collection reached only after the
/// locks are held would have to be locked out of order; that attempt fails as contention instead and is retried.
/// </para>
/// <para>
/// <b>Indexes.</b> A statement that reaches conclusions by id names the primary key. <c>FORCESEEK</c> alone would also allow a
/// range seek on another of its predicates, such as every restorable row of the database, which it would read and lock,
/// other workspaces' included.
/// </para>
/// </remarks>
internal static partial class SqlDreamHistory
{
    /// <summary>Runs pruned per transaction, at most.</summary>
    internal const int RunBatch = 50;

    /// <summary>
    /// Conclusions whose marks one pruning transaction clears, at most, whatever the number of its runs: a run marks everything
    /// that falls with what it deletes, so there is no limit on what one marks. Each row is locked in the table and twice in the
    /// index of its mark, and this keeps a statement below lock escalation (about 5000 locks).
    /// </summary>
    internal const int MarkBatch = 2_000;

    /// <summary>
    /// What a statement of a session's purge may take: a batch removes up to 4,000 rows with their vectors, and must not fail
    /// at the default 30 seconds each time it is retried.
    /// </summary>
    private const int LongStatementSeconds = 300;

    private const string GivenIds = "SELECT DISTINCT Id FROM OPENJSON(@ids) WITH (Id bigint '$')";

    private const string WalkState = "DECLARE @round int, @added int;";

    private const string EmptyIds = "TABLE (Id bigint PRIMARY KEY, Round int NOT NULL);";

    /// <summary>The conclusions <see cref="LockSessionBatchAsync"/> chose, as <c>r</c>: all that a session's purge batch may remove.</summary>
    internal const string ChosenConclusions =
        "(SELECT DISTINCT Id FROM OPENJSON(@chosen) WITH (Id bigint '$')) AS k JOIN dbo.Conclusions AS r WITH (INDEX(PK_Conclusions), FORCESEEK) ON r.Id = k.Id";

    private static readonly string Derived = Walk("@reached", from: "SourceId", to: "DerivedId");

    /// <summary>The collections of the given conclusions and of what derives from them.</summary>
    internal static readonly string ReachSql = Reach(withAncestors: false);

    /// <summary><see cref="ReachSql"/>, and the collections of everything all these derive from.</summary>
    internal static readonly string ReachWithAncestorsSql = Reach(withAncestors: true);

    internal static readonly string RevokeSql = $"""
        {WalkState}
        DECLARE @reached {EmptyIds}
        INSERT @reached (Id, Round) SELECT Id, 0 FROM ({GivenIds}) AS s;
        {Derived}
        UPDATE c SET RestorableUntil = NULL
        OUTPUT inserted.CollectionId AS [Value]
        FROM @reached AS r JOIN dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) ON c.Id = r.Id
        WHERE c.WorkspaceId = @workspace AND c.RestorableUntil IS NOT NULL;
        """;

    /// <summary>
    /// <c>@barred</c> starts as the ancestors that are purged, or deleted and not restorable now; the rows this commit
    /// tombstoned (round 0) are themselves being decided, so they bar nothing on their own.
    /// </summary>
    internal static readonly string KeepSql = $"""
        {WalkState}
        DECLARE @lineage {EmptyIds}
        DECLARE @barred {EmptyIds}
        DECLARE @kept TABLE (Id bigint PRIMARY KEY, CollectionId bigint NOT NULL, RestorableUntil datetimeoffset(7) NULL);
        INSERT @lineage (Id, Round) SELECT Id, 0 FROM ({GivenIds}) AS s;
        {Walk("@lineage", from: "DerivedId", to: "SourceId")}
        INSERT @barred (Id, Round)
        SELECT l.Id, 0 FROM @lineage AS l LEFT JOIN dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) ON c.Id = l.Id
        WHERE l.Round > 0
          AND (c.Id IS NULL OR (c.DeletedAt IS NOT NULL AND (c.RestorableUntil IS NULL OR c.RestorableUntil <= @now)));
        {Walk("@barred", from: "SourceId", to: "DerivedId", "AND EXISTS (SELECT 1 FROM @lineage AS l WHERE l.Id = cs.DerivedId)")}
        UPDATE c SET Embedding = NULL, EmbeddingState = 0,
                     InternalMetadata = JSON_MODIFY(c.InternalMetadata, '$.{VectorSpace.ModelMetadataKey}', NULL),
                     RestorableUntil = CASE WHEN EXISTS (SELECT 1 FROM @barred AS b WHERE b.Id = c.Id) THEN NULL ELSE @until END
        OUTPUT inserted.Id, inserted.CollectionId, inserted.RestorableUntil INTO @kept (Id, CollectionId, RestorableUntil)
        FROM @lineage AS l JOIN dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) ON c.Id = l.Id
        WHERE l.Round = 0 AND c.WorkspaceId = @workspace;
        SELECT Id, CollectionId FROM @kept WHERE RestorableUntil IS NULL;
        """;

    /// <summary>The twins of the listed conclusions: the restorable ones of the same collection with the same text, at any level.</summary>
    internal static readonly string TwinsSql = Twins(locks: "");

    /// <summary><see cref="TwinsSql"/>, and the listed conclusions stay locked, so that their text cannot change before they are deleted.</summary>
    internal static readonly string LockTwinsSql = Twins(locks: "UPDLOCK, ROWLOCK, ");

    /// <summary>
    /// The conclusions whose restore window has ended, oldest window first, without those of the <c>@busy</c> collections, a JSON
    /// array of ids. Seeks past every row still restorable.
    /// </summary>
    internal const string ExpiredSql = """
        SELECT TOP (@size) Id, WorkspaceId, CollectionId
        FROM dbo.Conclusions WITH (INDEX(IX_Conclusions_RestorableUntil_DeletedAt), FORCESEEK)
        WHERE RestorableUntil <= @now AND DeletedAt <= @cutoff
          AND CollectionId NOT IN (SELECT Id FROM OPENJSON(@busy) WITH (Id bigint '$') WHERE Id IS NOT NULL)
        ORDER BY RestorableUntil, DeletedAt, Id
        """;

    /// <summary>
    /// Those of the listed conclusions that are still due, locked, so that they stay so until the transaction ends. Their
    /// links are deleted before they are: a row that is not due must keep them.
    /// </summary>
    internal const string LockExpiredSql = $"""
        SELECT c.Id AS [Value]
        FROM ({GivenIds}) AS k JOIN dbo.Conclusions AS c WITH (UPDLOCK, ROWLOCK, INDEX(PK_Conclusions), FORCESEEK) ON c.Id = k.Id
        WHERE c.DeletedAt <= @cutoff AND (c.RestorableUntil IS NULL OR c.RestorableUntil <= @now)
        """;

    /// <summary>Deletes the conclusions of <see cref="LockExpiredSql"/>, after their window was ended.</summary>
    internal const string DeleteExpiredSql = $"""
        DECLARE @batch TABLE (Id bigint PRIMARY KEY);
        INSERT @batch (Id) {GivenIds};
        DELETE cs FROM dbo.ConclusionSources AS cs WITH (FORCESEEK) JOIN @batch AS b ON b.Id = cs.DerivedId;
        DELETE c FROM dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) JOIN @batch AS b ON b.Id = c.Id
        WHERE c.DeletedAt <= @cutoff AND (c.RestorableUntil IS NULL OR c.RestorableUntil <= @now);
        SELECT @@ROWCOUNT AS [Value];
        """;

    /// <summary>
    /// One batch of <see cref="PruneRunsAsync"/>. Two seeks by age, one for completed runs and one for those that never
    /// completed, so the runs still kept are not read. It clears at most <c>@marks</c> marks; when that is not all, it deletes no
    /// run and returns -1, and a later batch goes on with those left. The updates are driven from the batch: left to choose, stale statistics
    /// make SQL Server read every marked conclusion instead.
    /// </summary>
    internal const string PruneRunsSql = """
        DECLARE @runs TABLE (Id bigint PRIMARY KEY);
        DECLARE @cleared int, @deleted int = -1;
        INSERT @runs (Id)
        SELECT TOP (@size) r.Id
        FROM (
            SELECT Id, WorkItemId FROM dbo.DreamRuns WITH (INDEX(IX_DreamRuns_CompletedAt_StartedAt), FORCESEEK) WHERE CompletedAt <= @cutoff
            UNION ALL
            SELECT Id, WorkItemId FROM dbo.DreamRuns WITH (INDEX(IX_DreamRuns_CompletedAt_StartedAt), FORCESEEK) WHERE CompletedAt IS NULL AND StartedAt <= @cutoff) AS r
        WHERE NOT EXISTS (SELECT 1 FROM dbo.WorkItems AS i WITH (FORCESEEK) WHERE i.Id = r.WorkItemId AND i.Status IN (0, 1))
          AND NOT EXISTS (
              SELECT 1 FROM dbo.Conclusions AS c WITH (INDEX(IX_Conclusions_DreamDeletedRunId), FORCESEEK)
              WHERE c.DreamDeletedRunId = r.Id AND c.RestorableUntil IS NOT NULL);
        UPDATE TOP (@marks) c SET DreamCreatedRunId = NULL
        FROM @runs AS r JOIN dbo.Conclusions AS c WITH (FORCESEEK) ON c.DreamCreatedRunId = r.Id
        OPTION (FORCE ORDER, LOOP JOIN);
        SET @cleared = @@ROWCOUNT;
        UPDATE TOP (@marks - @cleared) c SET DreamDeletedRunId = NULL, DreamReplacedById = NULL, DreamDeleteCause = NULL
        FROM @runs AS r JOIN dbo.Conclusions AS c WITH (FORCESEEK) ON c.DreamDeletedRunId = r.Id
        OPTION (FORCE ORDER, LOOP JOIN);
        SET @cleared += @@ROWCOUNT;
        IF @cleared < @marks
        BEGIN
            DELETE d FROM dbo.DreamRuns AS d WITH (FORCESEEK) JOIN @runs AS r ON r.Id = d.Id;
            SET @deleted = @@ROWCOUNT;
        END;
        SELECT @deleted AS [Value];
        """;

    /// <summary>
    /// Takes the support locks a user's deletion of <paramref name="ids"/> needs: those of <paramref name="collectionIds"/>
    /// and of every collection with a row derived from one of the ids or of their twins, the restorable conclusions of the
    /// same collection with the same text. Then locks the conclusions themselves.
    /// </summary>
    /// <returns>The twins, whose restore window the deletion ends too.</returns>
    /// <exception cref="DreamEnqueueContentionException">A lock failed, or the reach grew meanwhile (transient).</exception>
    public static async Task<IReadOnlyList<long>> LockDeletionAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<long> ids, IReadOnlyCollection<long> collectionIds, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var expected = await TwinsAsync(db, TwinsSql, workspaceId, ids, ct);
        var locked = await ReachAsync(db, workspaceId, [.. ids, .. expected], collectionIds, withAncestors: false, ct);
        await SqlConclusionStore.LockSupportAsync(db, locked, ct);
        var twins = await TwinsAsync(db, LockTwinsSql, workspaceId, ids, ct);
        RequireLocked(await ReachAsync(db, workspaceId, [.. ids, .. twins], collectionIds, withAncestors: false, ct), locked);
        return twins;
    }

    /// <summary>The first conclusions of a session, by id.</summary>
    internal const string SessionBatchSql = """
        SELECT TOP (@size) Id, CollectionId FROM dbo.Conclusions WITH (INDEX(IX_Conclusions_Workspace_Session), FORCESEEK)
        WHERE WorkspaceId = @workspace AND SessionId = @session ORDER BY Id
        """;

    /// <summary>
    /// Chooses the conclusions of a session, which is being deleted, that one purge batch of <paramref name="size"/> rows may
    /// remove, takes the locks of <see cref="LockDeletionAsync"/> for these alone, and gives the batch time to finish. The
    /// batch removes no other conclusion, so its cost does not grow with the session.
    /// </summary>
    /// <returns>
    /// The chosen ids as the parameter <c>@chosen</c>, a JSON array, and their twins. The window of a twin may end in an earlier
    /// batch than the one that removes its conclusion, when other rows used up the budget: the session goes in any case.
    /// </returns>
    /// <exception cref="DreamEnqueueContentionException">A lock failed, or the reach grew meanwhile (transient).</exception>
    public static async Task<SessionBatch> LockSessionBatchAsync(
        NachosDbContext db, long workspaceId, long sessionId, int size, CancellationToken ct)
    {
        AllowLongStatements(db);
        var chosen = await db.Database
            .SqlQueryRaw<ConclusionKey>(
                SessionBatchSql,
                SqlParameters.Int("@size", Math.Min(size, SqlConclusionStore.PurgeBatch)),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@session", sessionId))
            .ToListAsync(ct);
        long[] ids = [.. chosen.Select(row => row.Id)];
        var twins = await LockDeletionAsync(db, workspaceId, ids, [.. chosen.Select(row => row.CollectionId)], ct);
        return new SessionBatch(SqlParameters.LongText("@chosen", JsonSerializer.Serialize(ids)), twins);
    }

    /// <summary>
    /// Takes the support locks of a dream commit in <paramref name="collectionId"/> that deletes <paramref name="targetIds"/>:
    /// its own collection's, those its cascade can reach, and those of everything these rows derive from.
    /// </summary>
    /// <exception cref="DreamEnqueueContentionException">A lock failed, or the reach grew meanwhile (transient).</exception>
    public static Task LockCommitAsync(
        NachosDbContext db, long workspaceId, long collectionId, IReadOnlyCollection<long> targetIds, CancellationToken ct) =>
        targetIds.Count == 0
            ? SqlConclusionStore.LockSupportAsync(db, [collectionId], ct)
            : LockReachAsync(db, workspaceId, targetIds, [collectionId], withAncestors: true, ct);

    /// <summary>
    /// Finishes the tombstones one dream commit made: each loses its embedding, and each that the invariant allows is
    /// restorable until <paramref name="until"/> (null: none is). When one is not, the runs of its pair, and of each pair where
    /// something stops being restorable with it, lose their card copies. The caller holds <see cref="LockCommitAsync"/>.
    /// </summary>
    public static async Task KeepAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<long> tombstonedIds, DateTimeOffset? until, DateTimeOffset now, CancellationToken ct)
    {
        var closed = await db.Database
            .SqlQueryRaw<ConclusionKey>(
                KeepSql,
                IdsParameter(tombstonedIds),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.OptionalTime("@until", until),
                SqlParameters.Time("@now", now))
            .ToListAsync(ct);
        if (closed.Count == 0)
        {
            return;
        }

        var revoked = await RevokeAsync(db, workspaceId, [.. closed.Select(row => row.Id)], ct);
        await ForgetCardsAsync(db, workspaceId, [.. closed.Select(row => row.CollectionId).Union(revoked)], ct);
    }

    /// <summary>
    /// Ends the restore window of <paramref name="goneIds"/> (stored or not) and of every conclusion that derives from one
    /// through any source, transitively; returns the collections of those that had one. The caller holds the support locks of
    /// all of these.
    /// </summary>
    public static async Task<IReadOnlySet<long>> RevokeAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<long> goneIds, CancellationToken ct) =>
        goneIds.Count == 0
            ? new HashSet<long>()
            : (await db.Database
                .SqlQueryRaw<long>(RevokeSql, IdsParameter(goneIds), SqlParameters.Long("@workspace", workspaceId))
                .ToListAsync(ct)).ToHashSet();

    /// <summary>Clears the card copies of every run of the given collections.</summary>
    internal const string ForgetCardsSql = """
        UPDATE r SET CardBefore = NULL, CardAfter = NULL
        FROM OPENJSON(@ids) WITH (Id bigint '$') AS k
        JOIN dbo.DreamRuns AS r WITH (FORCESEEK (IX_DreamRuns_Workspace_Collection_StartedAt (WorkspaceId, CollectionId)))
          ON r.WorkspaceId = @workspace AND r.CollectionId = k.Id
        WHERE r.CardBefore IS NOT NULL OR r.CardAfter IS NOT NULL
        OPTION (FORCE ORDER, LOOP JOIN)
        """;

    /// <summary>Removes the card copies of every run of the collections.</summary>
    public static async Task ForgetCardsAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<long> collectionIds, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(
            ForgetCardsSql,
            [IdsParameter(collectionIds), SqlParameters.Long("@workspace", workspaceId)],
            ct);

    /// <summary>
    /// Clears the card copies of those runs of the given collections that cite a conclusion neither live nor restorable: one
    /// that is purged, or that stopped being restorable.
    /// </summary>
    internal const string ForgetStaleCardsSql = """
        UPDATE r SET CardBefore = NULL, CardAfter = NULL
        FROM OPENJSON(@ids) WITH (Id bigint '$') AS k
        JOIN dbo.DreamRuns AS r WITH (FORCESEEK (IX_DreamRuns_Workspace_Collection_StartedAt (WorkspaceId, CollectionId)))
          ON r.WorkspaceId = @workspace AND r.CollectionId = k.Id
        WHERE EXISTS (
            SELECT 1
            FROM (VALUES (r.CardBefore), (r.CardAfter)) AS copy (Json)
            CROSS APPLY OPENJSON(copy.Json, '$.entry_sources') AS entry
            CROSS APPLY OPENJSON(entry.[value]) WITH (PublicId nvarchar(32) '$') AS cited
            WHERE NOT EXISTS (
                SELECT 1 FROM dbo.Conclusions AS c WITH (INDEX(UQ_Conclusions_PublicId), FORCESEEK)
                WHERE c.PublicId = cited.PublicId COLLATE Latin1_General_100_BIN2_UTF8 AND c.WorkspaceId = @workspace
                  AND (c.DeletedAt IS NULL OR c.RestorableUntil IS NOT NULL)))
        OPTION (FORCE ORDER, LOOP JOIN)
        """;

    /// <summary>1 when the pair's card, or a copy one of its runs keeps, holds <c>@cited</c>.</summary>
    internal const string CardsCiteSql = """
        SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.Collections AS k
                JOIN dbo.PeerCards AS p
                  ON p.WorkspaceId = k.WorkspaceId AND p.ObserverPeerId = k.ObserverPeerId AND p.ObservedPeerId = k.ObservedPeerId
                WHERE k.Id = @collection AND k.WorkspaceId = @workspace
                  AND CHARINDEX(@cited, p.EntrySources COLLATE Latin1_General_100_BIN2) > 0)
            OR EXISTS (
                SELECT 1 FROM dbo.DreamRuns AS r WITH (FORCESEEK)
                WHERE r.WorkspaceId = @workspace AND r.CollectionId = @collection
                  AND (CHARINDEX(@cited, r.CardBefore COLLATE Latin1_General_100_BIN2) > 0
                    OR CHARINDEX(@cited, r.CardAfter COLLATE Latin1_General_100_BIN2) > 0))
            THEN 1 ELSE 0 END AS [Value]
        """;

    /// <summary>
    /// Whether an entry of the pair's card, or of a copy one of its runs keeps, rests on <paramref name="publicId"/>. The
    /// caller holds the collection's support lock, which every writer of these holds too.
    /// </summary>
    /// <remarks>
    /// The stored JSON is searched for the id as a whole string. Quotes inside an entry's text are escaped, so only an entry
    /// that is the id and nothing else could match besides; that costs one spare refresh.
    /// </remarks>
    public static async Task<bool> CardsCiteAsync(
        NachosDbContext db, long workspaceId, long collectionId, string publicId, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<int>(
                CardsCiteSql,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@collection", collectionId),
                SqlParameters.Text("@cited", JsonSerializer.Serialize(publicId)))
            .ToListAsync(ct))
        .Single() == 1;

    /// <summary>
    /// Deletes the conclusions whose restore window has ended and that were tombstoned by <paramref name="cutoff"/>.
    /// </summary>
    /// <remarks>
    /// One transaction per collection and batch, under the support locks of all that derives from the batch: a purged row takes the links to its own
    /// sources with it, so what still derives from it is revoked first, or a later deletion of one of those sources could not
    /// reach it any more. For the same reason the card copies that cite a purged or revoked row go too; the others stay. No user deleted these, so their twins are left. The list is a snapshot, so each row is locked and checked again first.
    /// <para>
    /// A collection whose locks are not to be had is tried once per call: its transaction is rolled back, the failure is
    /// logged, no later page lists it, and the next call tries it again. The other collections are purged all the same.
    /// </para>
    /// </remarks>
    public static async Task<int> PurgeExpiredAsync(SqlStoreRuntime runtime, DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct)
    {
        var total = 0;
        var busy = new HashSet<long>();
        while (true)
        {
            List<ExpiredRow> expired;
            await using (var db = await runtime.OpenAsync(ct))
            {
                expired = await db.Database
                    .SqlQueryRaw<ExpiredRow>(
                        ExpiredSql,
                        SqlParameters.Int("@size", SqlConclusionStore.PurgeBatch),
                        SqlParameters.Time("@now", now),
                        SqlParameters.Time("@cutoff", cutoff),
                        SqlParameters.LongText("@busy", JsonSerializer.Serialize(busy)))
                    .ToListAsync(ct);
            }

            foreach (var collection in expired.GroupBy(row => (row.WorkspaceId, row.CollectionId)))
            {
                var (workspaceId, collectionId) = collection.Key;
                long[] ids = [.. collection.Select(row => row.Id)];
                try
                {
                    total += await PurgeAsync(runtime, workspaceId, collectionId, ids, cutoff, now, ct);
                }
                catch (Exception ex) when (IsContention(ex) && !ct.IsCancellationRequested)
                {
                    busy.Add(collectionId);
                    LogPurgePostponed(runtime.Logger, collectionId, ex);
                }
            }

            if (expired.Count < SqlConclusionStore.PurgeBatch)
            {
                return total;
            }
        }
    }

    /// <summary>
    /// Deletes, in batches, the runs that ended (or, never completed, began) by <paramref name="cutoff"/>, and clears the marks
    /// that name them. Runs of an open item, and runs that deleted a conclusion with a restore window, are left.
    /// </summary>
    /// <remarks>
    /// It takes no support lock: a run it deletes has no commit left to write it, and like a deletion it locks conclusions
    /// before runs. A batch that only clears marks commits them: its runs are past keeping, and stay until a later batch, or
    /// the next call, has cleared the rest. Two writers that meet on the marks in different orders end as a deadlock victim, which is retried.
    /// </remarks>
    public static async Task<int> PruneRunsAsync(SqlStoreRuntime runtime, DateTimeOffset cutoff, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var pruned = await DeadlockRetry.RunAsync(
                async attempt =>
                {
                    await using var db = await runtime.OpenAsync(attempt);
                    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, attempt);
                    var count = (await db.Database
                            .SqlQueryRaw<int>(
                                PruneRunsSql,
                                SqlParameters.Int("@size", RunBatch),
                                SqlParameters.Int("@marks", MarkBatch),
                                SqlParameters.Time("@cutoff", cutoff))
                            .ToListAsync(attempt))
                        .Single();
                    await transaction.CommitAsync(attempt);
                    return count;
                },
                ct);
            if (pruned < 0)
            {
                continue;
            }

            total += pruned;
            if (pruned < RunBatch)
            {
                return total;
            }
        }
    }

    /// <summary>The transaction waited too long for what another one holds, or was chosen as a deadlock victim.</summary>
    private static bool IsContention(Exception exception) =>
        exception is DreamEnqueueContentionException || SqlErrors.IsLockContention(exception);

    private static async Task<int> PurgeAsync(
        SqlStoreRuntime runtime, long workspaceId, long collectionId, long[] ids, DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockReachAsync(db, workspaceId, ids, [collectionId], withAncestors: false, ct);
        var due = await db.Database
            .SqlQueryRaw<long>(LockExpiredSql, IdsParameter(ids), SqlParameters.Time("@cutoff", cutoff), SqlParameters.Time("@now", now))
            .ToListAsync(ct);
        var revoked = await RevokeAsync(db, workspaceId, due, ct);
        var purged = (await db.Database
                .SqlQueryRaw<int>(DeleteExpiredSql, IdsParameter(due), SqlParameters.Time("@cutoff", cutoff), SqlParameters.Time("@now", now))
                .ToListAsync(ct))
            .Single();
        await db.Database.ExecuteSqlRawAsync(
            ForgetStaleCardsSql,
            [IdsParameter([.. revoked.Append(collectionId).Distinct()]), SqlParameters.Long("@workspace", workspaceId)],
            ct);
        await transaction.CommitAsync(ct);
        return purged;
    }

    /// <summary>
    /// Locks the collections reached from <paramref name="ids"/> and <paramref name="collectionIds"/>, then reads the reach again: a
    /// row committed in between may have extended it to a collection not locked.
    /// </summary>
    private static async Task LockReachAsync(
        NachosDbContext db,
        long workspaceId,
        IReadOnlyCollection<long> ids,
        IReadOnlyCollection<long> collectionIds,
        bool withAncestors,
        CancellationToken ct)
    {
        var locked = await ReachAsync(db, workspaceId, ids, collectionIds, withAncestors, ct);
        await SqlConclusionStore.LockSupportAsync(db, locked, ct);
        RequireLocked(await ReachAsync(db, workspaceId, ids, collectionIds, withAncestors, ct), locked);
    }

    /// <summary>
    /// <paramref name="collectionIds"/> and the collections of <paramref name="ids"/> and of what derives from them; with
    /// <paramref name="withAncestors"/>, of everything all these derive from too.
    /// </summary>
    private static async Task<HashSet<long>> ReachAsync(
        NachosDbContext db,
        long workspaceId,
        IReadOnlyCollection<long> ids,
        IReadOnlyCollection<long> collectionIds,
        bool withAncestors,
        CancellationToken ct)
    {
        var sql = withAncestors ? ReachWithAncestorsSql : ReachSql;
        return
        [
            .. collectionIds,
            .. await db.Database.SqlQueryRaw<long>(sql, IdsParameter(ids), SqlParameters.Long("@workspace", workspaceId)).ToListAsync(ct),
        ];
    }

    private static string Reach(bool withAncestors) => $"""
        {WalkState}
        DECLARE @reached {EmptyIds}
        INSERT @reached (Id, Round) SELECT Id, 0 FROM ({GivenIds}) AS s;
        {Derived}
        {(withAncestors ? "UPDATE @reached SET Round = 0;" + Environment.NewLine + Walk("@reached", from: "DerivedId", to: "SourceId") : string.Empty)}
        SELECT DISTINCT c.CollectionId AS [Value]
        FROM @reached AS r JOIN dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) ON c.Id = r.Id
        WHERE c.WorkspaceId = @workspace;
        """;

    private static void RequireLocked(HashSet<long> reached, HashSet<long> locked)
    {
        if (!reached.IsSubsetOf(locked))
        {
            throw new DreamEnqueueContentionException("Conclusions of another collection were linked while the support locks were taken.");
        }
    }

    private static async Task<IReadOnlyList<long>> TwinsAsync(
        NachosDbContext db, string sql, long workspaceId, IReadOnlyCollection<long> ids, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<long>(sql, IdsParameter(ids), SqlParameters.Long("@workspace", workspaceId)).ToListAsync(ct);

    /// <summary>
    /// Seeks each distinct text once per level by its hash, then confirms it ordinally as the dedupe of a dream commit does
    /// (<see cref="ContentHash"/>), so it reads no kept row with another text.
    /// </summary>
    private static string Twins(string locks) => $"""
        DECLARE @given TABLE (Id bigint PRIMARY KEY, CollectionId bigint NOT NULL, ContentHash binary(32) NOT NULL, INDEX IX_Given (CollectionId, ContentHash));
        INSERT @given (Id, CollectionId, ContentHash)
        SELECT c.Id, c.CollectionId, c.ContentHash
        FROM ({GivenIds}) AS k JOIN dbo.Conclusions AS c WITH ({locks}INDEX(PK_Conclusions), FORCESEEK) ON c.Id = k.Id
        WHERE c.WorkspaceId = @workspace;
        SELECT t.Id AS [Value]
        FROM (SELECT DISTINCT CollectionId, ContentHash FROM @given) AS k
        CROSS JOIN (VALUES (CAST(0 AS tinyint)), (CAST(1 AS tinyint)), (CAST(2 AS tinyint)), (CAST(3 AS tinyint))) AS l (Level)
        JOIN dbo.Conclusions AS t WITH (FORCESEEK (IX_Conclusions_Collection_Level_ContentHash (CollectionId, Level, ContentHash)))
          ON t.CollectionId = k.CollectionId AND t.Level = l.Level AND t.ContentHash = k.ContentHash
        WHERE t.RestorableUntil IS NOT NULL AND EXISTS (
            SELECT 1 FROM @given AS g JOIN dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) ON c.Id = g.Id
            WHERE g.CollectionId = t.CollectionId AND g.ContentHash = t.ContentHash
              AND c.Content = t.Content COLLATE Latin1_General_100_BIN2_UTF8);
        """;

    /// <summary>
    /// Adds to <paramref name="set"/>, whose first rows are round 0, every id reached over the source links from
    /// <paramref name="from"/> to <paramref name="to"/>, one round per step; a row seen is not visited again, so a cycle ends.
    /// </summary>
    private static string Walk(string set, string from, string to, string within = "") => $"""
        SELECT @round = 0, @added = 1;
        WHILE @added > 0
        BEGIN
            SET @round += 1;
            INSERT {set} (Id, Round)
            SELECT DISTINCT cs.{to}, @round
            FROM {set} AS r JOIN dbo.ConclusionSources AS cs WITH (FORCESEEK) ON cs.{from} = r.Id
            WHERE r.Round = @round - 1 AND NOT EXISTS (SELECT 1 FROM {set} AS k WHERE k.Id = cs.{to}) {within};
            SET @added = @@ROWCOUNT;
        END;
        """;

    /// <summary>Raises the context's command timeout to <see cref="LongStatementSeconds"/>, unless it is longer or unlimited (0).</summary>
    private static void AllowLongStatements(NachosDbContext db)
    {
        var configured = db.Database.GetCommandTimeout() ?? ((SqlConnection)db.Database.GetDbConnection()).CommandTimeout;
        if (configured is > 0 and < LongStatementSeconds)
        {
            db.Database.SetCommandTimeout(LongStatementSeconds);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The conclusions of collection {CollectionId} whose keeping has ended were not purged: another transaction holds a lock they need. The next purge tries them again.")]
    private static partial void LogPurgePostponed(ILogger logger, long collectionId, Exception exception);

    private static SqlParameter IdsParameter(IReadOnlyCollection<long> ids) =>
        SqlParameters.LongText("@ids", JsonSerializer.Serialize(ids.Order()));

    /// <summary>What one purge batch of a session may remove, and the twins whose window ends with it.</summary>
    internal sealed record SessionBatch(SqlParameter Chosen, IReadOnlyList<long> TwinIds);

    private sealed record ConclusionKey(long Id, long CollectionId);

    private sealed record ExpiredRow(long Id, long WorkspaceId, long CollectionId);
}
