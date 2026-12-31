using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <summary>
/// Deletion acceptance, the deletion job's steps and job listing (spec §13.1).
/// </summary>
/// <remarks>
/// <para>
/// Each acceptance is one transaction that takes the target row's exclusive lock <b>first</b>, with an <c>UPDATE</c> that
/// bumps <c>LifecycleVersion</c>, before any predicate is evaluated: it waits for every writer holding the row's S lock
/// (<see cref="WriteAdmission"/>) and blocks every later one until commit. A session's acceptance first takes the
/// workspace's S lock, in the lock order workspace → session.
/// </para>
/// <para>
/// A repeated acceptance of a target already being deleted rolls back (nothing changes) and returns the recorded job.
/// </para>
/// <para>
/// Each job step is one transaction that takes lease rows first (its own fence, and in the cancel step the leases it
/// fences), then the target's parent rows (<see cref="WriteAdmission"/>), then child rows: the lock order of every lease
/// writer (<see cref="SqlWorkQueue"/>). A purge batch deletes at most its batch size of rows, child first, each statement
/// by <c>TOP</c>, so no batch escalates to a table lock at the default size.
/// </para>
/// </remarks>
internal sealed class SqlDeletionStore(SqlStoreRuntime runtime) : IDeletionStore
{
    private const string Superseded = "superseded_by_workspace_deletion";

    public async Task<DeletionAcceptance> BeginDeleteSessionAsync(string workspaceName, string sessionName, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(workspaceName);
        ArgumentNullException.ThrowIfNull(sessionName);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);
        var session = (await db.Database
                .SqlQueryRaw<LifecycleRow>(
                    """
                    UPDATE dbo.Sessions SET LifecycleVersion = LifecycleVersion + 1
                    OUTPUT inserted.Id, inserted.LifecycleState, inserted.DeletionJobId
                    WHERE WorkspaceId = @workspace AND Name = @name AND DATALENGTH(Name) = DATALENGTH(@name)
                    """,
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Text("@name", sessionName))
                .ToListAsync(ct))
            .SingleOrDefault() ?? throw Lookups.SessionNotFound(workspaceName, sessionName);
        if (session.AlreadyAccepted() is { } existing)
        {
            await transaction.RollbackAsync(ct);
            return existing;
        }

        // Its scopes have lost it, and hold what they took from it until the purge is done. Their rows are taken first, in
        // the order every writer of several scopes takes them; the session's row lock keeps its memberships still.
        await SqlScopeStore.LockScopesOfSessionAsync(db, workspaceId, session.Id, ct);
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE t SET Revision = t.Revision + 1, RemovalRevision = t.RemovalRevision + 1 FROM dbo.Scopes AS t JOIN dbo.ScopeSessions AS m ON m.ScopeId = t.Id WHERE m.WorkspaceId = @workspace AND m.SessionId = @session AND m.RemovedAt IS NULL",
            [SqlParameters.Long("@workspace", workspaceId), SqlParameters.Long("@session", session.Id)],
            ct);
        await PauseBeforeTransitionAsync(ct);
        var jobId = await EnqueueAsync(db, workspaceId, session.Id, DeletionTarget.Session(workspaceName, sessionName), ct);
        await MarkDeletingAsync(db, "dbo.Sessions", session.Id, jobId, ct);
        await transaction.CommitAsync(ct);
        return new DeletionAcceptance(jobId, AlreadyDeleting: false);
    }

    public async Task<DeletionAcceptance> BeginDeleteWorkspaceAsync(string workspaceName, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(workspaceName);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var workspace = (await db.Database
                .SqlQueryRaw<LifecycleRow>(
                    """
                    UPDATE dbo.Workspaces SET LifecycleVersion = LifecycleVersion + 1
                    OUTPUT inserted.Id, inserted.LifecycleState, inserted.DeletionJobId
                    WHERE Name = @name AND DATALENGTH(Name) = DATALENGTH(@name)
                    """,
                    SqlParameters.Text("@name", workspaceName))
                .ToListAsync(ct))
            .SingleOrDefault() ?? throw Lookups.WorkspaceNotFound(workspaceName);
        if (workspace.AlreadyAccepted() is { } existing)
        {
            await transaction.RollbackAsync(ct);
            return existing;
        }

        // With X held, no session can be created or reactivated: those writers need the workspace's S lock first. This
        // statement's snapshot starts after X was granted, so it sees every one that committed before.
        var active = await db.Database
            .SqlQueryRaw<int>(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.Sessions WHERE WorkspaceId = @workspace AND LifecycleState = 0) THEN 1 ELSE 0 END AS [Value]",
                SqlParameters.Long("@workspace", workspace.Id))
            .ToListAsync(ct);
        if (active.Single() == 1)
        {
            await transaction.RollbackAsync(ct);
            throw new ConflictException("workspace has active sessions");
        }

        await PauseBeforeTransitionAsync(ct);
        var jobId = await EnqueueAsync(db, workspace.Id, sessionId: null, DeletionTarget.Workspace(workspaceName), ct);
        await MarkDeletingAsync(db, "dbo.Workspaces", workspace.Id, jobId, ct);
        await transaction.CommitAsync(ct);
        return new DeletionAcceptance(jobId, AlreadyDeleting: false);
    }

    /// <remarks>
    /// One transaction, in the lock order of every lease writer: the job's own lease row (the fence); then, by snapshot
    /// reads, the target's keys and the units of its open items; then each of those units' lease rows, deleted one at a
    /// time (other deletion units first, then the rest, each in ordinal order, so two jobs whose sets overlap take them in
    /// the same order); only then the parent rows (<see cref="WriteAdmission.AdmitDeletionJobAsync"/>), and last the items.
    /// The step never waits for a lease row while it holds a parent row.
    /// </remarks>
    public async Task CancelOtherWorkAsync(WorkLease lease, DeletionTarget target, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(target);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        var scope = await WriteAdmission.FindDeletionScopeAsync(db, lease, target, ct);
        await FenceOtherLeasesAsync(db, lease, scope, ct);
        await WriteAdmission.AdmitDeletionJobAsync(db, lease, scope, ct);

        await db.Database.ExecuteSqlRawAsync(
            string.Concat(
                "DELETE i FROM dbo.WorkItems AS i WITH (FORCESEEK) WHERE ",
                ItemsOf(scope, "i"),
                " AND i.Status IN (0, 1) AND i.TaskType <> @deletion"),
            [.. ScopeParameters(scope), SqlParameters.Byte("@deletion", (byte)WorkTaskType.Deletion)],
            ct);
        if (scope.SessionId is null)
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE i SET Status = 2, Error = @superseded, CompletedAt = @now
                FROM dbo.WorkItems AS i WITH (FORCESEEK)
                WHERE i.WorkspaceId = @workspace AND i.Status IN (0, 1) AND i.TaskType = @deletion
                  AND NOT (i.WorkUnitKey = @own AND DATALENGTH(i.WorkUnitKey) = DATALENGTH(@own))
                """,
                [
                    .. ScopeParameters(scope),
                    SqlParameters.Byte("@deletion", (byte)WorkTaskType.Deletion),
                    SqlParameters.Text("@superseded", Superseded),
                    SqlParameters.Time("@now", runtime.Clock.GetUtcNow()),
                    SqlParameters.Text("@own", lease.WorkUnitKey),
                ],
                ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <remarks>
    /// One transaction: the fence, the parent rows' S locks (<see cref="WriteAdmission.AdmitDeletionJobAsync"/>), then one
    /// SQL batch that deletes <c>TOP</c> the rows left in each step in turn (<see cref="SessionSteps"/>,
    /// <see cref="WorkspaceSteps"/>) and reports whether any are left. The progress is the set of rows left, so a resumed
    /// job needs no stored checkpoint and nothing of the worker that stopped. In a session's purge, a batch that removes
    /// conclusions ends there (D26), and in the same transaction runs the support cascade from them and enqueues the
    /// deletion card refreshes (<see cref="SqlConclusionStore.CascadeAndRefreshAsync"/>, D9, D11, D38), so a lost lease
    /// cannot strand them. Ending the batch keeps the refresh's application lock ahead of the work item rows a later
    /// step deletes: a scoped dream's item shares its unit with the unscoped refresh.
    /// </remarks>
    public async Task<bool> PurgeBatchAsync(WorkLease lease, DeletionTarget target, int batchSize, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        var scope = await WriteAdmission.FindDeletionScopeAsync(db, lease, target, ct);
        await WriteAdmission.AdmitDeletionJobAsync(db, lease, scope, ct);
        var more = await PurgeAsync(db, lease, target, scope, batchSize, ct);
        await transaction.CommitAsync(ct);
        return more;
    }

    /// <remarks>
    /// One transaction: the fence (the job's own lease row), then X on the target's row
    /// (<see cref="WriteAdmission.LockDeletionTargetAsync"/>), then whatever rows are left, the row itself and the lease.
    /// A session's deletion item stays, as its record in <c>W/jobs</c>; a workspace's items all go with it, since they
    /// reference its row. A session's purge runs batch after batch until no rows are left, since a batch that removes
    /// conclusions ends there.
    /// </remarks>
    public async Task RemoveAsync(WorkLease lease, DeletionTarget target, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(target);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        var scope = await WriteAdmission.FindDeletionScopeAsync(db, lease, target, ct);
        await WriteAdmission.LockDeletionTargetAsync(db, lease, scope, ct);
        while (await PurgeAsync(db, lease, target, scope, int.MaxValue, ct))
        {
        }

        if (scope.SessionId is { } sessionId)
        {
            await db.Database.ExecuteSqlRawAsync("DELETE dbo.Sessions WHERE Id = @session", [SqlParameters.Long("@session", sessionId)], ct);
            await SqlScopeStore.SettleAllAsync(db, scope.WorkspaceId, ct);
            await SqlWorkQueue.CompleteItemsAsync(db, lease, runtime.Clock.GetUtcNow(), error: null, ct);
            await SqlWorkQueue.FreeLeaseAsync(db, lease, ct);
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync(
                "DELETE i FROM dbo.WorkItems AS i WITH (FORCESEEK) WHERE i.WorkspaceId = @workspace",
                [SqlParameters.Long("@workspace", scope.WorkspaceId)],
                ct);
            await SqlWorkQueue.FreeLeaseAsync(db, lease, ct);
            await db.Database.ExecuteSqlRawAsync(
                "DELETE dbo.Workspaces WHERE Id = @workspace", [SqlParameters.Long("@workspace", scope.WorkspaceId)], ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <remarks>
    /// Two snapshot statements (the count and the page). An open item is in progress while its unit's lease is unexpired,
    /// as in <see cref="SqlWorkQueue.GetStatusAsync"/>.
    /// </remarks>
    public async Task<Page<JobRecord>> ListJobsAsync(string workspaceName, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(page);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var rows = db.Database.SqlQueryRaw<JobRow>(
            """
            SELECT i.Id, i.WorkUnitKey, i.Payload, i.Status, i.Attempts, i.Error, i.CreatedAt, i.CompletedAt,
                   CAST(CASE WHEN i.Status IN (0, 1) AND EXISTS (
                       SELECT 1 FROM dbo.WorkUnitLeases AS l WHERE l.WorkUnitKey = i.WorkUnitKey AND l.ExpiresAt >= @now)
                   THEN 1 ELSE 0 END AS bit) AS IsLeased
            FROM dbo.WorkItems AS i
            WHERE i.WorkspaceId = @workspace AND i.TaskType = @deletion
            """,
            SqlParameters.Long("@workspace", workspaceId),
            SqlParameters.Byte("@deletion", (byte)WorkTaskType.Deletion),
            SqlParameters.Time("@now", runtime.Clock.GetUtcNow()));
        return await Paging.ToPageAsync(
            rows,
            page,
            (query, reverse) => reverse ? query.OrderByDescending(row => row.Id) : query.OrderBy(row => row.Id),
            row => row.ToRecord(workspaceName),
            ct);
    }

    /// <summary>
    /// Ends every other lease on a unit with open items in the target: its row is deleted and the unit is free, so its
    /// holder's next fence fails. One statement per lease row, in a fixed order (see <see cref="CancelOtherWorkAsync"/>).
    /// The units come from a snapshot read; no work can be added under the target once it is being deleted.
    /// </summary>
    private static async Task FenceOtherLeasesAsync(NachosDbContext db, WorkLease lease, DeletionScope scope, CancellationToken ct)
    {
        var units = await db.Database
            .SqlQueryRaw<OpenUnit>(
                string.Concat(
                    "SELECT i.WorkUnitKey, CAST(MAX(CASE WHEN i.TaskType = @deletion THEN 1 ELSE 0 END) AS bit) AS IsDeletion FROM dbo.WorkItems AS i WHERE ",
                    ItemsOf(scope, "i"),
                    " AND i.Status IN (0, 1) GROUP BY i.WorkUnitKey"),
                [.. ScopeParameters(scope), SqlParameters.Byte("@deletion", (byte)WorkTaskType.Deletion)])
            .ToListAsync(ct);
        var others = units
            .Where(unit => !string.Equals(unit.WorkUnitKey, lease.WorkUnitKey, StringComparison.Ordinal))
            .OrderByDescending(unit => unit.IsDeletion)
            .ThenBy(unit => unit.WorkUnitKey, StringComparer.Ordinal);
        foreach (var unit in others)
        {
            await SqlWorkQueue.DeleteLeaseAsync(db, unit.WorkUnitKey, ct);
        }
    }

    /// <summary>
    /// Deletes up to <paramref name="budget"/> of the target's rows, step by step in the purge order, and says whether any
    /// step still has rows. The caller holds the fence and the target's parent locks. A session's batch first takes the
    /// support locks of its conclusions' collections (<see cref="SqlConclusionStore.LockSupportAsync"/>), before any row
    /// lock of the batch; the conclusions it removed start the cascade, and the collections its <c>DELETE</c> removed them
    /// from, with those the cascade reached, get the deletion card refreshes
    /// (<see cref="SqlConclusionStore.CascadeAndRefreshAsync"/>). Those collections are among the ones it locked: the
    /// session is being deleted, so no conclusion joins it between the lock and the batch.
    /// </summary>
    private async Task<bool> PurgeAsync(
        NachosDbContext db, WorkLease lease, DeletionTarget target, DeletionScope scope, int budget, CancellationToken ct)
    {
        var sql = scope.SessionId is null ? WorkspacePurge : SessionPurge;
        var now = runtime.Clock.GetUtcNow();
        if (scope.SessionId is not null)
        {
            await SqlConclusionStore.LockSupportAsync(
                db,
                await db.Database
                    .SqlQueryRaw<long>(
                        "SELECT DISTINCT CollectionId AS [Value] FROM dbo.Conclusions WHERE WorkspaceId = @workspace AND SessionId = @session",
                        ScopeParameters(scope))
                    .ToListAsync(ct),
                ct);
        }

        var batch = (await db.Database
                .SqlQueryRaw<PurgeBatchRow>(
                    sql,
                    [
                        .. ScopeParameters(scope),
                        SqlParameters.Int("@batch", budget),
                        SqlParameters.Text("@own", lease.WorkUnitKey),
                        SqlParameters.Time("@now", now),
                    ])
                .ToListAsync(ct))
            .Single();
        if (scope.SessionId is not null && batch.Removed is { } removed)
        {
            await SqlConclusionStore.CascadeAndRefreshAsync(
                db,
                scope.WorkspaceId,
                target.WorkspaceName,
                JsonSerializer.Deserialize<long[]>(removed)!,
                batch.RemovedFrom is { } removedFrom ? JsonSerializer.Deserialize<long[]>(removedFrom)! : [],
                now,
                ct);
        }

        return batch.More;
    }

    /// <summary>The predicate on <c>dbo.WorkItems</c> (as <paramref name="alias"/>) of the items under the target.</summary>
    private static string ItemsOf(DeletionScope scope, string alias) => scope.SessionId is null
        ? $"{alias}.WorkspaceId = @workspace"
        : $"{alias}.WorkspaceId = @workspace AND {alias}.SessionId = @session";

    private static SqlParameter[] ScopeParameters(DeletionScope scope) => scope.SessionId is { } sessionId
        ? [SqlParameters.Long("@workspace", scope.WorkspaceId), SqlParameters.Long("@session", sessionId)]
        : [SqlParameters.Long("@workspace", scope.WorkspaceId)];

    /// <summary>
    /// A session's purge order: message chunks, summaries, its explicit conclusions (a batch that removes any ends there,
    /// and they start the support cascade, D7, D26), its work items other than the job's own, membership windows,
    /// memberships, messages. Its scope memberships go after its work items.
    /// </summary>
    private static readonly PurgeStep[] SessionSteps =
    [
        PurgeStep.Rows("dbo.MessageEmbeddings", "r.WorkspaceId = @workspace AND r.SessionId = @session"),
        PurgeStep.Rows("dbo.SessionSummaries", "r.SessionId = @session"),
        PurgeStep.Conclusions("r.WorkspaceId = @workspace AND r.SessionId = @session", afterDelete: "IF EXISTS (SELECT 1 FROM @gone) SET @left = 0;"),
        PurgeStep.Rows("dbo.WorkItems", "r.WorkspaceId = @workspace AND r.SessionId = @session AND " + NotOwnUnit, " WITH (FORCESEEK)"),
        PurgeStep.Rows("dbo.ScopeSessions", "r.WorkspaceId = @workspace AND r.SessionId = @session"),
        PurgeStep.Rows("dbo.SessionPeerWindows", "r.WorkspaceId = @workspace AND r.SessionId = @session"),
        PurgeStep.Rows("dbo.SessionPeers", "r.WorkspaceId = @workspace AND r.SessionId = @session"),
        PurgeStep.Rows("dbo.Messages", "r.SessionId = @session"),
    ];

    /// <summary>
    /// A workspace's purge order: the rows of all its sessions table by table (chunks, summaries, then every conclusion of
    /// the workspace with its source rows, work items other than the job's own, membership windows, memberships, messages,
    /// scope memberships, the sessions), then scopes (before the peers that observe them), collections, peer cards,
    /// idempotency records, its grants and its peers. No conclusion is tombstoned: all of them go.
    /// </summary>
    private static readonly PurgeStep[] WorkspaceSteps =
    [
        PurgeStep.Rows("dbo.MessageEmbeddings", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.SessionSummaries", "r.WorkspaceId = @workspace"),
        PurgeStep.Conclusions("r.WorkspaceId = @workspace", afterDelete: ""),
        PurgeStep.Rows("dbo.WorkItems", "r.WorkspaceId = @workspace AND " + NotOwnUnit, " WITH (FORCESEEK)"),
        PurgeStep.Rows("dbo.SessionPeerWindows", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.SessionPeers", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.Messages", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.ScopeSessions", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.Sessions", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.Scopes", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.Collections", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.PeerCards", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.IdempotencyRecords", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.PrincipalGrants", "r.WorkspaceId = @workspace"),
        PurgeStep.Rows("dbo.Peers", "r.WorkspaceId = @workspace"),
    ];

    private static readonly string SessionPurge = PurgeStep.Batch(SessionSteps);

    private static readonly string WorkspacePurge = PurgeStep.Batch(WorkspaceSteps);

    /// <summary>Every work item of the target but those of the job's own unit, compared exactly (<c>=</c> ignores trailing spaces).</summary>
    private const string NotOwnUnit = "NOT (r.WorkUnitKey = @own AND DATALENGTH(r.WorkUnitKey) = DATALENGTH(@own))";

    /// <summary>Inserts the target's deletion item, available now, and returns its id.</summary>
    private async Task<long> EnqueueAsync(
        NachosDbContext db, long workspaceId, long? sessionId, DeletionTarget target, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<long>(
                """
                INSERT dbo.WorkItems (WorkspaceId, TaskType, WorkUnitKey, Payload, Status, Attempts, AvailableAt, TokenCount, SessionId, CreatedAt)
                OUTPUT inserted.Id AS [Value]
                VALUES (@workspace, @deletion, @key, @payload, 0, 0, @now, 0, @session, @now)
                """,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Byte("@deletion", (byte)WorkTaskType.Deletion),
                SqlParameters.Text("@key", target.WorkUnitKey),
                SqlParameters.LongText("@payload", DeletionPayload.Create(target).ToJsonString()),
                SqlParameters.Time("@now", runtime.Clock.GetUtcNow()),
                SqlParameters.OptionalLong("@session", sessionId))
            .ToListAsync(ct))
        .Single();

    /// <summary>Marks the target row deleting by its job; <c>table</c> is a fixed name chosen by the caller, never user input.</summary>
    private static Task<int> MarkDeletingAsync(NachosDbContext db, string table, long id, long jobId, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            string.Concat("UPDATE ", table, " SET LifecycleState = @deleting, DeletionJobId = @job WHERE Id = @id"),
            [
                SqlParameters.Byte("@deleting", WriteAdmission.Deleting),
                SqlParameters.Long("@job", jobId),
                SqlParameters.Long("@id", id),
            ],
            ct);

    private Task PauseBeforeTransitionAsync(CancellationToken ct) =>
        runtime.BeforeLifecycleTransition?.Invoke(ct) ?? Task.CompletedTask;

    /// <summary>The target row as the acceptance's <c>UPDATE</c> outputs it.</summary>
    private sealed record LifecycleRow(long Id, byte LifecycleState, long? DeletionJobId)
    {
        /// <summary>The existing job when the target is already being deleted; null otherwise.</summary>
        public DeletionAcceptance? AlreadyAccepted()
        {
            if (LifecycleState != WriteAdmission.Deleting)
            {
                return null;
            }

            if (DeletionJobId is not { } jobId)
            {
                throw new InvalidOperationException($"Row {Id} is being deleted but records no deletion job.");
            }

            return new DeletionAcceptance(jobId, AlreadyDeleting: true);
        }
    }

    /// <summary>
    /// A purge batch's result: whether rows are left, the conclusions it removed and the collections its <c>DELETE</c>
    /// removed them from, each as a JSON array (null when none).
    /// </summary>
    private sealed record PurgeBatchRow(bool More, string? Removed, string? RemovedFrom);

    /// <summary>A unit with open items under the target; <c>IsDeletion</c> when one of them is a deletion.</summary>
    private sealed record OpenUnit(string WorkUnitKey, bool IsDeletion);

    /// <summary>
    /// One step of the purge: its <c>DELETE</c>, which runs while the batch's row budget <c>@left</c> is positive and spends
    /// it, and its <c>EXISTS</c> test for rows left. Tables and predicates are constants of this class, never input.
    /// </summary>
    private sealed record PurgeStep(string Delete, string Remaining)
    {
        public static PurgeStep Rows(string table, string predicate, string hints = "") => new(
            $"""
            IF @left > 0
            BEGIN
                DELETE TOP (@left) r FROM {table} AS r{hints} WHERE {predicate};
                SET @left -= @@ROWCOUNT;
            END;
            """,
            $"EXISTS (SELECT 1 FROM {table} AS r WHERE {predicate})");

        /// <summary>
        /// Conclusions, in any order (each batch cascades from exactly the ones it removed), with their own source rows
        /// (which reference them); <paramref name="afterDelete"/> runs with the removed ids in <c>@gone</c>. The <c>DELETE</c>
        /// outputs the collection of each row it removed into <c>@goneFrom</c>.
        /// Source rows that name a removed conclusion stay: reads leave purged sources out.
        /// </summary>
        public static PurgeStep Conclusions(string predicate, string afterDelete) => new(
            $"""
            IF @left > 0
            BEGIN
                INSERT @gone (Id) SELECT TOP (@left) r.Id FROM dbo.Conclusions AS r WHERE {predicate};
                DELETE cs FROM dbo.ConclusionSources AS cs WITH (FORCESEEK) JOIN @gone AS g ON g.Id = cs.DerivedId;
                DELETE c OUTPUT deleted.CollectionId INTO @goneFrom (CollectionId) FROM dbo.Conclusions AS c WITH (FORCESEEK) JOIN @gone AS g ON g.Id = c.Id;
                SET @left -= @@ROWCOUNT;
                {afterDelete}
            END;
            """,
            $"EXISTS (SELECT 1 FROM dbo.Conclusions AS r WHERE {predicate})");

        /// <summary>
        /// The whole batch over <c>@batch</c> rows; its one result row says whether any step has rows left and lists the
        /// conclusions it removed and their distinct collections (JSON arrays, null when none).
        /// </summary>
        public static string Batch(IReadOnlyList<PurgeStep> steps) => string.Join(
            Environment.NewLine,
            [
                "DECLARE @left int = @batch;",
                "DECLARE @gone TABLE (Id bigint PRIMARY KEY);",
                "DECLARE @goneFrom TABLE (CollectionId bigint NOT NULL);",

                .. steps.Select(step => step.Delete),
                $"SELECT CAST(CASE WHEN {string.Join(" OR ", steps.Select(step => step.Remaining))} THEN 1 ELSE 0 END AS bit) AS More,",
                "    (SELECT '[' + STRING_AGG(CAST(Id AS varchar(max)), ',') + ']' FROM @gone) AS Removed,",
                "    (SELECT '[' + STRING_AGG(CAST(CollectionId AS varchar(max)), ',') + ']' FROM (SELECT DISTINCT CollectionId FROM @goneFrom) AS f) AS RemovedFrom;",
            ]);
    }

    private sealed record JobRow(
        long Id,
        string WorkUnitKey,
        string Payload,
        byte Status,
        int Attempts,
        string? Error,
        DateTimeOffset CreatedAt,
        DateTimeOffset? CompletedAt,
        bool IsLeased)
    {
        public JobRecord ToRecord(string workspaceName)
        {
            var item = new WorkItemRecord(
                Id, workspaceName, WorkTaskType.Deletion, WorkUnitKey, SqlJson.FromStorage(Payload), Attempts, 0, null, null, CreatedAt);
            var status = Status switch
            {
                2 => JobStatus.Completed,
                3 => JobStatus.DeadLettered,
                _ when IsLeased => JobStatus.InProgress,
                _ => JobStatus.Pending,
            };
            return new JobRecord(Id, WorkTaskType.Deletion, DeletionPayload.Read(item), status, Attempts, Error, CreatedAt, CompletedAt);
        }
    }
}
