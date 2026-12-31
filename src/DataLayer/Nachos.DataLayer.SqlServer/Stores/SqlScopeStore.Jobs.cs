using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>
/// A step is one transaction in the store's lock order: the lease row, the workspace's and session's admission, the
/// scope row, its membership, the work items, the support locks, then conclusions.
/// </remarks>
internal sealed partial class SqlScopeStore
{
    /// <summary>
    /// Records that a scope has no removal outstanding, once no ended membership is still to be purged and no member is
    /// being deleted. A statement of its own, run with the scope rows already update-locked, so that it sees every
    /// removal that committed before the locks were granted. The caller appends which rows: two statements, so that
    /// settling one scope never locks another's row.
    /// </summary>
    private const string Settle = """
        UPDATE t SET PurgedRevision = t.RemovalRevision
        FROM dbo.Scopes AS t
        WHERE t.PurgedRevision < t.RemovalRevision
          AND NOT EXISTS (
              SELECT 1 FROM dbo.ScopeSessions AS m JOIN dbo.Sessions AS s ON s.Id = m.SessionId
              WHERE m.ScopeId = t.Id AND ((m.RemovedAt IS NOT NULL AND m.BackfillState <> 1) OR s.LifecycleState = 2))
        """;

    /// <summary>Settles every scope of the workspace, inside the caller's transaction.</summary>
    internal static async Task SettleAllAsync(NachosDbContext db, long workspaceId, CancellationToken ct)
    {
        await LockInIdOrderAsync(db, workspaceId, names: null, ct);
        await db.Database.ExecuteSqlRawAsync(
            Settle + " AND t.WorkspaceId = @workspace", [SqlParameters.Long("@workspace", workspaceId)], ct);
    }

    /// <summary><see cref="LockInIdOrderAsync"/> for the scopes that hold the session.</summary>
    internal static async Task LockScopesOfSessionAsync(
        NachosDbContext db, long workspaceId, long sessionId, CancellationToken ct)
    {
        var names = await db.Database
            .SqlQueryRaw<string>(
                "SELECT t.Name AS [Value] FROM dbo.ScopeSessions AS m JOIN dbo.Scopes AS t ON t.Id = m.ScopeId WHERE m.WorkspaceId = @workspace AND m.SessionId = @session AND m.RemovedAt IS NULL",
                SqlParameters.Long("@workspace", workspaceId), SqlParameters.Long("@session", sessionId))
            .ToListAsync(ct);
        if (names.Count > 0)
        {
            await LockInIdOrderAsync(db, workspaceId, names, ct);
        }
    }

    /// <summary>
    /// Update-locks the rows of the named scopes, or of every scope of the workspace, one after another in <c>Id</c>
    /// order, inside the caller's transaction: every writer that locks several scopes takes them in this order. Each is
    /// found by name and then read, which locks what a backfill step and a membership change lock.
    /// </summary>
    internal static async Task LockInIdOrderAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<string>? names, CancellationToken ct)
    {
        // Without locks: a scope's id and name never change.
        var scopes = await db.Database
            .SqlQueryRaw<ScopeName>(
                """
                SELECT t.Id, t.Name FROM dbo.Scopes AS t
                WHERE t.WorkspaceId = @workspace
                  AND (@names IS NULL OR t.Name IN (SELECT [value] COLLATE Latin1_General_100_BIN2_UTF8 FROM OPENJSON(@names)))
                """,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.OptionalLongText("@names", names is null ? null : JsonSerializer.Serialize(names)))
            .ToListAsync(ct);
        await db.Database
            .SqlQueryRaw<long>(
                """
                SELECT t.ObserverPeerId AS [Value] FROM OPENJSON(@ordered) AS n
                INNER LOOP JOIN dbo.Scopes AS t WITH (UPDLOCK, ROWLOCK, FORCESEEK, INDEX(UQ_Scopes_Workspace_Name))
                    ON t.WorkspaceId = @workspace AND t.Name = n.[value] COLLATE Latin1_General_100_BIN2_UTF8
                OPTION (FORCE ORDER)
                """,
                SqlParameters.LongText("@ordered", JsonSerializer.Serialize(scopes.OrderBy(scope => scope.Id).Select(scope => scope.Name))),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
    }

    private static Task<int> SettleOneAsync(NachosDbContext db, long scopeId, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(Settle + " AND t.Id = @scope", [SqlParameters.Long("@scope", scopeId)], ct);

    public Task<ScopeStep> BackfillAsync(WorkLease lease, int batchSize, CancellationToken ct) =>
        StepAsync(lease, batchSize, removes: false, ct);

    public Task<ScopeStep> PurgeRemovedAsync(WorkLease lease, int batchSize, CancellationToken ct) =>
        StepAsync(lease, batchSize, removes: true, ct);

    private async Task<ScopeStep> StepAsync(WorkLease lease, int batchSize, bool removes, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        var payload = lease.Items[0].Payload;
        var workspaceName = lease.Items[0].WorkspaceName!;
        var scopeName = payload[ScopePayload.ScopeKey]!.GetValue<string>();
        var sessionName = payload[ScopePayload.SessionKey]!.GetValue<string>();
        var generation = lease.Items.Max(item => item.Payload[ScopePayload.GenerationKey]!.GetValue<int>());

        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        if (!await WriteAdmission.AdmitWorkerAsync(db, workspaceName, [sessionName], [], ct))
        {
            await SqlWorkQueue.DiscardAsResourceDeletedAsync(db, transaction, lease, now, ct);
            return ScopeStep.Done;
        }

        var session = await Lookups.RequireSessionAsync(db, workspaceName, sessionName, ct);
        var scope = (await db.Database
            .SqlQueryRaw<ScopeKey>(
                "SELECT t.Id, t.ObserverPeerId FROM dbo.Scopes AS t WITH (UPDLOCK, ROWLOCK) WHERE t.WorkspaceId = @workspace" + Named,
                SqlParameters.Long("@workspace", session.WorkspaceId), SqlParameters.Text("@name", scopeName))
            .ToListAsync(ct))
            .SingleOrDefault();
        var member = scope is null
            ? null
            : (await db.Database
                .SqlQueryRaw<MemberState>(
                    "SELECT Generation, JoinSeq, BackfillCursor, BackfillState, CAST(CASE WHEN RemovedAt IS NULL THEN 0 ELSE 1 END AS bit) AS Removed FROM dbo.ScopeSessions WHERE ScopeId = @scope AND SessionId = @session",
                    SqlParameters.Long("@scope", scope.Id), SqlParameters.Long("@session", session.SessionId))
                .ToListAsync(ct))
                .SingleOrDefault();
        var step = ScopeStep.Done;
        if (scope is not null && member is not null && member.Generation == generation && member.Removed == removes
            && member.BackfillState != (byte)ScopeBackfillState.Completed)
        {
            if (!removes && await IsAwaitingDerivationAsync(db, session, member.JoinSeq, ct))
            {
                return ScopeStep.Waiting;
            }

            var more = removes
                ? await PurgeAsync(db, session, workspaceName, scope, batchSize, now, ct)
                : await CopyAsync(db, session, scope, member.BackfillCursor, batchSize, now, ct);
            if (more)
            {
                await transaction.CommitAsync(ct);
                return ScopeStep.More;
            }

            await db.Database.ExecuteSqlRawAsync(
                "UPDATE dbo.ScopeSessions SET BackfillState = 1, BackfillUpdatedAt = @now WHERE ScopeId = @scope AND SessionId = @session",
                [SqlParameters.Time("@now", now), SqlParameters.Long("@scope", scope.Id), SqlParameters.Long("@session", session.SessionId)],
                ct);
        }

        if (scope is not null)
        {
            await SettleOneAsync(db, scope.Id, ct);
        }

        await SqlWorkQueue.CompleteItemsAsync(db, lease, now, error: null, ct);
        await SqlWorkQueue.FreeLeaseAsync(db, lease, ct);
        await transaction.CommitAsync(ct);
        return step;
    }

    // A derivation's writes and its items' completion are one commit, so with no item open its conclusions are visible.
    private static async Task<bool> IsAwaitingDerivationAsync(
        NachosDbContext db, SessionKey session, long joinSeq, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<int>(
                """
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM dbo.WorkItems AS i JOIN dbo.Messages AS m ON m.Id = i.MessageId
                    WHERE i.WorkspaceId = @workspace AND i.SessionId = @session AND i.TaskType = @type AND i.Status IN (0, 1) AND m.Seq < @join)
                THEN 1 ELSE 0 END AS [Value]
                """,
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.Byte("@type", (byte)WorkTaskType.Representation),
                SqlParameters.Long("@join", joinSeq))
            .ToListAsync(ct))
        .Single() == 1;

    private static async Task<bool> CopyAsync(
        NachosDbContext db, SessionKey session, ScopeKey scope, long cursor, int batchSize, DateTimeOffset now, CancellationToken ct)
    {
        var batch = await db.Database
            .SqlQueryRaw<SourceRow>(
                """
                SELECT TOP (@batch) c.Id, k.ObservedPeerId
                FROM dbo.Conclusions AS c
                JOIN dbo.Collections AS k ON k.Id = c.CollectionId AND k.ObserverPeerId = k.ObservedPeerId
                JOIN dbo.Peers AS p ON p.WorkspaceId = k.WorkspaceId AND p.Id = k.ObserverPeerId AND p.IsInternal = 0
                WHERE c.WorkspaceId = @workspace AND c.SessionId = @session AND c.Level = 0 AND c.DeletedAt IS NULL AND c.Id > @cursor
                ORDER BY c.Id
                """,
                SqlParameters.Int("@batch", batchSize),
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.Long("@cursor", cursor))
            .ToListAsync(ct);
        var collections = new Dictionary<long, long>();
        foreach (var observed in batch.Select(row => row.ObservedPeerId).Distinct().Order())
        {
            collections[observed] = await SqlConclusionStore.EnsureCollectionAsync(
                db, session.WorkspaceId, scope.ObserverPeerId, observed, now, ct);
        }

        // One statement per conclusion: each sees the copies before it, so equal contents are copied once.
        var copied = new SortedDictionary<long, int>();
        foreach (var row in batch)
        {
            var collection = collections[row.ObservedPeerId];
            var inserted = await db.Database.ExecuteSqlRawAsync(
                """
                INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, Embedding, EmbeddingState, InternalMetadata, CreatedAt)
                SELECT s.WorkspaceId, @publicId, @collection, s.SessionId, s.Level, s.Content, s.ContentHash, s.Embedding, s.EmbeddingState, s.InternalMetadata, s.CreatedAt
                FROM dbo.Conclusions AS s
                WHERE s.Id = @source AND s.DeletedAt IS NULL AND NOT EXISTS (
                    SELECT 1 FROM dbo.Conclusions AS t
                    WHERE t.WorkspaceId = s.WorkspaceId AND t.CollectionId = @collection AND t.SessionId = s.SessionId
                      AND t.Level = s.Level AND t.DeletedAt IS NULL AND t.ContentHash = s.ContentHash
                      AND t.Content = s.Content COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(t.Content) = DATALENGTH(s.Content))
                """,
                [
                    SqlParameters.Text("@publicId", PublicId.New()),
                    SqlParameters.Long("@collection", collection),
                    SqlParameters.Long("@source", row.Id),
                ],
                ct);
            copied[collection] = copied.GetValueOrDefault(collection) + inserted;
        }

        foreach (var untouched in copied.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToList())
        {
            copied.Remove(untouched);
        }

        await SqlConclusionStore.UpdateCountersAsync(db, copied, now, ct);
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE dbo.ScopeSessions SET BackfillCursor = @cursor, DocsCopied = DocsCopied + @copied, BackfillUpdatedAt = @now WHERE ScopeId = @scope AND SessionId = @session",
            [
                SqlParameters.Long("@cursor", batch.Count > 0 ? batch[^1].Id : cursor),
                SqlParameters.Int("@copied", copied.Values.Sum()),
                SqlParameters.Time("@now", now),
                SqlParameters.Long("@scope", scope.Id),
                SqlParameters.Long("@session", session.SessionId),
            ],
            ct);
        return batch.Count == batchSize;
    }

    private static async Task<bool> PurgeAsync(
        NachosDbContext db,
        SessionKey session,
        string workspaceName,
        ScopeKey scope,
        int batchSize,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var collections = await db.Database
            .SqlQueryRaw<long>(
                "SELECT Id AS [Value] FROM dbo.Collections WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer",
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@observer", scope.ObserverPeerId))
            .ToListAsync(ct);
        await SqlConclusionStore.LockSupportAsync(db, collections, ct);
        var gone = await db.Database
            .SqlQueryRaw<GoneRow>(
                """
                UPDATE TOP (@batch) c SET DeletedAt = @now
                OUTPUT inserted.Id, inserted.CollectionId
                FROM dbo.Conclusions AS c
                WHERE c.WorkspaceId = @workspace AND c.SessionId = @session AND c.DeletedAt IS NULL
                  AND c.CollectionId IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@collections))
                """,
                SqlParameters.Int("@batch", batchSize),
                SqlParameters.Time("@now", now),
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.LongText("@collections", JsonSerializer.Serialize(collections)))
            .ToListAsync(ct);
        if (gone.Count > 0)
        {
            await SqlConclusionStore.CascadeAndRefreshAsync(
                db,
                session.WorkspaceId,
                workspaceName,
                [.. gone.Select(row => row.Id)],
                gone.Select(row => row.CollectionId),
                now,
                ct);
        }

        return gone.Count == batchSize;
    }

    private static async Task<HashSet<(string WorkUnitKey, int Generation)>> DeadLetteredBackfillsAsync(
        NachosDbContext db, long workspaceId, string scopeName, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<DeadRow>(
                "SELECT WorkUnitKey, CAST(JSON_VALUE(Payload, '$.generation') AS int) AS Generation FROM dbo.WorkItems WHERE WorkspaceId = @workspace AND TaskType = @type AND Status = 3 AND JSON_VALUE(Payload, '$.scope') COLLATE Latin1_General_100_BIN2_UTF8 = @scope",
                SqlParameters.Text("@scope", scopeName),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Byte("@type", (byte)WorkTaskType.ScopeBackfill))
            .ToListAsync(ct))
        .Select(row => (row.WorkUnitKey, row.Generation))
        .ToHashSet();

    private sealed record ScopeKey(long Id, long ObserverPeerId);

    private sealed record MemberState(int Generation, long JoinSeq, long BackfillCursor, byte BackfillState, bool Removed);

    private sealed record SourceRow(long Id, long ObservedPeerId);

    private sealed record GoneRow(long Id, long CollectionId);

    private sealed record DeadRow(string WorkUnitKey, int Generation);

    private sealed record ScopeName(long Id, string Name);
}
