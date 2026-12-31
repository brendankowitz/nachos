using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.SqlServer.Storage;
using DreamPayload = Nachos.DataLayer.SqlServer.Storage.DreamEnqueue.DreamPayload;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>
/// Every fenced transition (<see cref="BeginAsync"/>, <see cref="CommitAsync"/>, <see cref="CancelAsync"/>) is one
/// transaction in the lock order of spec §13.1: the fence (the lease row, update-locked to commit), the deletion barrier's
/// S locks (<see cref="WriteAdmission.AdmitWorkerAsync"/>), the pair's support lock, for a commit that deletes with those of
/// every collection it can reach (<see cref="SqlDreamHistory"/>), the lease's dream item (update-locked, so the started state and
/// the persisted progress it reads are authoritative), the pair's collection (update-locked), then the conclusions
/// (tombstones, their cascade, the created rows' sources, the inserts), the peer card, the item's progress and completion,
/// with the item's own dream run row (<see cref="SqlDreamRunWriter"/>) written wherever one of these first needs it,
/// and last the lease release. Only producers take a dream unit's application lock (<see cref="DreamEnqueue"/>), and a card
/// refresh's commit or cancellation is one: it takes that lock between the support locks and its item. Caller input is validated and copied before the transaction opens.
/// </remarks>
internal sealed class SqlDreamStore(SqlStoreRuntime runtime) : IDreamStore
{
    /// <summary>The bound of the <c>Error nvarchar(4000)</c> column.</summary>
    private const int MaxErrorLength = 4000;

    /// <remarks>
    /// Each attempt is a fresh transaction: the workspace's (and scoped session's) S locks, the peers, then the unit's
    /// application lock and its items (<see cref="DreamEnqueue"/>). A deadlock victim or a contended application lock is
    /// retried (<see cref="DeadlockRetry"/>).
    /// </remarks>
    public async Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(request);
        return await DeadlockRetry.RunAsync(attempt => ScheduleOnceAsync(request, availableAt, attempt), ct);
    }

    /// <remarks>One snapshot read of a page of collections, then one of their failure and pending-derivation facts.</remarks>
    public async Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentOutOfRangeException.ThrowIfNegative(minNewExplicit);
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var db = await runtime.OpenAsync(ct);
        var rows = await db.Database
            .SqlQueryRaw<CandidateRow>(
                """
                SELECT TOP (@take) c.Id, c.WorkspaceId, w.Name AS WorkspaceName, o.Name AS ObserverName, d.Name AS ObservedName,
                       c.NewExplicitCount, c.LastActivityAt, c.LastDreamAt
                FROM dbo.Collections AS c
                JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
                JOIN dbo.Peers AS o ON o.Id = c.ObserverPeerId
                JOIN dbo.Peers AS d ON d.Id = c.ObservedPeerId
                WHERE c.Id > @after AND c.NewExplicitCount >= @min AND w.LifecycleState <> @deleting AND o.Name NOT LIKE @scopes
                ORDER BY c.Id
                """,
                SqlParameters.Int("@take", limit + 1),
                SqlParameters.Long("@after", after),
                SqlParameters.Int("@min", minNewExplicit),
                SqlParameters.Byte("@deleting", WriteAdmission.Deleting),
                // Left out here, not after the page, so scope collections never crowd out pairs that can dream.
                SqlParameters.Text("@scopes", ScopeRecord.ObserverPrefix + "%"))
            .ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        if (page.Count == 0)
        {
            return new DreamCandidatePage([], NextAfter: null);
        }

        var facts = (await db.Database
                .SqlQueryRaw<CandidateFactRow>(
                    """
                    SELECT j.Position,
                           (SELECT MAX(f.CompletedAt) FROM dbo.WorkItems AS f
                            WHERE f.Status = 3 AND f.WorkUnitKey = j.UnitKey AND DATALENGTH(f.WorkUnitKey) = DATALENGTH(j.UnitKey)) AS LastFailedOmniAt,
                           CAST(CASE WHEN EXISTS (
                               SELECT 1 FROM dbo.WorkItems AS r
                               JOIN dbo.Messages AS m ON m.Id = r.MessageId
                               JOIN dbo.Peers AS p ON p.Id = m.PeerId
                               WHERE r.WorkspaceId = j.WorkspaceId AND r.TaskType = @representation AND r.Status IN (0, 1)
                                 AND p.Name = j.Observed AND DATALENGTH(p.Name) = DATALENGTH(j.Observed)
                                 AND EXISTS (SELECT 1 FROM OPENJSON(r.Payload, '$.observers') AS v
                                             WHERE v.[value] COLLATE Latin1_General_100_BIN2 = j.Observer
                                               AND DATALENGTH(v.[value]) = DATALENGTH(j.Observer)))
                           THEN 1 ELSE 0 END AS bit) AS HasPendingDerivation
                    FROM OPENJSON(@candidates) WITH (
                        Position int '$.position', WorkspaceId bigint '$.workspace', UnitKey nvarchar(450) '$.key',
                        Observer nvarchar(512) '$.observer', Observed nvarchar(512) '$.observed') AS j
                    """,
                    SqlParameters.Byte("@representation", (byte)WorkTaskType.Representation),
                    SqlParameters.LongText(
                        "@candidates",
                        JsonSerializer.Serialize(page.Select((row, position) => new
                        {
                            position,
                            workspace = row.WorkspaceId,
                            key = WorkUnitKeys.Dream(DreamType.Omni, row.WorkspaceName, row.ObserverName, row.ObservedName),
                            observer = row.ObserverName,
                            observed = row.ObservedName,
                        }))))
                .ToListAsync(ct))
            .ToDictionary(fact => fact.Position);
        DreamCandidate[] candidates =
        [
            .. page.Select((row, position) => new DreamCandidate(
                row.WorkspaceName,
                row.ObserverName,
                row.ObservedName,
                row.NewExplicitCount,
                row.LastActivityAt,
                row.LastDreamAt,
                facts[position].LastFailedOmniAt,
                facts[position].HasPendingDerivation)),
        ];
        return new DreamCandidatePage(candidates, rows.Count > limit ? page[^1].Id : null);
    }

    public async Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(thresholds);
        var workspaceName = RequireDreamLease(lease);
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await RequireWorkspaceOfAsync(db, lease, workspaceName, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        var (item, admitted) = await AdmitAndLockItemAsync(db, lease, workspaceId, workspaceName, [], ct);
        var payload = SqlJson.FromStorage(item.Payload);
        var request = DreamPayload.RequestOf(workspaceName, payload);
        if (!admitted)
        {
            await CompleteAsync(db, transaction, lease, item.Id, payload: null, DreamOutcomes.ResourceDeleted, now, ct);
            return new DreamBegin(request, Snapshot: null, DreamOutcome.Deleted);
        }

        if (ScopeRecord.IsObserverName(request.ObserverName))
        {
            await CompleteAsync(db, transaction, lease, item.Id, payload: null, DreamOutcomes.CancelledScope, now, ct);
            return new DreamBegin(request, Snapshot: null, DreamOutcome.Cancelled);
        }

        var peers = await FindPeersAsync(db, workspaceId, request, ct);
        var started = DreamPayload.IsStarted(payload);
        if (!started && request.Trigger == DreamTrigger.Idle
            && await FailedGateAsync(db, workspaceId, peers, request, payload, thresholds, now, ct) is { } error)
        {
            await CompleteAsync(db, transaction, lease, item.Id, payload: null, error, now, ct);
            return new DreamBegin(request, Snapshot: null, DreamOutcome.Cancelled);
        }

        var (observer, observed) = RequirePeers(peers, request);
        var collectionId = await EnsureCollectionAsync(db, workspaceId, observer, observed, now, ct);
        var collection = await LockCollectionAsync(db, collectionId, ct);
        if (!started)
        {
            DreamPayload.MarkStarted(payload, collection.NewExplicitCount, now);
            await WritePayloadAsync(db, item.Id, payload, ct);
        }

        var card = await ReadCardAsync(db, workspaceId, observer, observed, request, locked: false, ct);
        var lost = card is null ? [] : await LostEntriesAsync(db, workspaceId, collectionId, card, ct);
        await transaction.CommitAsync(ct);
        return new DreamBegin(
            request,
            new DreamSnapshot(
                DreamPayload.SnapshotNewExplicit(payload),
                collection.LastDreamAt,
                card,
                DreamPayload.PhasesDone(payload),
                DreamPayload.PartialReasons(payload))
            {
                CoversDeletion = DreamPayload.CoversDeletion(payload),
                CardEntriesLostEvidence = lost,
            },
            Ended: null);
    }

    public async Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(commit);
        var owned = Own(commit);
        var workspaceName = RequireDreamLease(lease);
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await RequireWorkspaceOfAsync(db, lease, workspaceName, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        var key = WorkUnitKeys.Dream(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);
        if (!string.Equals(key, lease.WorkUnitKey, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The request names '{key}', but the lease holds '{lease.WorkUnitKey}'.", nameof(request));
        }

        // A card refresh may enqueue its own successor, which needs the unit's application lock: every producer takes it
        // before the unit's item rows, so this transaction does too.
        var targets = await ResolveConclusionsAsync(db, workspaceId, owned.Tombstones.Select(t => t.ConclusionId), ct);
        var (item, admitted) = await AdmitAndLockItemAsync(
            db, lease, workspaceId, workspaceName, [.. targets.Values.Select(row => row.Id)], ct,
            lockUnit: request.Type == DreamType.CardRefresh);
        if (!admitted)
        {
            await CompleteAsync(db, transaction, lease, item.Id, payload: null, DreamOutcomes.ResourceDeleted, now, ct);
            return new DreamCommitResult(false, 0, 0, 0, Discarded: true, Card: null, DreamOutcome.Deleted);
        }

        var payload = SqlJson.FromStorage(item.Payload);
        if (ScopeRecord.IsObserverName(DreamPayload.RequestOf(workspaceName, payload).ObserverName))
        {
            await CompleteAsync(db, transaction, lease, item.Id, payload: null, DreamOutcomes.CancelledScope, now, ct);
            return new DreamCommitResult(false, 0, 0, 0, Discarded: true, Card: null, DreamOutcome.Cancelled);
        }

        var (observer, observed) = RequirePeers(await FindPeersAsync(db, workspaceId, request, ct), request);
        var collectionId = await EnsureCollectionAsync(db, workspaceId, observer, observed, now, ct);
        var collection = await LockCollectionAsync(db, collectionId, ct);
        if (owned.Complete && request.Type == DreamType.Omni)
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE dbo.Collections SET NewExplicitCount = @count, LastDreamAt = @now WHERE Id = @id",
                [
                    SqlParameters.Int("@count", Math.Max(0, collection.NewExplicitCount - DreamPayload.SnapshotNewExplicit(payload))),
                    SqlParameters.Time("@now", now),
                    SqlParameters.Long("@id", collectionId),
                ],
                ct);
        }

        var evidence = await LockEvidenceAsync(db, workspaceId, collectionId, owned, ct);
        var run = new SqlDreamRunWriter(db, workspaceId, collectionId, item.Id, request, payload);
        var (tombstoned, droppedTombstones, applied) = await TombstoneAsync(db, workspaceId, collectionId, owned, evidence, run, now, ct);
        var (created, droppedRows) = await CreateAsync(db, workspaceId, collectionId, request, owned.Created, run, now, ct);
        var dropped = droppedTombstones + droppedRows;

        // A superseded source is not a lost one: the card's ids follow the replacement.
        var superseded = applied.ToDictionary(t => t.ConclusionId, t => t.ReplacedById, StringComparer.Ordinal);
        var reasons = DreamPayload.PartialReasons(payload).Concat(owned.PartialReasons).ToList();
        var cardConflict = false;
        // The card is written whole or not at all: an entry's source that is gone by now would stay on the card. Read after
        // the tombstones and their cascade, under the locks taken before them.
        var cardSourceGone = owned.CardEntries is not null && !await AreLiveAsync(db, collectionId, evidence, owned.CardSourceIds, ct);
        var covers = request.Type == DreamType.CardRefresh && DreamPayload.CoversDeletion(payload);
        var cardWritten = false;
        PeerCardRecord? cardBefore = null;
        if (!cardSourceGone && owned.CardEntries is { } entries)
        {
            cardWritten = await TrySetCardAsync(
                db, workspaceId, observer, observed, request, entries, owned.ExpectedCardUpdatedAt, now,
                current =>
                {
                    cardBefore = current;
                    return MergeSourcesAsync(db, workspaceId, collectionId, current, entries, owned.CardEntrySources, superseded, covers, ct);
                },
                ct);
            if (!cardWritten)
            {
                cardConflict = true;
                reasons.Add(DreamPartialReason.CardConflict);
            }
        }

        if (!cardWritten && superseded.Count > 0)
        {
            cardBefore = await SupersedeCardSourcesAsync(db, workspaceId, observer, observed, request, superseded, ct);
        }

        if (dropped > 0 || cardSourceGone)
        {
            reasons.Add(DreamPartialReason.InvalidReference);
        }

        var requeues = DreamPayload.ConflictRequeues(payload);
        var cleared = false;
        if (owned.Complete && covers)
        {
            // Refused its card write, the refresh gets another try. Ending any other way, it must leave no entry resting on
            // deleted evidence.
            if ((cardConflict || cardSourceGone) && requeues < DreamCommit.MaxCardConflictRequeues)
            {
                await EnqueueDeletionRefreshAsync(db, workspaceId, request, requeues + 1, now, ct);
            }
            else if (await DropLostEntriesAsync(db, workspaceId, collectionId, observer, observed, request, now, ct) > 0)
            {
                cleared = true;
                reasons.Add(DreamPartialReason.CardCleared);
            }
        }

        DreamPayload.RecordProgress(payload, owned.Phase, reasons);

        var card = await ReadCardAsync(db, workspaceId, observer, observed, request, locked: false, ct);
        if (card is not null && (cardWritten || cardBefore is not null || cleared))
        {
            await run.RecordCardAsync(cardBefore, card, keepsNoText: covers || owned.RestorableUntil(now) is null, ct);
        }

        if (covers)
        {
            // An entry without recorded sources may have put the deleted text into a copy taken since the deletion.
            await SqlDreamHistory.ForgetCardsAsync(db, workspaceId, [collectionId], ct);
        }

        DreamOutcome? terminal = null;
        if (owned.Complete)
        {
            var persisted = DreamPayload.PartialReasons(payload);
            var outcome = persisted.Count == 0 ? DreamOutcome.Succeeded : DreamOutcome.PartiallySucceeded;
            await run.CompleteAsync(outcome, now, ct);
            await CompleteAsync(db, transaction, lease, item.Id, payload, DreamOutcomes.PartialError(persisted), now, ct);
            terminal = outcome;
        }
        else
        {
            await WritePayloadAsync(db, item.Id, payload, ct);
            await transaction.CommitAsync(ct);
        }

        return new DreamCommitResult(cardConflict, created, tombstoned, dropped, Discarded: false, card, terminal)
        {
            Applied = applied,
            CardCleared = cleared,
        };
    }

    public async Task<DreamCancelResult> CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        var error = reason switch
        {
            DreamCancelReason.Disabled => DreamOutcomes.CancelledDisabled,
            DreamCancelReason.ScopeCollection => DreamOutcomes.CancelledScope,
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown cancel reason."),
        };
        var workspaceName = RequireDreamLease(lease);
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await RequireWorkspaceOfAsync(db, lease, workspaceName, ct);
        await SqlWorkQueue.RequireHeldAsync(db, lease, ct);
        // Settling a card refresh may enqueue its successor (see CommitAsync); a dream's type never changes.
        var type = DreamPayload.RequestOf(workspaceName, lease.Items[0].Payload).Type;
        var (item, admitted) = await AdmitAndLockItemAsync(
            db, lease, workspaceId, workspaceName, [], ct, lockUnit: type == DreamType.CardRefresh);
        if (!admitted)
        {
            await CompleteAsync(db, transaction, lease, item.Id, payload: null, DreamOutcomes.ResourceDeleted, now, ct);
            return new DreamCancelResult(DreamOutcome.Deleted, CardCleared: false);
        }

        var payload = SqlJson.FromStorage(item.Payload);
        var cleared = DreamPayload.CoversDeletion(payload)
            && await SettleCardAsync(db, workspaceId, DreamPayload.RequestOf(workspaceName, payload), now, ct) > 0;
        await CompleteAsync(db, transaction, lease, item.Id, payload: null, error, now, ct);
        return new DreamCancelResult(DreamOutcome.Cancelled, cleared);
    }

    /// <remarks>
    /// One snapshot statement that seeks the dead-lettered items of the card refresh units. Dead letters are kept, so a settled
    /// one is read again by every call; there are few.
    /// </remarks>
    public async Task<IReadOnlyList<long>> ListDeadLetteredDeletionRefreshesAsync(int limit, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var db = await runtime.OpenAsync(ct);
        return await db.Database
            .SqlQueryRaw<long>(
                """
                SELECT TOP (@limit) i.Id AS [Value]
                FROM dbo.WorkItems AS i
                JOIN dbo.Workspaces AS w ON w.Id = i.WorkspaceId
                WHERE i.Status = 3 AND i.WorkUnitKey LIKE N'dream:card[_]refresh:%' AND w.LifecycleState <> @deleting
                  AND JSON_VALUE(i.Payload, '$.covers_deletion') IS NOT NULL AND JSON_VALUE(i.Payload, '$.card_settled') IS NULL
                ORDER BY i.Id
                """,
                SqlParameters.Int("@limit", limit),
                SqlParameters.Byte("@deleting", WriteAdmission.Deleting))
            .ToListAsync(ct);
    }

    /// <remarks>
    /// One transaction, retried on contention (<see cref="DeadlockRetry"/>), in the order of a refresh's commit: the workspace's
    /// S lock, the pair's support lock, the unit's application lock, the item, the card, the runs. No lease: a dead-lettered
    /// item has no holder, and its row lock makes two callers settle it once.
    /// </remarks>
    public async Task<DreamCardClearing?> SettleDeadLetteredDeletionRefreshAsync(long workItemId, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        return await DeadlockRetry.RunAsync(attempt => SettleDeadLetterOnceAsync(workItemId, attempt), ct);
    }

    public async Task<int> PruneRunsAsync(TimeSpan retention, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
        return await SqlDreamHistory.PruneRunsAsync(runtime, Clamp.Subtract(runtime.Clock.GetUtcNow(), retention), ct);
    }

    private async Task<DreamCardClearing?> SettleDeadLetterOnceAsync(long workItemId, CancellationToken ct)
    {
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (await ReadDeadLetterAsync(db, workItemId, locked: false, ct) is not { } seen
            || !await WriteAdmission.AdmitWorkerAsync(db, seen.WorkspaceName, [], [], ct))
        {
            return null;
        }

        var request = DreamPayload.RequestOf(seen.WorkspaceName, SqlJson.FromStorage(seen.Payload));
        await LockPairSupportAsync(db, seen.WorkspaceId, request, [], ct);
        await DreamEnqueue.LockAsync(db, seen.WorkUnitKey, ct);
        if (await ReadDeadLetterAsync(db, workItemId, locked: true, ct) is not { } item)
        {
            return null;
        }

        var payload = SqlJson.FromStorage(item.Payload);
        if (!DreamPayload.CoversDeletion(payload) || DreamPayload.IsSettled(payload))
        {
            return null;
        }

        var dropped = await SettleCardAsync(db, item.WorkspaceId, request, now, ct);
        DreamPayload.MarkSettled(payload);
        await WritePayloadAsync(db, item.Id, payload, ct);
        await transaction.CommitAsync(ct);
        return dropped == 0
            ? null
            : new DreamCardClearing(item.Id, item.WorkspaceName, request.ObserverName, request.ObservedName, dropped);
    }

    private static async Task<DeadLetterRow?> ReadDeadLetterAsync(NachosDbContext db, long workItemId, bool locked, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<DeadLetterRow>(
                string.Concat(
                    "SELECT i.Id, i.WorkspaceId, w.Name AS WorkspaceName, i.WorkUnitKey, i.Payload FROM dbo.WorkItems AS i",
                    locked ? " WITH (UPDLOCK, ROWLOCK, INDEX(PK_WorkItems), FORCESEEK)" : string.Empty,
                    " JOIN dbo.Workspaces AS w ON w.Id = i.WorkspaceId WHERE i.Id = @id AND i.Status = 3 AND i.TaskType = @dream"),
                SqlParameters.Long("@id", workItemId),
                SqlParameters.Byte("@dream", (byte)WorkTaskType.Dream))
            .ToListAsync(ct))
        .SingleOrDefault();

    public async Task<Page<DreamRunRecord>> ListRunsAsync(
        string workspaceName, string observerName, string observedName, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(page);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var collectionId = await FindPeerIdAsync(db, workspaceId, observerName, ct) is { } observer
            && await FindPeerIdAsync(db, workspaceId, observedName, ct) is { } observed
                ? await FindCollectionIdAsync(db, workspaceId, observer, observed, ct)
                : null;
        return collectionId is { } id
            ? await SqlDreamRunReader.ListAsync(db, workspaceId, workspaceName, id, page, ct)
            : new Page<DreamRunRecord>([], 0, page.Page, page.Size, 0);
    }

    public async Task<DreamRunDetail?> GetRunAsync(string workspaceName, string runId, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(runId);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        return await SqlDreamRunReader.FindAsync(db, workspaceId, workspaceName, runId, ct);
    }

    private async Task<DreamScheduleResult> ScheduleOnceAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct)
    {
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, request.WorkspaceName, ct);
        long? sessionId = null;
        if (request.SessionName is { } sessionName)
        {
            sessionId = (await WriteAdmission.AdmitSessionsAsync(db, request.WorkspaceName, workspaceId, [sessionName], ct))[sessionName];
        }

        _ = await FindPeerIdAsync(db, workspaceId, request.ObserverName, ct) ?? throw Lookups.PeerNotFound(request.WorkspaceName, request.ObserverName);
        _ = await FindPeerIdAsync(db, workspaceId, request.ObservedName, ct) ?? throw Lookups.PeerNotFound(request.WorkspaceName, request.ObservedName);
        var result = await DreamEnqueue.ScheduleAdmittedAsync(db, workspaceId, request, sessionId, availableAt, now, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    /// <summary>The workspace of a dream lease.</summary>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    private static string RequireDreamLease(WorkLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return lease.Items is [{ TaskType: WorkTaskType.Dream, WorkspaceName: { } workspaceName }]
            ? workspaceName
            : throw new ArgumentException($"The lease on '{lease.WorkUnitKey}' does not hold exactly one dream item.", nameof(lease));
    }

    /// <exception cref="LeaseLostException">The workspace is gone, and with it the lease's item.</exception>
    private static async Task<long> RequireWorkspaceOfAsync(NachosDbContext db, WorkLease lease, string workspaceName, CancellationToken ct) =>
        await Lookups.FindWorkspaceIdAsync(db, workspaceName, ct) ?? throw new LeaseLostException(lease.WorkUnitKey);

    /// <summary>
    /// The deletion barrier, the pair's support lock, then the lease's item under its update lock. The barrier names the
    /// item's scoped session, read first from the snapshot; a promotion can still clear that scope before the item's lock is
    /// granted (never set it), in which case the barrier is re-taken for the workspace alone. False when the dream runs under
    /// a resource being deleted or gone: its workspace or its scoped session (D30).
    /// </summary>
    /// <remarks>
    /// Whatever the admission (a cleared scope can admit it after the item's lock), the pair's collection is found by snapshot
    /// reads (a dream item's pair never changes) and its support lock taken, with those a commit deleting
    /// <paramref name="targetIds"/> needs (<see cref="SqlDreamHistory.LockCommitAsync"/>), before the
    /// item: a direct tombstone or a session's purge holds that lock while it waits on a card refresh's item it enqueues
    /// onto, so a transition holding its item must never wait for it. A collection that does not exist yet has no
    /// conclusions to tombstone, so no lock is taken; one created concurrently can at worst close a transient cycle (1205).
    /// </remarks>
    /// <exception cref="LeaseLostException">The lease's item no longer exists (its session was purged).</exception>
    /// <exception cref="DreamEnqueueContentionException">The support lock timed out or was a deadlock victim (transient).</exception>
    private static async Task<(ItemRow Item, bool Admitted)> AdmitAndLockItemAsync(
        NachosDbContext db,
        WorkLease lease,
        long workspaceId,
        string workspaceName,
        IReadOnlyCollection<long> targetIds,
        CancellationToken ct,
        bool lockUnit = false)
    {
        var seen = await ReadItemAsync(db, lease, locked: false, ct);
        var admitted = await WriteAdmission.AdmitWorkerAsync(db, workspaceName, SessionsOf(seen), [], ct);
        await LockPairSupportAsync(db, workspaceId, DreamPayload.RequestOf(workspaceName, SqlJson.FromStorage(seen.Payload)), targetIds, ct);
        if (lockUnit)
        {
            await DreamEnqueue.LockAsync(db, lease.WorkUnitKey, ct);
        }

        var item = await ReadItemAsync(db, lease, locked: true, ct);
        if (item.SessionId != seen.SessionId)
        {
            admitted = await WriteAdmission.AdmitWorkerAsync(db, workspaceName, SessionsOf(item), [], ct);
        }

        return (item, admitted);

        static string[] SessionsOf(ItemRow row) => row.SessionId is null ? [] : [row.SessionName ?? string.Empty];
    }

    private static async Task LockPairSupportAsync(
        NachosDbContext db, long workspaceId, DreamRequest request, IReadOnlyCollection<long> targetIds, CancellationToken ct)
    {
        if (await FindPeersAsync(db, workspaceId, request, ct) is ({ } observer, { } observed)
            && await FindCollectionIdAsync(db, workspaceId, observer, observed, ct) is { } collectionId)
        {
            await SqlDreamHistory.LockCommitAsync(db, workspaceId, collectionId, targetIds, ct);
        }
    }

    /// <summary>
    /// The lease's open item. Locked, it is read by its clustered key alone, as a claim locks the unit's first open row and a
    /// producer the unit's rows in ascending id (D26, spec §13.1): this transaction then holds no unit-index key while it
    /// waits on the row, so it never closes a cycle with a producer or claim that holds the row and wants such a key.
    /// </summary>
    /// <exception cref="LeaseLostException">The lease's item no longer exists.</exception>
    private static async Task<ItemRow> ReadItemAsync(NachosDbContext db, WorkLease lease, bool locked, CancellationToken ct)
    {
        var sql = string.Concat(
            "SELECT i.Id, i.Payload, i.SessionId, s.Name AS SessionName FROM dbo.WorkItems AS i",
            locked ? " WITH (UPDLOCK, ROWLOCK, INDEX(PK_WorkItems), FORCESEEK)" : string.Empty,
            """
             LEFT JOIN dbo.Sessions AS s ON s.Id = i.SessionId
            WHERE i.Id = @id AND i.Status IN (0, 1) AND i.TaskType = @dream
              AND i.WorkUnitKey = @key AND DATALENGTH(i.WorkUnitKey) = DATALENGTH(@key)
            """);
        var rows = await db.Database
            .SqlQueryRaw<ItemRow>(
                sql,
                SqlParameters.Long("@id", lease.Items[0].Id),
                SqlParameters.Byte("@dream", (byte)WorkTaskType.Dream),
                SqlParameters.Text("@key", lease.WorkUnitKey))
            .ToListAsync(ct);
        return rows.SingleOrDefault() ?? throw new LeaseLostException(lease.WorkUnitKey);
    }

    /// <summary>
    /// The gate an unstarted idle item fails now (D21, D34), or null: the activity gate (activity since the item was enqueued,
    /// within the idle window, or a pending derivation) outranks the count and interval gates. The collection, if any, is
    /// read under its update lock.
    /// </summary>
    private static async Task<string?> FailedGateAsync(
        NachosDbContext db,
        long workspaceId,
        (long? Observer, long? Observed) peers,
        DreamRequest request,
        JsonObject payload,
        DreamGateThresholds thresholds,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var collection = peers is ({ } observer, { } observed)
            ? await FindCollectionIdAsync(db, workspaceId, observer, observed, ct) is { } id ? await LockCollectionAsync(db, id, ct) : null
            : null;
        if (collection?.LastActivityAt is { } activity
            && (now - activity < thresholds.Idle || activity > DreamPayload.EnqueuedAt(payload)))
        {
            return DreamOutcomes.CancelledNewActivity;
        }

        if (await HasPendingDerivationAsync(db, workspaceId, request, ct))
        {
            return DreamOutcomes.CancelledNewActivity;
        }

        var lastFailed = await LastFailedOmniAtAsync(db, request, ct);
        var lastAttempt = collection?.LastDreamAt is { } dreamt && (lastFailed is null || dreamt > lastFailed) ? dreamt : lastFailed;
        return (collection?.NewExplicitCount ?? 0) < thresholds.MinNewExplicit || (lastAttempt is { } last && now - last < thresholds.MinInterval)
            ? DreamOutcomes.CancelledNotDue
            : null;
    }

    private static async Task<bool> HasPendingDerivationAsync(NachosDbContext db, long workspaceId, DreamRequest request, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<int>(
                """
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM dbo.WorkItems AS r
                    JOIN dbo.Messages AS m ON m.Id = r.MessageId
                    JOIN dbo.Peers AS p ON p.Id = m.PeerId
                    WHERE r.WorkspaceId = @workspace AND r.TaskType = @representation AND r.Status IN (0, 1)
                      AND p.Name = @observed AND DATALENGTH(p.Name) = DATALENGTH(@observed)
                      AND EXISTS (SELECT 1 FROM OPENJSON(r.Payload, '$.observers') AS v
                                  WHERE v.[value] COLLATE Latin1_General_100_BIN2 = @observer AND DATALENGTH(v.[value]) = DATALENGTH(@observer)))
                THEN 1 ELSE 0 END AS [Value]
                """,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Byte("@representation", (byte)WorkTaskType.Representation),
                SqlParameters.Text("@observer", request.ObserverName),
                SqlParameters.Text("@observed", request.ObservedName))
            .ToListAsync(ct))
        .Single() == 1;

    /// <summary>When the pair's latest omni item was dead-lettered (D34), or null.</summary>
    private static async Task<DateTimeOffset?> LastFailedOmniAtAsync(NachosDbContext db, DreamRequest request, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<DateTimeOffset?>(
                "SELECT MAX(CompletedAt) AS [Value] FROM dbo.WorkItems WHERE Status = 3 AND WorkUnitKey = @key AND DATALENGTH(WorkUnitKey) = DATALENGTH(@key)",
                SqlParameters.Text("@key", WorkUnitKeys.Dream(DreamType.Omni, request.WorkspaceName, request.ObserverName, request.ObservedName)))
            .ToListAsync(ct))
        .SingleOrDefault();

    /// <summary>
    /// Cleans up after a refresh that covered a deletion and never ran to its end: <see cref="DropLostEntriesAsync"/>, and the
    /// pair's runs lose their card copies. Returns how many entries were removed. The caller holds the pair's support lock and
    /// the unit's application lock.
    /// </summary>
    private static async Task<int> SettleCardAsync(
        NachosDbContext db, long workspaceId, DreamRequest request, DateTimeOffset now, CancellationToken ct)
    {
        // Without a collection the pair has no conclusion a card entry could have rested on, and no run.
        if (await FindPeersAsync(db, workspaceId, request, ct) is not ({ } observer, { } observed)
            || await FindCollectionIdAsync(db, workspaceId, observer, observed, ct) is not { } collectionId)
        {
            return 0;
        }

        var dropped = await DropLostEntriesAsync(db, workspaceId, collectionId, observer, observed, request, now, ct);
        await SqlDreamHistory.ForgetCardsAsync(db, workspaceId, [collectionId], ct);
        return dropped;
    }

    /// <summary>
    /// Removes the card's entries, read under the card's lock, that rest on a conclusion no longer live, keeps the others, and
    /// when there were any queues one fresh refresh. With none lost nothing is queued, so this cannot repeat by itself.
    /// </summary>
    /// <returns>How many entries were removed.</returns>
    private static async Task<int> DropLostEntriesAsync(
        NachosDbContext db,
        long workspaceId,
        long collectionId,
        long observer,
        long observed,
        DreamRequest request,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (await ReadCardAsync(db, workspaceId, observer, observed, request, locked: true, ct) is not { } card
            || await LostEntriesAsync(db, workspaceId, collectionId, card, ct) is not { Count: > 0 } lost)
        {
            return 0;
        }

        string[] kept = [.. card.Entries.Except(lost, StringComparer.Ordinal)];
        await TrySetCardAsync(
            db, workspaceId, observer, observed, request, kept, card.UpdatedAt, now,
            current => Task.FromResult(CardProvenance.Retain(card.Entries, card.EntrySources, kept)),
            ct);
        await EnqueueDeletionRefreshAsync(db, workspaceId, request, conflictRequeues: 0, now, ct);
        return lost.Count;
    }

    private static Task EnqueueDeletionRefreshAsync(
        NachosDbContext db, long workspaceId, DreamRequest request, int conflictRequeues, DateTimeOffset now, CancellationToken ct) =>
        DreamEnqueue.EnqueueSuccessorAsync(
            db,
            workspaceId,
            new DreamRequest(
                request.WorkspaceName, DreamType.CardRefresh, request.ObserverName, request.ObservedName,
                Rebuild: false, SessionName: null, DreamTrigger.Deletion),
            conflictRequeues,
            now + DreamDefaults.DeletionRefreshDelay,
            now,
            ct);

    /// <summary>
    /// Resolves every conclusion the commit deletes or rests a deletion or the card on, and update-locks those of the pair's
    /// collection in one pass in <c>Id</c> order, before anything is tombstoned.
    /// </summary>
    private static async Task<Dictionary<string, ConclusionRow>> LockEvidenceAsync(
        NachosDbContext db, long workspaceId, long collectionId, OwnedCommit commit, CancellationToken ct)
    {
        var rows = await ResolveConclusionsAsync(
            db,
            workspaceId,
            commit.Tombstones.SelectMany(t => new[] { t.ConclusionId, t.ReplacedById })
                .Concat(commit.CardEntries is null ? [] : commit.CardSourceIds),
            ct);
        await LockLiveSourcesAsync(db, collectionId, rows.Values.Where(row => row.CollectionId == collectionId).Select(row => row.Id), ct);
        return rows;
    }

    /// <summary>True when every id is a live conclusion of the pair's collection now.</summary>
    private static async Task<bool> AreLiveAsync(
        NachosDbContext db, long collectionId, Dictionary<string, ConclusionRow> evidence, string[] publicIds, CancellationToken ct)
    {
        var ids = publicIds.Where(evidence.ContainsKey).Select(id => evidence[id]).Where(row => row.CollectionId == collectionId)
            .Select(row => row.Id).ToList();
        return ids.Count == publicIds.Length && (await LockLiveSourcesAsync(db, collectionId, ids, ct)).Count == ids.Count;
    }

    /// <summary>Tombstones the targets that are live in the collection and still have the text judged.</summary>
    internal const string TombstoneSql = """
        UPDATE c SET DeletedAt = @now
        OUTPUT inserted.Id AS [Value]
        FROM dbo.Conclusions AS c WITH (FORCESEEK)
        JOIN OPENJSON(@targets) WITH (Id bigint, Hash char(64)) AS j ON c.Id = j.Id
        WHERE c.CollectionId = @collection AND c.DeletedAt IS NULL AND c.ContentHash = CONVERT(binary(32), j.Hash, 2)
        """;

    /// <summary>Marks the tombstones of <see cref="TombstoneSql"/> with the run.</summary>
    internal const string MarkSql = """
        UPDATE c SET DreamDeletedRunId = @run, DreamReplacedById = j.ReplacedById, DreamDeleteCause = j.Cause
        FROM dbo.Conclusions AS c WITH (FORCESEEK)
        JOIN OPENJSON(@marks) WITH (Id bigint, ReplacedById bigint, Cause tinyint) AS j ON c.Id = j.Id
        """;

    /// <summary>
    /// Tombstones the requested conclusions that are live in the pair's collection and whose replacement still is (in
    /// <c>Id</c> order), then runs the support cascade; returns the rows tombstoned in all and how many deletions were dropped:
    /// a target that names no conclusion of the collection or whose content changed since it was staged, or a replacement that is gone or is itself being deleted, so a
    /// target and its replacement are never both lost. A target already tombstoned is neither. Every row tombstoned is marked
    /// with the dream run and kept restorable where that is allowed (<see cref="SqlDreamHistory.KeepAsync"/>).
    /// </summary>
    private static async Task<(int Tombstoned, int Dropped, DreamAppliedTombstone[] Applied)> TombstoneAsync(
        NachosDbContext db,
        long workspaceId,
        long collectionId,
        OwnedCommit commit,
        Dictionary<string, ConclusionRow> evidence,
        SqlDreamRunWriter run,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var tombstones = commit.Tombstones;
        if (tombstones.Length == 0)
        {
            return (0, 0, []);
        }

        var live = await LockLiveSourcesAsync(
            db, collectionId, evidence.Values.Where(row => row.CollectionId == collectionId).Select(row => row.Id), ct);
        var deleting = tombstones.Select(t => t.ConclusionId).ToHashSet(StringComparer.Ordinal);
        var dropped = 0;
        var targets = new List<TargetContent>();
        var requested = new Dictionary<long, (DreamAppliedTombstone Applied, DeletionMark Mark)>();
        foreach (var tombstone in tombstones)
        {
            var (id, replacedBy, expected) = tombstone;
            if (!evidence.TryGetValue(id, out var target) || target.CollectionId != collectionId)
            {
                dropped++;
            }
            else if (!live.Contains(target.Id))
            {
                continue;
            }
            else if (deleting.Contains(replacedBy)
                || !evidence.TryGetValue(replacedBy, out var replacement) || !live.Contains(replacement.Id))
            {
                dropped++;
            }
            else
            {
                targets.Add(new TargetContent(target.Id, Convert.ToHexString(ContentHash.Of(expected))));
                requested.TryAdd(
                    target.Id,
                    (new DreamAppliedTombstone(id, replacedBy), new DeletionMark(target.Id, replacement.Id, (byte?)tombstone.Reason)));
            }
        }

        if (targets.Count == 0)
        {
            return (0, dropped, []);
        }

        targets.Sort((left, right) => left.Id.CompareTo(right.Id));
        // A target whose text changed since the deletion was staged says something the dream never judged, so its hash must
        // still match.
        var tombstoned = await db.Database
            .SqlQueryRaw<long>(
                TombstoneSql,
                SqlParameters.Time("@now", now),
                SqlParameters.LongText("@targets", JsonSerializer.Serialize(targets)),
                SqlParameters.Long("@collection", collectionId))
            .ToListAsync(ct);
        // Every target was live and locked above, so one the update passed over has changed text.
        dropped += targets.Count - tombstoned.Count;
        if (tombstoned.Count == 0)
        {
            return (0, dropped, []);
        }

        // Marked by a second statement: only the rows the update took show that the commit changes anything, and a run is
        // recorded for nothing less.
        var runId = await run.IdAsync(ct);
        await db.Database.ExecuteSqlRawAsync(
            MarkSql,
            [
                SqlParameters.Long("@run", runId),
                SqlParameters.LongText("@marks", JsonSerializer.Serialize(tombstoned.Order().Select(row => requested[row].Mark))),
            ],
            ct);
        var applied = tombstoned.Select(row => requested[row].Applied).ToArray();
        long[] gone = [.. tombstoned, .. await ConclusionSupportCascade.RunAsync(db, workspaceId, tombstoned, now, ct, runId)];
        await SqlDreamHistory.KeepAsync(db, workspaceId, gone, commit.RestorableUntil(now), now, ct);
        return (gone.Length, dropped, applied);
    }

    /// <summary>
    /// Inserts the created conclusions that still have the support they claim (D27), re-resolved now against sources
    /// update-locked live in the pair's collection, so a concurrent purge cannot tombstone a source under a row this commit
    /// inserts; rows already live with the same content, level and sources (or earlier in the batch) are skipped. Returns
    /// how many were inserted and how many dropped as unsupported.
    /// </summary>
    private static async Task<(int Created, int Dropped)> CreateAsync(
        NachosDbContext db,
        long workspaceId,
        long collectionId,
        DreamRequest request,
        List<OwnedConclusion> rows,
        SqlDreamRunWriter run,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return (0, 0);
        }

        var sources = await ResolveConclusionsAsync(db, workspaceId, rows.SelectMany(row => row.SourceIds), ct);

        // A source of another collection can never support the row (a conclusion's collection is fixed), so it is not locked.
        var live = await LockLiveSourcesAsync(
            db, collectionId, sources.Values.Where(source => source.CollectionId == collectionId).Select(source => source.Id), ct);
        var seen = new HashSet<(string Content, ConclusionLevel Level, string Sources)>();
        var (created, dropped) = (0, 0);
        foreach (var row in rows)
        {
            if (!string.Equals(row.Source.ObserverName, request.ObserverName, StringComparison.Ordinal)
                || !string.Equals(row.Source.ObservedName, request.ObservedName, StringComparison.Ordinal)
                || row.SourceIds.Length < (row.Source.Level == ConclusionLevel.Inductive ? 2 : 1)
                || !row.SourceIds.All(id => sources.TryGetValue(id, out var source) && live.Contains(source.Id)))
            {
                dropped++;
                continue;
            }

            var key = DedupeKey(row.Source.Content, row.Source.Level, row.SourceIds);
            if (!seen.Add(key) || await HasLiveTwinAsync(db, collectionId, row, key.Sources, ct))
            {
                continue;
            }

            await InsertAsync(db, workspaceId, collectionId, row, [.. row.SourceIds.Select(id => sources[id].Id)], await run.IdAsync(ct), now, ct);
            created++;
        }

        return (created, dropped);
    }

    /// <summary>Locks the given conclusions.</summary>
    internal const string LockSourcesSql = """
        SELECT c.Id, c.CollectionId, CAST(CASE WHEN c.DeletedAt IS NULL THEN 1 ELSE 0 END AS bit) AS IsLive
        FROM OPENJSON(@ids) WITH (Id bigint '$') AS j
        JOIN dbo.Conclusions AS c WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON c.Id = j.Id
        """;

    /// <summary>
    /// The ids of <paramref name="ids"/> live in the collection, read under their update locks in <c>Id</c> order. Every id
    /// given is locked, so the caller passes only ids it has resolved to this collection: another collection's rows, which a
    /// concurrent dream of that collection may hold, are never touched.
    /// </summary>
    private static async Task<HashSet<long>> LockLiveSourcesAsync(NachosDbContext db, long collectionId, IEnumerable<long> ids, CancellationToken ct)
    {
        var sorted = ids.Distinct().Order().ToList();
        if (sorted.Count == 0)
        {
            return [];
        }

        var rows = await db.Database
            .SqlQueryRaw<LockedSourceRow>(
                LockSourcesSql,
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(sorted)))
            .ToListAsync(ct);
        return [.. rows.Where(row => row.IsLive && row.CollectionId == collectionId).Select(row => row.Id)];
    }

    /// <summary>The live conclusions with this content and level, with their sources.</summary>
    internal const string LiveTwinSql = """
        SELECT c.Id AS DerivedId, s.PublicId AS SourceId
        FROM dbo.Conclusions AS c
        LEFT JOIN dbo.ConclusionSources AS cs ON cs.DerivedId = c.Id
        LEFT JOIN dbo.Conclusions AS s ON s.Id = cs.SourceId
        WHERE c.CollectionId = @collection AND c.Level = @level AND c.ContentHash = @hash AND c.DeletedAt IS NULL
          AND c.Content = @content COLLATE Latin1_General_100_BIN2_UTF8
        """;

    /// <summary>True when a live conclusion of the collection has the row's content, level and source set (exact, by hash first).</summary>
    private static async Task<bool> HasLiveTwinAsync(
        NachosDbContext db, long collectionId, OwnedConclusion row, string sourcesKey, CancellationToken ct)
    {
        var links = await db.Database
            .SqlQueryRaw<TwinRow>(
                LiveTwinSql,
                SqlParameters.Long("@collection", collectionId),
                SqlParameters.Byte("@level", (byte)row.Source.Level),
                SqlParameters.Binary("@hash", ContentHash.Of(row.Source.Content)),
                SqlParameters.LongText("@content", row.Source.Content))
            .ToListAsync(ct);
        return links
            .GroupBy(link => link.DerivedId)
            .Any(twin => string.Equals(
                DedupeKey(row.Source.Content, row.Source.Level, twin.Select(link => link.SourceId).OfType<string>()).Sources,
                sourcesKey,
                StringComparison.Ordinal));
    }

    /// <summary>Inserts one dream conclusion (no session, derived once; pending unless an embedding is given) and its sources.</summary>
    private static async Task InsertAsync(
        NachosDbContext db,
        long workspaceId,
        long collectionId,
        OwnedConclusion row,
        long[] sourceIds,
        long runId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var parameters = new List<SqlParameter>
        {
            SqlParameters.Long("@workspace", workspaceId),
            SqlParameters.Text("@publicId", PublicId.New()),
            SqlParameters.Long("@collection", collectionId),
            SqlParameters.Byte("@level", (byte)row.Source.Level),
            SqlParameters.LongText("@content", row.Source.Content),
            SqlParameters.Binary("@hash", ContentHash.Of(row.Source.Content)),
            SqlParameters.Byte("@state", row.Embedding is null ? (byte)0 : (byte)1),
            SqlParameters.LongText("@metadata", row.InternalMetadata),
            SqlParameters.Time("@now", now),
            SqlParameters.Long("@run", runId),
        };
        if (row.Embedding is { } vector)
        {
            parameters.Add(SqlParameters.Vector("@embedding", vector));
        }

        var sql = row.Embedding is null
            ? """
              INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, EmbeddingState, InternalMetadata, CreatedAt, DreamCreatedRunId)
              OUTPUT inserted.Id AS [Value]
              VALUES (@workspace, @publicId, @collection, NULL, @level, @content, @hash, @state, @metadata, @now, @run)
              """
            : """
              INSERT dbo.Conclusions (WorkspaceId, PublicId, CollectionId, SessionId, Level, Content, ContentHash, Embedding, EmbeddingState, InternalMetadata, CreatedAt, DreamCreatedRunId)
              OUTPUT inserted.Id AS [Value]
              VALUES (@workspace, @publicId, @collection, NULL, @level, @content, @hash, @embedding, @state, @metadata, @now, @run)
              """;
        var id = (await db.Database.SqlQueryRaw<long>(sql, [.. parameters]).ToListAsync(ct)).Single();
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT dbo.ConclusionSources (DerivedId, Position, SourceId)
            SELECT @derived, CAST([key] AS int), CAST([value] AS bigint) FROM OPENJSON(@sources)
            """,
            [SqlParameters.Long("@derived", id), SqlParameters.LongText("@sources", JsonSerializer.Serialize(sourceIds))],
            ct);
    }

    /// <summary>
    /// Writes the dream's card when the stored card is still the one the dream read (compare-and-set on <c>UpdatedAt</c>,
    /// under the card row's update lock); false on a conflict, including a first card another writer inserted meanwhile.
    /// </summary>
    private static async Task<bool> TrySetCardAsync(
        NachosDbContext db,
        long workspaceId,
        long observer,
        long observed,
        DreamRequest request,
        string[] entries,
        DateTimeOffset? expected,
        DateTimeOffset now,
        Func<PeerCardRecord?, Task<IReadOnlyDictionary<string, IReadOnlyList<string>>>> sourcesOf,
        CancellationToken ct)
    {
        var current = await ReadCardAsync(db, workspaceId, observer, observed, request, locked: true, ct);
        if (current?.UpdatedAt != expected)
        {
            return false;
        }

        object[] parameters =
        [
            SqlParameters.Long("@workspace", workspaceId),
            SqlParameters.Long("@observer", observer),
            SqlParameters.Long("@observed", observed),
            SqlParameters.LongText("@entries", JsonSerializer.Serialize(entries)),
            SqlPeerCardStore.SourcesParameter(await sourcesOf(current)),
            SqlParameters.Time("@now", PeerCardRecord.NextUpdatedAt(now, current?.UpdatedAt)),
            SqlParameters.Byte("@by", (byte)PeerCardAuthor.Dream),
        ];
        if (current is not null)
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE dbo.PeerCards SET Entries = @entries, EntrySources = @sources, UpdatedAt = @now, UpdatedBy = @by
                WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed
                """,
                parameters,
                ct);
            return true;
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT dbo.PeerCards (WorkspaceId, ObserverPeerId, ObservedPeerId, Entries, EntrySources, UpdatedAt, UpdatedBy)
                VALUES (@workspace, @observer, @observed, @entries, @sources, @now, @by)
                """,
                parameters,
                ct);
            return true;
        }
        catch (Exception ex) when (SqlErrors.IsUniqueViolation(ex))
        {
            return false;
        }
    }

    private static async Task<PeerCardRecord?> ReadCardAsync(
        NachosDbContext db, long workspaceId, long observer, long observed, DreamRequest request, bool locked, CancellationToken ct)
    {
        var row = (await db.Database
                .SqlQueryRaw<SqlPeerCardStore.CardRow>(
                    string.Concat(
                        "SELECT Entries, EntrySources, UpdatedAt, UpdatedBy FROM dbo.PeerCards",
                        locked ? " WITH (UPDLOCK, ROWLOCK)" : string.Empty,
                        " WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed"),
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Long("@observer", observer),
                    SqlParameters.Long("@observed", observed))
                .ToListAsync(ct))
            .SingleOrDefault();
        return row is null
            ? null
            : SqlPeerCardStore.ToRecord(row, request.WorkspaceName, request.ObserverName, request.ObservedName);
    }

    /// <summary>Those of the given public ids that are live in the collection.</summary>
    internal const string LiveIdsSql = """
        SELECT c.PublicId AS [Value] FROM dbo.Conclusions AS c
        JOIN OPENJSON(@ids) AS j ON c.PublicId = j.[value] COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(c.PublicId) = DATALENGTH(j.[value])
        WHERE c.WorkspaceId = @workspace AND c.CollectionId = @collection AND c.DeletedAt IS NULL
        """;

    /// <summary>The ids of <paramref name="publicIds"/> that name live conclusions of the collection.</summary>
    private static async Task<HashSet<string>> LiveIdsAsync(
        NachosDbContext db, long workspaceId, long collectionId, IEnumerable<string> publicIds, CancellationToken ct)
    {
        var distinct = publicIds.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var rows = await db.Database
            .SqlQueryRaw<string>(
                LiveIdsSql,
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(distinct)),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@collection", collectionId))
            .ToListAsync(ct);
        return rows.ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<IReadOnlyList<string>> LostEntriesAsync(
        NachosDbContext db, long workspaceId, long collectionId, PeerCardRecord card, CancellationToken ct)
    {
        var live = await LiveIdsAsync(db, workspaceId, collectionId, card.EntrySources.Values.SelectMany(ids => ids), ct);
        return CardProvenance.Lost(card.Entries, card.EntrySources, live.Contains);
    }

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> MergeSourcesAsync(
        NachosDbContext db,
        long workspaceId,
        long collectionId,
        PeerCardRecord? current,
        string[] entries,
        IReadOnlyDictionary<string, IReadOnlyList<string>> cited,
        Dictionary<string, string> superseded,
        bool replaces,
        CancellationToken ct)
    {
        var previous = CardProvenance.Supersede(current?.EntrySources ?? CardProvenance.None, superseded);
        var live = await LiveIdsAsync(db, workspaceId, collectionId, previous.Values.SelectMany(ids => ids), ct);
        return CardProvenance.Merge(
            current?.Entries ?? [], previous, entries, cited, ids => replaces && !ids.All(live.Contains));
    }

    /// <summary>
    /// Follows this commit's replacements in the ids of a card it does not write; the card is otherwise untouched. Returns
    /// the card as it was, or null when there was nothing to change.
    /// </summary>
    private static async Task<PeerCardRecord?> SupersedeCardSourcesAsync(
        NachosDbContext db,
        long workspaceId,
        long observer,
        long observed,
        DreamRequest request,
        Dictionary<string, string> superseded,
        CancellationToken ct)
    {
        var card = await ReadCardAsync(db, workspaceId, observer, observed, request, locked: true, ct);
        if (card is null || !card.EntrySources.Values.Any(ids => ids.Any(superseded.ContainsKey)))
        {
            return null;
        }

        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE dbo.PeerCards SET EntrySources = @sources
            WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed
            """,
            [
                SqlPeerCardStore.SourcesParameter(CardProvenance.Supersede(card.EntrySources, superseded)),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@observer", observer),
                SqlParameters.Long("@observed", observed),
            ],
            ct);
        return card;
    }

    /// <summary>
    /// Completes the lease's dream item with exactly <paramref name="error"/> (null clears an earlier attempt's) and, when
    /// given, its final <paramref name="payload"/>; frees the lease and commits.
    /// </summary>
    /// <exception cref="LeaseLostException">
    /// The row written is not the lease's claimed item (it is gone or closed), so the caller's transaction rolls back (the
    /// rule of <see cref="SqlWorkQueue.CompleteResultItemsAsync"/>).
    /// </exception>
    private static async Task CompleteAsync(
        NachosDbContext db,
        IDbContextTransaction transaction,
        WorkLease lease,
        long itemId,
        JsonObject? payload,
        string? error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var completed = await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE i SET Status = 2, CompletedAt = @now, Error = @error, Payload = COALESCE(@payload, i.Payload)
            FROM dbo.WorkItems AS i WITH (FORCESEEK)
            WHERE i.Id = @id AND i.Status IN (0, 1)
            """,
            [
                SqlParameters.Time("@now", now),
                new SqlParameter("@error", SqlDbType.NVarChar, MaxErrorLength) { Value = (object?)error ?? DBNull.Value },
                new SqlParameter("@payload", SqlDbType.NVarChar, -1) { Value = (object?)payload?.ToJsonString() ?? DBNull.Value },
                SqlParameters.Long("@id", itemId),
            ],
            ct);
        if (completed != lease.Items.Count)
        {
            throw new LeaseLostException(lease.WorkUnitKey);
        }

        await SqlWorkQueue.FreeLeaseAsync(db, lease, ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task WritePayloadAsync(NachosDbContext db, long itemId, JsonObject payload, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE i SET Payload = @payload FROM dbo.WorkItems AS i WITH (FORCESEEK) WHERE i.Id = @id",
            [SqlParameters.LongText("@payload", payload.ToJsonString()), SqlParameters.Long("@id", itemId)],
            ct);

    // The covering candidate index could satisfy this lookup without locking the clustered key used by collection writers.
    private static async Task<CollectionRow> LockCollectionAsync(NachosDbContext db, long collectionId, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<CollectionRow>(
                "SELECT NewExplicitCount, LastActivityAt, LastDreamAt FROM dbo.Collections WITH (UPDLOCK, ROWLOCK, INDEX(PK_Collections), FORCESEEK) WHERE Id = @id",
                SqlParameters.Long("@id", collectionId))
            .ToListAsync(ct))
        .Single();

    private static async Task<(long? Observer, long? Observed)> FindPeersAsync(
        NachosDbContext db, long workspaceId, DreamRequest request, CancellationToken ct) =>
        (await FindPeerIdAsync(db, workspaceId, request.ObserverName, ct), await FindPeerIdAsync(db, workspaceId, request.ObservedName, ct));

    /// <exception cref="NotFoundException">A peer of the pair does not exist.</exception>
    private static (long Observer, long Observed) RequirePeers((long? Observer, long? Observed) peers, DreamRequest request) =>
        (peers.Observer ?? throw Lookups.PeerNotFound(request.WorkspaceName, request.ObserverName),
         peers.Observed ?? throw Lookups.PeerNotFound(request.WorkspaceName, request.ObservedName));

    private static Task<long?> FindPeerIdAsync(NachosDbContext db, long workspaceId, string name, CancellationToken ct) =>
        db.Peers.Named(workspaceId, name).Select(p => (long?)p.Id).FirstOrDefaultAsync(ct);

    internal static async Task<long?> FindCollectionIdAsync(NachosDbContext db, long workspaceId, long observer, long observed, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<long>(
                "SELECT Id AS [Value] FROM dbo.Collections WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed",
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@observer", observer),
                SqlParameters.Long("@observed", observed))
            .ToListAsync(ct))
        .Cast<long?>()
        .SingleOrDefault();

    /// <summary>The pair's collection, created if missing (a unique violation means a concurrent writer created it).</summary>
    private static async Task<long> EnsureCollectionAsync(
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

    /// <summary>The conclusions of the given public ids, live or tombstoned.</summary>
    internal const string ResolveSql = """
        SELECT c.Id, c.PublicId, c.CollectionId FROM dbo.Conclusions AS c
        JOIN OPENJSON(@ids) AS j ON c.PublicId = j.[value] COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(c.PublicId) = DATALENGTH(j.[value])
        WHERE c.WorkspaceId = @workspace
        """;

    /// <summary>The workspace's conclusions (live or tombstoned) with these public ids, by public id.</summary>
    private static async Task<Dictionary<string, ConclusionRow>> ResolveConclusionsAsync(
        NachosDbContext db, long workspaceId, IEnumerable<string> publicIds, CancellationToken ct)
    {
        var distinct = publicIds.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
        {
            return new Dictionary<string, ConclusionRow>(StringComparer.Ordinal);
        }

        var rows = await db.Database
            .SqlQueryRaw<ConclusionRow>(
                ResolveSql,
                SqlParameters.LongText("@ids", JsonSerializer.Serialize(distinct)),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
        return rows.ToDictionary(row => row.PublicId, StringComparer.Ordinal);
    }

    private static (string Content, ConclusionLevel Level, string Sources) DedupeKey(
        string content, ConclusionLevel level, IEnumerable<string> sourceIds) =>
        (content, level, string.Join('\n', sourceIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

    /// <summary>Validated, storable copies of the commit's input; no round trip.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A created conclusion's level, or a partial reason, is not one a dream commits.</exception>
    private static OwnedCommit Own(DreamCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit.Created);
        ArgumentNullException.ThrowIfNull(commit.Tombstones);
        ArgumentNullException.ThrowIfNull(commit.PartialReasons);
        if (commit.Created.FirstOrDefault(c => c.Level is not (ConclusionLevel.Deductive or ConclusionLevel.Inductive or ConclusionLevel.Contradiction)) is { } misplaced)
        {
            throw new ArgumentOutOfRangeException(nameof(commit), misplaced.Level, "A dream creates only deductive, inductive or contradiction conclusions.");
        }

        foreach (var reason in commit.PartialReasons)
        {
            _ = DreamOutcomes.ReasonName(reason);
        }

        return new OwnedCommit(
            [
                .. commit.Created.Select(c => new OwnedConclusion(
                    c,
                    SqlJson.ToStorage(c.InternalMetadata, JsonField.InternalMetadata),
                    Vectors.RequireOptional(c.Embedding, nameof(commit)),
                    [.. c.SourceIds.Distinct(StringComparer.Ordinal)])),
            ],
            [.. commit.Tombstones.DistinctBy(t => t.ConclusionId, StringComparer.Ordinal)],
            commit.CardEntries is null ? null : [.. commit.CardEntries],
            commit.ExpectedCardUpdatedAt,
            commit.Phase,
            [.. commit.PartialReasons],
            commit.Complete,
            [.. commit.CardSourceIds.Distinct(StringComparer.Ordinal)],
            commit.CardEntrySources.ToDictionary(
                pair => pair.Key, pair => (IReadOnlyList<string>)[.. pair.Value], StringComparer.Ordinal),
            commit.RestorableUntil);
    }

    /// <summary>A validated created conclusion: its stored metadata JSON, its embedding and its distinct source ids.</summary>
    private sealed record OwnedConclusion(NewConclusion Source, string InternalMetadata, ReadOnlyMemory<float>? Embedding, string[] SourceIds);

    private sealed record OwnedCommit(
        List<OwnedConclusion> Created,
        DreamTombstone[] Tombstones,
        string[]? CardEntries,
        DateTimeOffset? ExpectedCardUpdatedAt,
        DreamPhase? Phase,
        DreamPartialReason[] PartialReasons,
        bool Complete,
        string[] CardSourceIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>> CardEntrySources,
        Func<DateTimeOffset, DateTimeOffset?> RestorableUntil);

    private sealed record DeadLetterRow(long Id, long WorkspaceId, string WorkspaceName, string WorkUnitKey, string Payload);

    private sealed record ItemRow(long Id, string Payload, long? SessionId, string? SessionName);

    private sealed record CollectionRow(int NewExplicitCount, DateTimeOffset? LastActivityAt, DateTimeOffset? LastDreamAt);

    private sealed record CandidateRow(
        long Id,
        long WorkspaceId,
        string WorkspaceName,
        string ObserverName,
        string ObservedName,
        int NewExplicitCount,
        DateTimeOffset? LastActivityAt,
        DateTimeOffset? LastDreamAt);

    private sealed record CandidateFactRow(int Position, DateTimeOffset? LastFailedOmniAt, bool HasPendingDerivation);

    private sealed record TargetContent(long Id, string Hash);

    private sealed record DeletionMark(long Id, long ReplacedById, byte? Cause);

    private sealed record ConclusionRow(long Id, string PublicId, long CollectionId);

    private sealed record LockedSourceRow(long Id, long CollectionId, bool IsLive);

    private sealed record TwinRow(long DerivedId, string? SourceId);
}
