using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.SqlServer.Entities;
using Nachos.DataLayer.SqlServer.Filtering;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>
/// <para>
/// <b>Reads</b> see live rows only (<c>DeletedAt IS NULL</c>); vector reads also need <c>EmbeddingState = 1</c> (synced).
/// Vector search is exact: <c>VECTOR_DISTANCE('cosine', …)</c> over the rows the other conditions leave, nearest first,
/// ties oldest first. <c>SourceIds</c> are the public ids of the workspace's conclusions named by <c>ConclusionSources</c>;
/// an id whose conclusion has been purged (the column has no FK by design) is left out.
/// </para>
/// <para>
/// <b>Writes</b> validate caller input (vectors, JSON) before the first round trip and run in one transaction, so an
/// exception leaves nothing behind. Every write of <c>Content</c> also writes <see cref="ContentHash"/>.
/// </para>
/// </remarks>
internal sealed class SqlConclusionStore(SqlStoreRuntime runtime) : IConclusionStore
{
    /// <summary>Rows one purge transaction deletes: below SQL Server's lock escalation threshold (about 5000 locks).</summary>
    internal const int PurgeBatch = 4000;

    private const string SelectColumns = """
        SELECT c.Id, c.PublicId, o.Name AS ObserverName, d.Name AS ObservedName, s.Name AS SessionName, c.Level, c.Content,
               c.TimesDerived, c.InternalMetadata, c.CreatedAt,
        """;

    private const string FromConclusions = """
         AS Distance
        FROM dbo.Conclusions AS c
        JOIN dbo.Collections AS k ON k.Id = c.CollectionId
        JOIN dbo.Peers AS o ON o.Id = k.ObserverPeerId
        JOIN dbo.Peers AS d ON d.Id = k.ObservedPeerId
        LEFT JOIN dbo.Sessions AS s ON s.Id = c.SessionId
        """;

    /// <summary>The rows of <see cref="ConclusionRow"/>, without a distance; alias <c>c</c> is the conclusion.</summary>
    private const string SelectRows = SelectColumns + " CAST(NULL AS float)" + FromConclusions;

    /// <summary>
    /// The rows with their distance to <c>@vector</c>. It is computed once, by <c>CROSS APPLY v</c>, so it can be filtered
    /// and ordered on; a row without an embedding has a NULL distance, which no bound admits.
    /// </summary>
    private const string SelectMatches = SelectColumns + " v.Distance" + FromConclusions
        + " CROSS APPLY (SELECT VECTOR_DISTANCE('cosine', c.Embedding, @vector) AS Distance) AS v";

    public async Task<CollectionRecord?> GetCollectionAsync(
        string workspaceName, string observerName, string observedName, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var row = (await db.Database
                .SqlQueryRaw<CollectionRow>(
                    """
                    SELECT k.NewExplicitCount, k.LastActivityAt, k.LastDreamAt, k.CreatedAt
                    FROM dbo.Collections AS k
                    JOIN dbo.Peers AS o ON o.Id = k.ObserverPeerId
                    JOIN dbo.Peers AS d ON d.Id = k.ObservedPeerId
                    WHERE k.WorkspaceId = @workspace
                      AND o.Name = @observer AND DATALENGTH(o.Name) = DATALENGTH(@observer)
                      AND d.Name = @observed AND DATALENGTH(d.Name) = DATALENGTH(@observed)
                    """,
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Text("@observer", observerName),
                    SqlParameters.Text("@observed", observedName))
                .ToListAsync(ct))
            .SingleOrDefault();
        return row is null
            ? null
            : new CollectionRecord(workspaceName, observerName, observedName, row.NewExplicitCount, row.LastActivityAt, row.LastDreamAt, row.CreatedAt);
    }

    public async Task<ConclusionRecord?> FindExactAsync(
        string workspaceName,
        string observerName,
        string observedName,
        ConclusionLevel level,
        string content,
        string? restrictToSession,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(content);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        if (await FindScopeAsync(db, workspaceId, observerName, observedName, restrictToSession, ct) is not { } scope)
        {
            return null;
        }

        // Seeks the (CollectionId, Level, ContentHash) index, then confirms the content ordinally.
        var rows = await db.Database
            .SqlQueryRaw<ConclusionRow>(
                string.Concat(
                    "SELECT TOP (1) * FROM (",
                    SelectRows,
                    """
                     WHERE c.CollectionId = @collection AND c.Level = @level AND c.ContentHash = @hash
                       AND c.Content = @content COLLATE Latin1_General_100_BIN2_UTF8 AND c.DeletedAt IS NULL
                       AND (@session IS NULL OR c.SessionId = @session)) AS r
                    ORDER BY r.Id
                    """),
                SqlParameters.Long("@collection", scope.CollectionId),
                SqlParameters.Byte("@level", (byte)level),
                SqlParameters.Binary("@hash", ContentHash.Of(content)),
                SqlParameters.LongText("@content", content),
                SqlParameters.OptionalLong("@session", scope.SessionId))
            .ToListAsync(ct);
        return (await ToRecordsAsync(db, workspaceId, workspaceName, rows, ct)).SingleOrDefault();
    }

    public async Task<ConclusionMatch?> FindNearestAsync(
        string workspaceName,
        string observerName,
        string observedName,
        ConclusionLevel level,
        ReadOnlyMemory<float> vector,
        double maxDistance,
        string? restrictToSession,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        Vectors.Require(vector, nameof(vector));
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        if (await FindScopeAsync(db, workspaceId, observerName, observedName, restrictToSession, ct) is not { } scope)
        {
            return null;
        }

        var rows = await db.Database
            .SqlQueryRaw<ConclusionRow>(
                string.Concat(
                    "SELECT TOP (1) * FROM (",
                    SelectMatches,
                    """
                     WHERE c.CollectionId = @collection AND c.Level = @level AND c.EmbeddingState = 1 AND c.DeletedAt IS NULL
                       AND (@session IS NULL OR c.SessionId = @session) AND v.Distance <= @maxDistance) AS r
                    ORDER BY r.Distance, r.CreatedAt, r.Id
                    """),
                SqlParameters.Vector("@vector", vector),
                SqlParameters.Long("@collection", scope.CollectionId),
                SqlParameters.Byte("@level", (byte)level),
                SqlParameters.OptionalLong("@session", scope.SessionId),
                Distance("@maxDistance", maxDistance))
            .ToListAsync(ct);
        return (await ToMatchesAsync(db, workspaceId, workspaceName, rows, ct)).SingleOrDefault();
    }

    public async Task<Page<ConclusionRecord>> ListAsync(
        string workspaceName, FilterNode? filter, ConclusionOrder order, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(page);
        if (!Enum.IsDefined(order))
        {
            throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown conclusion order.");
        }

        var (where, parameters) = SqlFilterCompiler.Compile(filter, ResourceKind.Conclusion, "c");
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var rows = db.Database.SqlQueryRaw<ConclusionRow>(
            string.Concat(SelectRows, " WHERE c.WorkspaceId = @workspace AND c.DeletedAt IS NULL AND ", where),
            [SqlParameters.Long("@workspace", workspaceId), .. parameters]);
        return await Paging.ToFilteredPageAsync<ConclusionRow, ConclusionRecord>(
            rows,
            page,
            (query, reverse) => (order, reverse) switch
            {
                (ConclusionOrder.CreatedAt, false) => query.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id),
                (ConclusionOrder.CreatedAt, true) => query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id),
                (_, false) => query.OrderBy(r => r.TimesDerived).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id),
                (_, true) => query.OrderByDescending(r => r.TimesDerived).ThenByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id),
            },
            entities => ToRecordsAsync(db, workspaceId, workspaceName, entities, ct),
            ct);
    }

    public async Task<IReadOnlyList<ConclusionMatch>> QueryAsync(
        string workspaceName,
        ReadOnlyMemory<float> vector,
        int topK,
        double? maxDistance,
        FilterNode? filter,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentOutOfRangeException.ThrowIfLessThan(topK, 1);
        Vectors.Require(vector, nameof(vector));
        var (where, parameters) = SqlFilterCompiler.Compile(filter, ResourceKind.Conclusion, "c");
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);

        List<ConclusionRow> rows;
        try
        {
            rows = await db.Database
                .SqlQueryRaw<ConclusionRow>(
                    string.Concat(
                        "SELECT TOP (@topK) * FROM (",
                        SelectMatches,
                        " WHERE c.WorkspaceId = @workspace AND c.EmbeddingState = 1 AND c.DeletedAt IS NULL",
                        maxDistance is null ? string.Empty : " AND v.Distance <= @maxDistance",
                        " AND ",
                        where,
                        ") AS r ORDER BY r.Distance, r.CreatedAt, r.Id"),
                    [
                        SqlParameters.Int("@topK", topK),
                        SqlParameters.Vector("@vector", vector),
                        SqlParameters.Long("@workspace", workspaceId),
                        Distance("@maxDistance", maxDistance ?? 0),
                        .. parameters,
                    ])
                .ToListAsync(ct);
        }
        catch (Exception ex) when (SqlErrors.IsTooComplex(ex))
        {
            throw new NachosValidationException(SqlFilterCompiler.TooComplex, ex);
        }

        return await ToMatchesAsync(db, workspaceId, workspaceName, rows, ct);
    }

    public async Task<ConclusionRecord?> GetAsync(string workspaceName, string publicId, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(publicId);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var rows = await db.Database
            .SqlQueryRaw<ConclusionRow>(
                string.Concat(
                    SelectRows,
                    " WHERE c.WorkspaceId = @workspace AND c.PublicId = @publicId AND DATALENGTH(c.PublicId) = DATALENGTH(@publicId) AND c.DeletedAt IS NULL"),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@publicId", publicId))
            .ToListAsync(ct);
        return (await ToRecordsAsync(db, workspaceId, workspaceName, rows, ct)).SingleOrDefault();
    }

    /// <remarks>
    /// One transaction in the lock order of <see cref="SqlWorkQueue"/>: the fence (the lease row, update-locked to commit),
    /// the deletion barrier's S locks (<see cref="WriteAdmission.AdmitWorkerAsync"/>: under a workspace or session being
    /// deleted, or a lease session that is gone, the result is discarded and the items complete as
    /// <see cref="SqlWorkQueue.ResourceDeleted"/>), the update locks of the scope rows the inserts write for, the lease's work items (succeeded), the collections (created for
    /// inserts; then the dream counters, in <c>Id</c> order), the conclusions (inserts; then one update per corroborated or replaced row, in <c>Id</c> order), and last the
    /// lease release. Corroboration and replacement targets are read first, from the snapshot: a corroboration target
    /// tombstoned after that read still has its collection's <c>LastActivityAt</c> bumped, but its row is not changed, and a
    /// replacement target gone by its update fails the whole commit (<see cref="RequireReplaced"/>).
    /// </remarks>
    public async Task CommitDerivationAsync(WorkLease lease, DerivationChanges changes, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(changes);
        if (lease.Items.Any(item => !string.Equals(item.WorkspaceName, changes.WorkspaceName, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"The changes are for workspace '{changes.WorkspaceName}', but the lease on '{lease.WorkUnitKey}' holds work of another workspace.",
                nameof(changes));
        }

        var inserts = Own(changes.Inserts, nameof(changes));
        var replacements = changes.Replacements
            .Select(r => new OwnedReplacement(r.ConclusionId, r.Content, Vectors.RequireOptional(r.Embedding, nameof(changes))))
            .ToList();

        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, changes.WorkspaceName, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        if (!await WriteAdmission.AdmitWorkerAsync(
                db,
                changes.WorkspaceName,
                [.. lease.Items.Select(item => item.SessionName).OfType<string>()],
                inserts.Select(c => c.Source.SessionName).OfType<string>(),
                ct))
        {
            await SqlWorkQueue.DiscardAsResourceDeletedAsync(db, transaction, lease, now, ct);
            return;
        }

        await LockScopesAsync(db, workspaceId, inserts, ct);
        var targets = await ResolveTargetsAsync(db, workspaceId, changes.Corroborations, changes.CorroborationSources, replacements, ct);

        // A scope that no longer holds the session takes nothing from a derivation of it.
        if (lease.Items is [{ TaskType: WorkTaskType.Representation, SessionName: { } derived }, ..]
            && (inserts.Any(c => ScopeRecord.IsObserverName(c.Source.ObserverName))
                || targets.Any(t => ScopeRecord.IsObserverName(t.ObserverName))))
        {
            var session = await Lookups.RequireSessionAsync(db, changes.WorkspaceName, derived, ct);
            var held = await ScopeObservers.OfSessionAsync(db, session.WorkspaceId, session.SessionId, ct);
            bool Lapsed(string observer) => ScopeRecord.IsObserverName(observer) && !held.Contains(observer);

            var dropped = targets.Where(t => Lapsed(t.ObserverName) && t.Replacement is not null)
                .Select(t => t.Replacement!.ConclusionId)
                .ToHashSet(StringComparer.Ordinal);
            inserts.RemoveAll(c => Lapsed(c.Source.ObserverName));
            targets.RemoveAll(t => Lapsed(t.ObserverName));
            replacements.RemoveAll(r => dropped.Contains(r.ConclusionId));
        }

        // A tombstone is never undone, so a target already gone here stays gone; one that goes later is caught by its update.
        var found = targets.Where(t => t.Replacement is not null).Select(t => t.Replacement!.ConclusionId).ToHashSet(StringComparer.Ordinal);
        RequireReplaced([.. replacements.Select(r => r.ConclusionId).Where(id => !found.Contains(id))]);

        await SqlWorkQueue.CompleteResultItemsAsync(db, lease, now, ct);

        var resolved = await ResolveReferencesAsync(db, workspaceId, changes.WorkspaceName, inserts, now, ct);
        await CorroborateHeldScopeFactsAsync(db, workspaceId, inserts, resolved, targets, ct);
        var counters = new SortedDictionary<long, int>();
        foreach (var (conclusion, reference) in inserts.Zip(resolved))
        {
            counters[reference.CollectionId] = counters.GetValueOrDefault(reference.CollectionId)
                + (conclusion.Source.Level == ConclusionLevel.Explicit ? 1 : 0);
        }

        foreach (var target in targets)
        {
            counters.TryAdd(target.CollectionId, 0);
        }

        await UpdateCountersAsync(db, counters, now, ct);
        await InsertRowsAsync(db, workspaceId, inserts, resolved, now, ct);
        await RederiveAsync(db, targets, ct);
        await SqlWorkQueue.FreeLeaseAsync(db, lease, ct);
        await transaction.CommitAsync(ct);
    }

    // The update lock of each scope the inserts write for, which a backfill step of that scope holds while it copies:
    // taken at the scope's place in the lock order.
    private static Task LockScopesAsync(
        NachosDbContext db, long workspaceId, List<OwnedConclusion> inserts, CancellationToken ct)
    {
        var names = inserts.Where(c => ScopeRecord.IsObserverName(c.Source.ObserverName))
            .Select(c => c.Source.ObserverName[ScopeRecord.ObserverPrefix.Length..])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return names.Count == 0 ? Task.CompletedTask : SqlScopeStore.LockInIdOrderAsync(db, workspaceId, names, ct);
    }

    // A scope holds a fact once: a backfill may have copied one that this derivation planned to insert, so such an insert
    // corroborates the copy instead. The scopes are locked, so the copy is either seen here or sees this insert.
    private static async Task CorroborateHeldScopeFactsAsync(
        NachosDbContext db,
        long workspaceId,
        List<OwnedConclusion> inserts,
        List<References> resolved,
        List<Target> targets,
        CancellationToken ct)
    {
        var planned = Enumerable.Range(0, inserts.Count)
            .Where(i => ScopeRecord.IsObserverName(inserts[i].Source.ObserverName))
            .Select(i => new
            {
                i,
                c = resolved[i].CollectionId,
                s = resolved[i].SessionId,
                l = (byte)inserts[i].Source.Level,
                h = Convert.ToHexString(ContentHash.Of(inserts[i].Source.Content)),
            })
            .ToList();
        if (planned.Count == 0)
        {
            return;
        }

        // Seeks (CollectionId, Level, ContentHash); the content is then compared ordinally here.
        var rows = await db.Database
            .SqlQueryRaw<HeldRow>(
                """
                SELECT p.i AS Ordinal, c.PublicId, c.Content
                FROM OPENJSON(@planned) WITH (i int, c bigint, s bigint, l tinyint, h char(64)) AS p
                INNER LOOP JOIN dbo.Conclusions AS c ON c.CollectionId = p.c AND c.Level = p.l AND c.ContentHash = CONVERT(binary(32), p.h, 2)
                    AND c.DeletedAt IS NULL AND (p.s IS NULL OR c.SessionId = p.s)
                """,
                SqlParameters.LongText("@planned", JsonSerializer.Serialize(planned)))
            .ToListAsync(ct);
        var held = rows
            .Where(row => string.Equals(row.Content, inserts[row.Ordinal].Source.Content, StringComparison.Ordinal))
            .DistinctBy(row => row.Ordinal)
            .OrderByDescending(row => row.Ordinal)
            .ToList();
        if (held.Count == 0)
        {
            return;
        }

        var sources = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var row in held)
        {
            if (inserts[row.Ordinal].Source.InternalMetadata?["source_message_ids"] is JsonArray ids)
            {
                sources[row.PublicId] =
                    [.. ids.Select(id => id!.GetValue<string>()).Union(sources.GetValueOrDefault(row.PublicId, []), StringComparer.Ordinal)];
            }

            inserts.RemoveAt(row.Ordinal);
            resolved.RemoveAt(row.Ordinal);
        }

        targets.AddRange(await ResolveTargetsAsync(db, workspaceId, [.. held.Select(row => row.PublicId)], sources, [], ct));
        targets.Sort((left, right) => left.Id.CompareTo(right.Id));
    }

    public async Task<IReadOnlyList<ConclusionRecord>> InsertAsync(
        string workspaceName, IReadOnlyList<NewConclusion> conclusions, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        var owned = Own(conclusions, nameof(conclusions));
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);
        await WriteAdmission.AdmitSessionsAsync(
            db, workspaceName, workspaceId, owned.Select(c => c.Source.SessionName).OfType<string>(), ct);
        var resolved = await ResolveReferencesAsync(db, workspaceId, workspaceName, owned, now, ct);
        var inserted = await InsertRowsAsync(db, workspaceId, owned, resolved, now, ct);
        await transaction.CommitAsync(ct);

        return
        [
            .. owned.Zip(inserted).Select(pair => new ConclusionRecord(
                pair.Second.PublicId,
                workspaceName,
                pair.First.Source.ObserverName,
                pair.First.Source.ObservedName,
                pair.First.Source.SessionName,
                pair.First.Source.Level,
                pair.First.Source.Content,
                TimesDerived: 1,
                pair.Second.SourceIds,
                SqlJson.FromStorage(pair.First.InternalMetadata),
                now)),
        ];
    }

    /// <remarks>
    /// One transaction (D37): the workspace's S admission (<see cref="WriteAdmission.AdmitWorkspaceAsync"/>), the support
    /// locks of the row's collection and of those with a row derived from it or from a restorable one with its text (<see cref="SqlDreamHistory.LockDeletionAsync"/>),
    /// the row's tombstone, then <see cref="CascadeAndRefreshAsync"/> from it. Nothing is enqueued when the row is missing, or
    /// is a tombstone that is not restorable, whose text no restorable conclusion of the pair has, and that neither the pair's
    /// card nor a run's copy of it cites (<see cref="SqlDreamHistory.CardsCiteAsync"/>).
    /// <para>
    /// Retried as a dream producer is (<see cref="DeadlockRetry"/>): each attempt is its own transaction, and a tombstone
    /// that the paragraph above calls a no-op writes nothing.
    /// </para>
    /// </remarks>
    public async Task TombstoneAsync(string workspaceName, string publicId, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(publicId);
        await DeadlockRetry.RunAsync(
            async attempt =>
            {
                await TombstoneOnceAsync(workspaceName, publicId, attempt);
                return true;
            },
            ct);
    }

    private async Task TombstoneOnceAsync(string workspaceName, string publicId, CancellationToken ct)
    {
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);
        var found = await db.Database
            .SqlQueryRaw<TombstonedRow>(
                """
                SELECT Id, CollectionId FROM dbo.Conclusions
                WHERE WorkspaceId = @workspace AND PublicId = @publicId AND DATALENGTH(PublicId) = DATALENGTH(@publicId)
                """,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@publicId", publicId))
            .ToListAsync(ct);
        var twins = await SqlDreamHistory.LockDeletionAsync(
            db, workspaceId, [.. found.Select(row => row.Id)], [.. found.Select(row => row.CollectionId)], ct);

        // A row a dream already deleted keeps its deletion time: only its restore window ends.
        var tombstoned = await db.Database
            .SqlQueryRaw<TombstonedRow>(
                """
                UPDATE dbo.Conclusions SET DeletedAt = COALESCE(DeletedAt, @now), RestorableUntil = NULL
                OUTPUT inserted.Id, inserted.CollectionId
                WHERE WorkspaceId = @workspace AND PublicId = @publicId AND DATALENGTH(PublicId) = DATALENGTH(@publicId)
                  AND (DeletedAt IS NULL OR RestorableUntil IS NOT NULL)
                """,
                SqlParameters.Time("@now", now),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@publicId", publicId))
            .ToListAsync(ct);
        if (tombstoned.Count == 0 && found is [var dead]
            && (twins.Count > 0 || await SqlDreamHistory.CardsCiteAsync(db, workspaceId, dead.CollectionId, publicId, ct)))
        {
            tombstoned = found;
        }

        if (tombstoned is [var row])
        {
            await CascadeAndRefreshAsync(db, workspaceId, workspaceName, [row.Id], twins, [row.CollectionId], now, ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>The live conclusions of the collection that have a source among the given public ids.</summary>
    internal const string DerivedFromSql = "SELECT TOP (@limit) * FROM (" + SelectRows + """
         WHERE c.CollectionId = @collection AND c.DeletedAt IS NULL AND EXISTS (
            SELECT 1 FROM dbo.ConclusionSources AS cs
            JOIN dbo.Conclusions AS src ON src.Id = cs.SourceId AND src.WorkspaceId = @workspace
            JOIN OPENJSON(@ids) AS j
              ON src.PublicId = j.[value] COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(src.PublicId) = DATALENGTH(j.[value])
            WHERE cs.DerivedId = c.Id)) AS r
        ORDER BY r.Id
        """;

    /// <remarks>
    /// One snapshot statement over the collection's live rows, seeking each row's source links; a source matches by exact
    /// public id (<c>BIN2</c> and length, as <see cref="ResolveSourcesAsync"/>), tombstoned or not.
    /// </remarks>
    public async Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
        string workspaceName,
        string observerName,
        string observedName,
        IReadOnlyList<string> sourcePublicIds,
        int limit,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(sourcePublicIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        if (sourcePublicIds.Count == 0)
        {
            return [];
        }

        if (await FindScopeAsync(db, workspaceId, observerName, observedName, sessionName: null, ct) is not { } scope)
        {
            return [];
        }

        var rows = await db.Database
            .SqlQueryRaw<ConclusionRow>(
                DerivedFromSql,
                SqlParameters.Int("@limit", limit),
                SqlParameters.Long("@collection", scope.CollectionId),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(sourcePublicIds.Distinct(StringComparer.Ordinal))))
            .ToListAsync(ct);
        return await ToRecordsAsync(db, workspaceId, workspaceName, rows, ct);
    }

    /// <summary>
    /// The aftermath of tombstoning or removing conclusions inside the caller's transaction, which holds the workspace's S
    /// admission and the support locks of a deletion (<see cref="SqlDreamHistory.LockDeletionAsync"/>; D11, D28, D37): runs the
    /// support cascade (<see cref="ConclusionSupportCascade"/>) from <paramref name="goneIds"/>, ends the restore window of
    /// everything derived from them, of <paramref name="twinIds"/> and of everything derived from these, and removes the card copies of the touched collections' runs, then enqueues one unscoped deletion <see cref="DreamType.CardRefresh"/>, available
    /// <see cref="DreamDefaults.DeletionRefreshDelay"/> after <paramref name="now"/>, for each collection of
    /// <paramref name="collectionIds"/> and each collection the cascade or the revocation reached, through the already-admitted
    /// <see cref="DreamEnqueue.EnqueueAdmittedAsync"/> (nothing under a workspace being deleted).
    /// </summary>
    /// <remarks>
    /// The cascade reports only how many rows fell, so the fallen rows are found again by walking the source links from
    /// <paramref name="goneIds"/> to rows tombstoned at exactly <paramref name="now"/>, with a seen set (links may form
    /// cycles). A row another writer tombstoned at the same instant on that path is counted too: one spare refresh.
    /// </remarks>
    /// <exception cref="DreamEnqueueContentionException">A unit's application lock timed out or was a deadlock victim.</exception>
    internal static async Task CascadeAndRefreshAsync(
        NachosDbContext db,
        long workspaceId,
        string workspaceName,
        IReadOnlyCollection<long> goneIds,
        IReadOnlyCollection<long> twinIds,
        IEnumerable<long> collectionIds,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var collections = new SortedSet<long>(collectionIds);
        if ((await ConclusionSupportCascade.RunAsync(db, workspaceId, goneIds, now, ct)).Count > 0)
        {
            collections.UnionWith(await FallenCollectionsAsync(db, workspaceId, goneIds, now, ct));
        }

        collections.UnionWith(await SqlDreamHistory.RevokeAsync(db, workspaceId, [.. goneIds, .. twinIds], ct));
        if (collections.Count == 0)
        {
            return;
        }

        await SqlDreamHistory.ForgetCardsAsync(db, workspaceId, collections, ct);

        var pairs = await db.Database
            .SqlQueryRaw<PairRow>(
                """
                SELECT o.Name AS ObserverName, d.Name AS ObservedName
                FROM dbo.Collections AS k
                JOIN dbo.Peers AS o ON o.Id = k.ObserverPeerId
                JOIN dbo.Peers AS d ON d.Id = k.ObservedPeerId
                WHERE k.WorkspaceId = @workspace AND k.Id IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@ids))
                """,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(collections)))
            .ToListAsync(ct);
        await DreamEnqueue.EnqueueAdmittedAsync(
            db,
            workspaceId,
            [
                .. pairs.Select(pair => new DreamRequest(
                    workspaceName, DreamType.CardRefresh, pair.ObserverName, pair.ObservedName, Rebuild: false, SessionName: null, DreamTrigger.Deletion)),
            ],
            now + DreamDefaults.DeletionRefreshDelay,
            now,
            ct);
    }

    /// <summary>
    /// Takes the support lock of each of <paramref name="collectionIds"/>, in ascending id: an exclusive application lock
    /// (<c>nachos:support:</c> and the id) owned by the caller's transaction. Every writer that tombstones or removes
    /// conclusions and runs the support cascade takes it before its first conclusion lock: a session's purge, its
    /// removal from a scope, a direct tombstone, and a dream's begin, commit and cancellation (<see cref="SqlDreamStore"/>). The purge of ended restore windows,
    /// the settling of a dead-lettered refresh and an API card write take it too. Two such writers on one collection run one
    /// after the other, so neither can hold its own source's delete while its cascade waits for a dependent the other has
    /// locked and the other reads that source.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An application lock rather than the collection row (which a dream commit update-locks, D27): a purge or a direct
    /// tombstone holds it while it update-locks the card refresh items it enqueues onto, after the cascade. Every holder
    /// takes it after its workspace and session admission and before any conclusion, collection row, refresh application
    /// lock or work item; a dream worker takes it before its own item (D-21), so it never holds an item a refresh enqueue
    /// waits on while it waits here.
    /// </para>
    /// <para>
    /// The lock serializes writers per collection. Every production path keeps a row's sources and dependents in its
    /// collection (D27: a derivation or a dream cites only its own pair's rows), but a direct insert can seed a link across
    /// collections. A deletion and a dream commit therefore take the locks of every collection they can reach
    /// (<see cref="SqlDreamHistory"/>, which also says why the order cannot deadlock).
    /// </para>
    /// </remarks>
    /// <exception cref="DreamEnqueueContentionException">A lock timed out or was a deadlock victim (transient).</exception>
    internal static async Task LockSupportAsync(NachosDbContext db, IEnumerable<long> collectionIds, CancellationToken ct)
    {
        foreach (var collectionId in collectionIds.Distinct().Order())
        {
            var resource = string.Create(CultureInfo.InvariantCulture, $"nachos:support:{collectionId}");
            var result = await db.Database
                .SqlQueryRaw<int>(
                    """
                    DECLARE @result int;
                    EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @timeout;
                    SELECT @result AS [Value];
                    """,
                    SqlParameters.Text("@resource", resource),
                    SqlParameters.Int("@timeout", DreamEnqueue.LockTimeoutMilliseconds))
                .ToListAsync(ct);
            DreamEnqueue.ThrowIfLockFailed(result.Single(), resource, ct);
        }
    }

    /// <summary>What derives from <c>@frontier</c> and was tombstoned at <c>@now</c>.</summary>
    internal const string FallenSql = """
        SELECT DISTINCT d.Id, d.CollectionId
        FROM OPENJSON(@frontier) WITH (Id bigint '$') AS f
        JOIN dbo.ConclusionSources AS cs WITH (FORCESEEK) ON cs.SourceId = f.Id
        JOIN dbo.Conclusions AS d WITH (FORCESEEK) ON d.Id = cs.DerivedId
        WHERE d.WorkspaceId = @workspace AND d.DeletedAt = @now
        OPTION (FORCE ORDER, LOOP JOIN)
        """;

    /// <summary>The collections of the rows the cascade from <paramref name="goneIds"/> tombstoned at <paramref name="now"/>.</summary>
    private static async Task<HashSet<long>> FallenCollectionsAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<long> goneIds, DateTimeOffset now, CancellationToken ct)
    {
        var seen = new HashSet<long>(goneIds);
        var collections = new HashSet<long>();
        IReadOnlyCollection<long> frontier = goneIds;
        while (frontier.Count > 0)
        {
            var fallen = await db.Database
                .SqlQueryRaw<TombstonedRow>(
                    FallenSql,
                    SqlParameters.LongText("@frontier", JsonSerializer.Serialize(frontier)),
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Time("@now", now))
                .ToListAsync(ct);
            frontier = [.. fallen.Where(row => seen.Add(row.Id)).Select(row => row.Id)];
            collections.UnionWith(fallen.Select(row => row.CollectionId));
        }

        return collections;
    }

    /// <summary>
    /// One batch of the purge by age: the tombstones no dream left restorable. The indexes are named (see
    /// <see cref="SqlDreamHistory"/>): by <c>DeletedAt</c> alone either statement would read every row still restorable.
    /// </summary>
    internal const string PurgeSql = """
        DECLARE @batch TABLE (Id bigint PRIMARY KEY);
        INSERT @batch (Id)
        SELECT TOP (@size) Id FROM dbo.Conclusions WITH (INDEX(IX_Conclusions_RestorableUntil_DeletedAt), FORCESEEK)
        WHERE RestorableUntil IS NULL AND DeletedAt <= @cutoff ORDER BY DeletedAt, Id;
        DELETE cs FROM dbo.ConclusionSources AS cs WITH (FORCESEEK) JOIN @batch AS b ON b.Id = cs.DerivedId;
        DELETE c FROM dbo.Conclusions AS c WITH (INDEX(PK_Conclusions), FORCESEEK) JOIN @batch AS b ON b.Id = c.Id WHERE c.DeletedAt <= @cutoff;
        SELECT @@ROWCOUNT AS [Value];
        """;

    /// <remarks>
    /// In batches of <see cref="PurgeBatch"/>, each its own short transaction: the batch's ids come from a snapshot read
    /// (no locks on live rows), then its source rows and the conclusions are deleted by key. A batch stays below lock
    /// escalation, so appends, claims and derivations are never blocked by a table lock. Rows naming a purged conclusion as
    /// their source stay (no FK); reads leave the purged id out. Conclusions a dream left restorable are purged apart, once
    /// their window has ended (<see cref="SqlDreamHistory.PurgeExpiredAsync"/>); until then neither statement reads them.
    /// Nothing derived from a row without a window is restorable, so this part revokes nothing and needs no support lock.
    /// </remarks>
    public async Task<int> PurgeTombstonesAsync(TimeSpan retention, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        var now = runtime.Clock.GetUtcNow();
        var cutoff = Clamp.Subtract(now, retention);
        await using var db = await runtime.OpenAsync(ct);
        var total = 0;
        while (true)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var purged = (await db.Database
                    .SqlQueryRaw<int>(
                        PurgeSql,
                        SqlParameters.Int("@size", PurgeBatch),
                        SqlParameters.Time("@cutoff", cutoff))
                    .ToListAsync(ct))
                .Single();
            await transaction.CommitAsync(ct);
            total += purged;
            if (purged < PurgeBatch)
            {
                break;
            }
        }

        return total + await SqlDreamHistory.PurgeExpiredAsync(runtime, cutoff, now, ct);
    }

    /// <summary>A distance bound; the cosine distance is a <c>float</c>.</summary>
    private static SqlParameter Distance(string name, double value) => new(name, SqlDbType.Float) { Value = value };

    /// <summary>Validated, storable copies of the caller's conclusions; no round trip.</summary>
    private static List<OwnedConclusion> Own(IReadOnlyList<NewConclusion> conclusions, string paramName)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        return
        [
            .. conclusions.Select(c => new OwnedConclusion(
                c,
                SqlJson.ToStorage(c.InternalMetadata, JsonField.InternalMetadata),
                Vectors.RequireOptional(c.Embedding, paramName))),
        ];
    }

    /// <summary>
    /// The collection and the session a dedup lookup is scoped to; null when the collection was never written or the
    /// session does not exist, so nothing can match.
    /// </summary>
    private static async Task<(long CollectionId, long? SessionId)?> FindScopeAsync(
        NachosDbContext db, long workspaceId, string observerName, string observedName, string? sessionName, CancellationToken ct)
    {
        var observer = await FindPeerIdAsync(db, workspaceId, observerName, ct);
        var observed = await FindPeerIdAsync(db, workspaceId, observedName, ct);
        if (observer is null || observed is null)
        {
            return null;
        }

        var collection = await FindCollectionIdAsync(db, workspaceId, observer.Value, observed.Value, ct);
        if (collection is null)
        {
            return null;
        }

        if (sessionName is null)
        {
            return (collection.Value, null);
        }

        var session = await db.Sessions.Named(workspaceId, sessionName).Select(s => (long?)s.Id).FirstOrDefaultAsync(ct);
        return session is null ? null : (collection.Value, session);
    }

    private static Task<long?> FindPeerIdAsync(NachosDbContext db, long workspaceId, string name, CancellationToken ct) =>
        db.Peers.Named(workspaceId, name).Select(p => (long?)p.Id).FirstOrDefaultAsync(ct);

    private static async Task<long?> FindCollectionIdAsync(NachosDbContext db, long workspaceId, long observer, long observed, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<long>(
                "SELECT Id AS [Value] FROM dbo.Collections WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed",
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@observer", observer),
                SqlParameters.Long("@observed", observed))
            .ToListAsync(ct))
        .Cast<long?>()
        .SingleOrDefault();

    /// <summary>
    /// The collection and session of each conclusion to insert, creating missing collections (get-or-create: a unique
    /// violation means a concurrent writer created it, which is then read) in key order.
    /// </summary>
    /// <exception cref="NotFoundException">A conclusion names a peer or session that does not exist.</exception>
    private static async Task<List<References>> ResolveReferencesAsync(
        NachosDbContext db, long workspaceId, string workspaceName, List<OwnedConclusion> conclusions, DateTimeOffset now, CancellationToken ct)
    {
        var peers = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var name in conclusions
                     .SelectMany(c => new[] { c.Source.ObserverName, c.Source.ObservedName })
                     .Distinct(StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            peers[name] = await FindPeerIdAsync(db, workspaceId, name, ct) ?? throw Lookups.PeerNotFound(workspaceName, name);
        }

        var sessions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var name in conclusions.Select(c => c.Source.SessionName).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            sessions[name] = await db.Sessions.Named(workspaceId, name).Select(s => (long?)s.Id).FirstOrDefaultAsync(ct)
                ?? throw Lookups.SessionNotFound(workspaceName, name);
        }

        // Collections are created in (observer, observed) id order, so concurrent writers creating the same new
        // collections take their unique-key locks in one order and cannot deadlock.
        var keys = conclusions
            .Select(c => (Observer: peers[c.Source.ObserverName], Observed: peers[c.Source.ObservedName]))
            .Distinct()
            .Order()
            .ToList();
        var collections = new Dictionary<(long Observer, long Observed), long>();
        foreach (var key in keys)
        {
            collections[key] = await EnsureCollectionAsync(db, workspaceId, key.Observer, key.Observed, now, ct);
        }

        return
        [
            .. conclusions.Select(c => new References(
                collections[(peers[c.Source.ObserverName], peers[c.Source.ObservedName])],
                c.Source.SessionName is { } session ? sessions[session] : null)),
        ];
    }

    internal static async Task<long> EnsureCollectionAsync(
        NachosDbContext db, long workspaceId, long observer, long observed, DateTimeOffset now, CancellationToken ct)
    {
        if (await FindCollectionIdAsync(db, workspaceId, observer, observed, ct) is { } existing)
        {
            return existing;
        }

        try
        {
            return (await db.Database
                    .SqlQueryRaw<long>(
                        """
                        INSERT dbo.Collections (WorkspaceId, ObserverPeerId, ObservedPeerId, CreatedAt)
                        OUTPUT inserted.Id AS [Value]
                        VALUES (@workspace, @observer, @observed, @now)
                        """,
                        SqlParameters.Long("@workspace", workspaceId),
                        SqlParameters.Long("@observer", observer),
                        SqlParameters.Long("@observed", observed),
                        SqlParameters.Time("@now", now))
                    .ToListAsync(ct))
                .Single();
        }
        catch (Exception ex) when (SqlErrors.IsUniqueViolation(ex))
        {
            return await FindCollectionIdAsync(db, workspaceId, observer, observed, ct)
                ?? throw new InvalidOperationException("A collection's insert lost a race to a row it cannot read.", ex);
        }
    }

    /// <summary>
    /// Inserts the conclusions (pending unless an embedding is given) and their source rows, and returns each one's public
    /// id and stored source ids. A source id that names no conclusion of the workspace cannot be stored and is left out.
    /// </summary>
    private static async Task<List<(string PublicId, IReadOnlyList<string> SourceIds)>> InsertRowsAsync(
        NachosDbContext db, long workspaceId, List<OwnedConclusion> conclusions, List<References> references, DateTimeOffset now, CancellationToken ct)
    {
        var sources = await ResolveSourcesAsync(db, workspaceId, conclusions.SelectMany(c => c.Source.SourceIds), ct);
        var inserted = new List<(string, IReadOnlyList<string>)>(conclusions.Count);
        var publicIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (conclusion, reference) in conclusions.Zip(references))
        {
            string publicId;
            do
            {
                publicId = PublicId.New();
            }
            while (!publicIds.Add(publicId));

            var embedding = conclusion.Embedding;
            var parameters = new List<SqlParameter>
            {
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@publicId", publicId),
                SqlParameters.Long("@collection", reference.CollectionId),
                SqlParameters.OptionalLong("@session", reference.SessionId),
                SqlParameters.Byte("@level", (byte)conclusion.Source.Level),
                SqlParameters.LongText("@content", conclusion.Source.Content),
                SqlParameters.Binary("@hash", ContentHash.Of(conclusion.Source.Content)),
                SqlParameters.Byte("@state", embedding is null ? (byte)0 : (byte)1),
                SqlParameters.LongText("@metadata", conclusion.InternalMetadata),
                SqlParameters.Time("@now", now),
            };
            if (embedding is { } vector)
            {
                parameters.Add(SqlParameters.Vector("@embedding", vector));
            }

            var sql = embedding is null
                ? """
                  INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, EmbeddingState, InternalMetadata, CreatedAt)
                  OUTPUT inserted.Id AS [Value]
                  VALUES (@workspace, @publicId, @collection, @session, @level, @content, @hash, @state, @metadata, @now)
                  """
                : """
                  INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, Embedding, EmbeddingState, InternalMetadata, CreatedAt)
                  OUTPUT inserted.Id AS [Value]
                  VALUES (@workspace, @publicId, @collection, @session, @level, @content, @hash, @embedding, @state, @metadata, @now)
                  """;
            var id = (await db.Database.SqlQueryRaw<long>(sql, [.. parameters]).ToListAsync(ct)).Single();

            var sourceIds = conclusion.Source.SourceIds.Where(sources.ContainsKey).ToList();
            if (sourceIds.Count > 0)
            {
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT dbo.ConclusionSources (DerivedId, Position, SourceId)
                    SELECT @derived, CAST([key] AS int), CAST([value] AS bigint) FROM OPENJSON(@sources)
                    """,
                    [
                        SqlParameters.Long("@derived", id),
                        SqlParameters.LongText("@sources", JsonSerializer.Serialize(sourceIds.Select(source => sources[source]))),
                    ],
                    ct);
            }

            inserted.Add((publicId, sourceIds));
        }

        return inserted;
    }

    /// <summary>The conclusions of the given public ids, live or tombstoned.</summary>
    internal const string ResolveSourcesSql = """
        SELECT c.Id, c.PublicId FROM dbo.Conclusions AS c
        JOIN OPENJSON(@ids) AS j ON c.PublicId = j.[value] COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(c.PublicId) = DATALENGTH(j.[value])
        WHERE c.WorkspaceId = @workspace
        """;

    /// <summary>The internal ids of the workspace's conclusions (live or tombstoned) with these public ids.</summary>
    private static async Task<Dictionary<string, long>> ResolveSourcesAsync(
        NachosDbContext db, long workspaceId, IEnumerable<string> publicIds, CancellationToken ct)
    {
        var distinct = publicIds.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
        {
            return new Dictionary<string, long>(StringComparer.Ordinal);
        }

        var rows = await db.Database
            .SqlQueryRaw<SourceRow>(
                ResolveSourcesSql,
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(distinct)),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
        return rows.ToDictionary(row => row.PublicId, row => row.Id, StringComparer.Ordinal);
    }

    /// <summary>The live conclusions of the given public ids, with the observer of each one's collection.</summary>
    internal const string ResolveTargetsSql = """
        SELECT c.Id, c.PublicId, c.CollectionId, p.Name AS ObserverName FROM dbo.Conclusions AS c
        JOIN dbo.Collections AS col ON col.Id = c.CollectionId
        JOIN dbo.Peers AS p ON p.Id = col.ObserverPeerId
        JOIN OPENJSON(@ids) AS j ON c.PublicId = j.[value] COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(c.PublicId) = DATALENGTH(j.[value])
        WHERE c.WorkspaceId = @workspace AND c.DeletedAt IS NULL
        """;

    /// <summary>
    /// The live conclusions a derivation corroborates or replaces, in <c>Id</c> order, each with how much it is re-derived
    /// (each corroboration counts; a replacement counts once unless the id is also corroborated), its last replacement and
    /// the message ids that corroborated it, if any. Missing and tombstoned ids are left out.
    /// </summary>
    private static async Task<List<Target>> ResolveTargetsAsync(
        NachosDbContext db,
        long workspaceId,
        IReadOnlyList<string> corroborations,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? corroborationSources,
        List<OwnedReplacement> replacements,
        CancellationToken ct)
    {
        var ids = corroborations.Concat(replacements.Select(r => r.ConclusionId)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var live = await db.Database
            .SqlQueryRaw<TargetRow>(
                ResolveTargetsSql,
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(ids)),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);

        var corroborated = corroborations.CountBy(id => id, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        return
        [
            .. live.OrderBy(row => row.Id).Select(row =>
            {
                var replacementCount = replacements.Count(r => string.Equals(r.ConclusionId, row.PublicId, StringComparison.Ordinal));
                var increment = corroborated.TryGetValue(row.PublicId, out var count) ? count : replacementCount;
                var replacement = replacements.LastOrDefault(r => string.Equals(r.ConclusionId, row.PublicId, StringComparison.Ordinal));
                var sources = corroborated.ContainsKey(row.PublicId) ? corroborationSources?.GetValueOrDefault(row.PublicId) : null;
                return new Target(row.Id, row.CollectionId, row.ObserverName, increment, replacement, sources);
            }),
        ];
    }

    /// <summary>Adds explicit inserts to <c>NewExplicitCount</c> and sets <c>LastActivityAt</c>, one collection at a time in <c>Id</c> order.</summary>
    internal static async Task UpdateCountersAsync(NachosDbContext db, SortedDictionary<long, int> counters, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var (collectionId, explicitInserts) in counters)
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE dbo.Collections SET NewExplicitCount = NewExplicitCount + @explicit, LastActivityAt = @now WHERE Id = @collection",
                [SqlParameters.Int("@explicit", explicitInserts), SqlParameters.Time("@now", now), SqlParameters.Long("@collection", collectionId)],
                ct);
        }
    }

    /// <summary>
    /// Fails a derivation that replaces a conclusion no longer there: the replacement's text is new, so skipping it would
    /// lose it. The transaction rolls back, and the queue's retry derives the batch again over what is live.
    /// </summary>
    /// <exception cref="ConflictException"><paramref name="goneIds"/> is not empty; the message names ids only.</exception>
    private static void RequireReplaced(string[] goneIds)
    {
        if (goneIds.Length > 0)
        {
            throw new ConflictException(
                $"Replaced conclusions no longer exist: {string.Join(", ", goneIds.Distinct(StringComparer.Ordinal))}. The batch is derived again.");
        }
    }

    /// <summary>
    /// Applies corroborations and replacements, one row at a time in <c>Id</c> order; a row tombstoned meanwhile is left
    /// alone when only corroborated, and fails the commit when replaced (<see cref="RequireReplaced"/>). A row with corroborating message ids is first read under an update lock, so the merge of its
    /// <c>source_message_ids</c> loses no concurrent metadata write.
    /// </summary>
    private static async Task RederiveAsync(NachosDbContext db, List<Target> targets, CancellationToken ct)
    {
        foreach (var target in targets)
        {
            var parameters = new List<SqlParameter>
            {
                SqlParameters.Int("@increment", target.Increment),
                SqlParameters.Long("@id", target.Id),
            };
            var assignments = "TimesDerived = TimesDerived + @increment";
            if (target.Sources is { Count: > 0 } sources && await ReadMetadataForUpdateAsync(db, target.Id, ct) is { } stored)
            {
                parameters.Add(SqlParameters.LongText("@metadata", MergeSourceMessageIds(stored, sources)));
                assignments += ", InternalMetadata = @metadata";
            }

            if (target.Replacement is { } replacement)
            {
                parameters.Add(SqlParameters.LongText("@content", replacement.Content));
                parameters.Add(SqlParameters.Binary("@hash", ContentHash.Of(replacement.Content)));
                if (replacement.Embedding is { } vector)
                {
                    parameters.Add(SqlParameters.Vector("@embedding", vector));
                    assignments += ", Content = @content, ContentHash = @hash, Embedding = @embedding, EmbeddingState = 1";
                }
                else
                {
                    assignments += ", Content = @content, ContentHash = @hash, Embedding = NULL, EmbeddingState = 0";
                }
            }

            var sql = string.Concat("UPDATE dbo.Conclusions SET ", assignments, " WHERE Id = @id AND DeletedAt IS NULL");
            var updated = await db.Database.ExecuteSqlRawAsync(sql, parameters, ct);
            // The update waits for a tombstone in flight: no row means the replaced conclusion is gone.
            if (updated == 0 && target.Replacement is { } lost)
            {
                RequireReplaced([lost.ConclusionId]);
            }
        }
    }

    /// <summary>The row's stored internal metadata, update-locked to commit; null when it is gone or tombstoned.</summary>
    private static async Task<string?> ReadMetadataForUpdateAsync(NachosDbContext db, long id, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<string>(
                "SELECT InternalMetadata AS [Value] FROM dbo.Conclusions WITH (UPDLOCK, ROWLOCK) WHERE Id = @id AND DeletedAt IS NULL",
                SqlParameters.Long("@id", id))
            .ToListAsync(ct))
        .SingleOrDefault();

    /// <summary>
    /// <paramref name="stored"/> with <c>source_message_ids</c> replaced by the ordered, ordinally de-duplicated union of
    /// the ids already there and <paramref name="sources"/>.
    /// </summary>
    private static string MergeSourceMessageIds(string stored, IReadOnlyList<string> sources)
    {
        var metadata = SqlJson.FromStorage(stored);
        IEnumerable<string> existing = metadata["source_message_ids"] is JsonArray ids ? [.. ids.Select(id => id!.GetValue<string>())] : [];
        metadata["source_message_ids"] = new JsonArray([.. existing.Concat(sources).Distinct(StringComparer.Ordinal).Select(id => JsonValue.Create(id))]);
        return SqlJson.ToStorage(metadata, JsonField.InternalMetadata);
    }

    private static async Task<IReadOnlyList<ConclusionRecord>> ToRecordsAsync(
        NachosDbContext db, long workspaceId, string workspaceName, List<ConclusionRow> rows, CancellationToken ct)
    {
        var sources = await SourceIdsAsync(db, workspaceId, rows, ct);
        return
        [
            .. rows.Select(row => new ConclusionRecord(
                row.PublicId,
                workspaceName,
                row.ObserverName,
                row.ObservedName,
                row.SessionName,
                (ConclusionLevel)row.Level,
                row.Content,
                row.TimesDerived,
                sources.TryGetValue(row.Id, out var ids) ? ids : [],
                SqlJson.FromStorage(row.InternalMetadata),
                row.CreatedAt)),
        ];
    }

    private static async Task<IReadOnlyList<ConclusionMatch>> ToMatchesAsync(
        NachosDbContext db, long workspaceId, string workspaceName, List<ConclusionRow> rows, CancellationToken ct)
    {
        var records = await ToRecordsAsync(db, workspaceId, workspaceName, rows, ct);
        return [.. records.Zip(rows).Select(pair => new ConclusionMatch(pair.First, pair.Second.Distance!.Value))];
    }

    /// <summary>The stored sources of the given conclusions.</summary>
    internal const string SourceLinksSql = """
        SELECT cs.DerivedId, cs.Position, src.PublicId
        FROM dbo.ConclusionSources AS cs
        JOIN dbo.Conclusions AS src ON src.Id = cs.SourceId AND src.WorkspaceId = @workspace
        WHERE cs.DerivedId IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@ids))
        """;

    /// <summary>The source public ids of each row that has any, in <c>Position</c> order, leaving out purged sources.</summary>
    private static async Task<Dictionary<long, IReadOnlyList<string>>> SourceIdsAsync(
        NachosDbContext db, long workspaceId, List<ConclusionRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var links = await db.Database
            .SqlQueryRaw<SourceLinkRow>(
                SourceLinksSql,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(rows.Select(row => row.Id))))
            .ToListAsync(ct);
        return links
            .GroupBy(link => link.DerivedId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)[.. group.OrderBy(link => link.Position).Select(link => link.PublicId)]);
    }

    /// <summary>A validated conclusion to insert, with its internal metadata as the stored JSON text.</summary>
    private sealed record OwnedConclusion(NewConclusion Source, string InternalMetadata, ReadOnlyMemory<float>? Embedding);

    private sealed record OwnedReplacement(string ConclusionId, string Content, ReadOnlyMemory<float>? Embedding);

    private sealed record References(long CollectionId, long? SessionId);

    private sealed record Target(long Id, long CollectionId, string ObserverName, int Increment, OwnedReplacement? Replacement, IReadOnlyList<string>? Sources);

    private sealed record TombstonedRow(long Id, long CollectionId);

    private sealed record HeldRow(int Ordinal, string PublicId, string Content);

    private sealed record PairRow(string ObserverName, string ObservedName);

    private sealed record CollectionRow(int NewExplicitCount, DateTimeOffset? LastActivityAt, DateTimeOffset? LastDreamAt, DateTimeOffset CreatedAt);

    private sealed record TargetRow(long Id, string PublicId, long CollectionId, string ObserverName);

    private sealed record SourceRow(long Id, string PublicId);

    private sealed record SourceLinkRow(long DerivedId, int Position, string PublicId);
}
