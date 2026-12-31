using System.Globalization;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;

namespace Nachos.DataLayer.InMemory.Storage;

/// <summary>
/// The work items and leases of one store, across workspaces: a lock-guarded table with the SQL provider's lease and
/// fencing semantics (see <see cref="Abstractions.Stores.IWorkQueue"/>). Every member must be called under
/// <see cref="Gate"/>.
/// </summary>
/// <remarks>
/// A lease is held while its row exists with the caller's owner and token: completing, failing or releasing removes the row, and
/// a reclaim replaces it with a higher token. Expiry alone does not end a lease; it only lets another owner take it.
/// </remarks>
internal sealed class WorkQueueState
{
    private const int MaxErrorLength = 4000;

    private readonly List<QueuedItem> _items = [];
    private readonly Dictionary<string, HeldLease> _leases = new(StringComparer.Ordinal);
    private long _lastItemId;
    private long _lastFencingToken;

    public Lock Gate { get; } = new();

    /// <summary>Enqueues an item with the next <c>Id</c>, built by <paramref name="create"/>, and returns the id.</summary>
    public long Enqueue(Func<long, QueuedItem> create)
    {
        _items.Add(create(++_lastItemId));
        return _lastItemId;
    }

    /// <summary>The workspace's items, in <c>Id</c> order.</summary>
    public IEnumerable<QueuedItem> ItemsOf(string workspaceName) =>
        _items.Where(item => string.Equals(item.WorkspaceName, workspaceName, StringComparison.Ordinal));

    /// <summary>Removes the given items; leases that claimed them fail their next check only if fenced separately.</summary>
    public void Remove(IReadOnlySet<QueuedItem> items) => _items.RemoveAll(items.Contains);

    /// <exception cref="LeaseLostException">The lease is no longer held, or it did not claim <paramref name="itemId"/>.</exception>
    public void RequireHeldWith(WorkLease lease, long itemId)
    {
        RequireHeld(lease);
        if (!_leases[lease.WorkUnitKey].ItemIds.Contains(itemId))
        {
            throw new LeaseLostException(lease.WorkUnitKey);
        }
    }

    /// <summary>
    /// The deletion job's first step (spec §13.1) for everything <paramref name="inTarget"/> selects, except the unit
    /// <paramref name="ownWorkUnitKey"/>: removes open non-deletion items, completes open deletion items with
    /// <paramref name="supersededReason"/>, and gives every lease on a unit with an open selected item a new fencing token,
    /// so its holder's next check fails. A unit with only closed items there is left alone: a worker in flight on a unit
    /// always holds an open item of it.
    /// </summary>
    /// <remarks>
    /// Fencing and removal are one step under <see cref="Gate"/>, which leasing also takes, so no unit can be leased between
    /// them and keep an unfenced lease on items that are gone.
    /// </remarks>
    public void CancelOtherWork(Func<QueuedItem, bool> inTarget, string ownWorkUnitKey, string supersededReason, DateTimeOffset now)
    {
        var others = _items
            .Where(item => inTarget(item) && !string.Equals(item.WorkUnitKey, ownWorkUnitKey, StringComparison.Ordinal))
            .ToList();
        var fenced = others.Where(item => item.IsOpen).Select(item => item.WorkUnitKey).Distinct(StringComparer.Ordinal).ToList();
        foreach (var item in others.Where(item => item.IsOpen && item.TaskType == WorkTaskType.Deletion))
        {
            item.Status = WorkItemStatus.Succeeded;
            item.Error = supersededReason;
            item.CompletedAt = now;
        }

        Remove(others.Where(item => item.IsOpen).ToHashSet());
        foreach (var workUnitKey in fenced)
        {
            _leases.Remove(workUnitKey);
        }
    }

    /// <summary>
    /// The one place that applies the dream dedupe table (D5, D29) to the request's unit: inserts an item available at
    /// <paramref name="availableAt"/>, promotes the unit's unstarted item (leased or not) to a manual request, or does
    /// nothing; a deletion that meets an unstarted item also clears that item's session scope. At most one unstarted item exists per unit, because only this method inserts.
    /// </summary>
    public DreamScheduleResult EnqueueDream(
        DreamRequest request, DateTimeOffset availableAt, DateTimeOffset now, int conflictRequeues = 0)
    {
        // No dream runs over a scope's collections yet, whichever producer asks.
        if (ScopeRecord.IsObserverName(request.ObserverName))
        {
            return DreamScheduleResult.NoOp;
        }

        var key = WorkUnitKeys.Dream(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);
        var open = _items.Where(item => item.IsOpen && string.Equals(item.WorkUnitKey, key, StringComparison.Ordinal)).ToList();
        var unstarted = open.Find(item => !DreamPayload.IsStarted(item.Payload));
        switch (request.Trigger)
        {
            case DreamTrigger.Idle when open.Count > 0:
            case DreamTrigger.Manual when unstarted is null && open.Count > 0:
                return DreamScheduleResult.NoOp;
            case DreamTrigger.Deletion when unstarted is not null:
                // The deletion is covered by the waiting item only while nothing narrows it: a scoped item's session can be
                // deleted, taking the item with it.
                unstarted.SessionName = null;
                DreamPayload.CoverDeletion(unstarted.Payload);
                return DreamScheduleResult.NoOp;
            case DreamTrigger.Manual when unstarted is not null:
                return PromoteDream(unstarted, request, availableAt);
        }

        Enqueue(id => new QueuedItem(
            id, request.WorkspaceName, WorkTaskType.Dream, key, DreamPayload.Create(request, now, conflictRequeues), 1, request.SessionName, null, null, [], now)
        {
            AvailableAt = availableAt,
        });
        return DreamScheduleResult.Scheduled;
    }

    /// <summary>Every dream item of every workspace, in <c>Id</c> order.</summary>
    public IEnumerable<QueuedItem> DreamItems() => _items.Where(item => item.TaskType == WorkTaskType.Dream);

    /// <summary>
    /// The single dream item the lease holds, by the store's record.
    /// </summary>
    /// <exception cref="LeaseLostException">
    /// The lease is no longer held, or its item is gone (a deletion purge removes items without releasing their lease).
    /// </exception>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    public QueuedItem RequireDreamItem(WorkLease lease)
    {
        RequireHeld(lease);
        var ids = _leases[lease.WorkUnitKey].ItemIds;
        if (ids.Count != 1)
        {
            throw NotOneDreamItem(lease);
        }

        var itemId = ids.Single();
        var item = _items.Find(candidate => candidate.Id == itemId) ?? throw new LeaseLostException(lease.WorkUnitKey);
        return item.TaskType == WorkTaskType.Dream ? item : throw NotOneDreamItem(lease);
    }

    private static ArgumentException NotOneDreamItem(WorkLease lease) =>
        new($"The lease on '{lease.WorkUnitKey}' does not hold exactly one dream item.", nameof(lease));

    /// <summary>Completes the lease's items with exactly <paramref name="error"/>: null clears an earlier attempt's error.</summary>
    /// <exception cref="LeaseLostException">The lease is no longer held.</exception>
    public void CompleteWithError(WorkLease lease, string? error, DateTimeOffset now)
    {
        foreach (var item in Release(lease))
        {
            item.Status = WorkItemStatus.Succeeded;
            item.Error = error;
            item.CompletedAt = now;
        }
    }

    /// <summary>
    /// True while a derivation the pair's collection waits for is open (D21): a representation item of a message from
    /// <paramref name="observedName"/> whose observer snapshot includes <paramref name="observerName"/>, leased or not.
    /// </summary>
    public bool HasPendingDerivation(string workspaceName, string observerName, string observedName) =>
        _items.Any(item =>
            item.IsOpen
            && item.TaskType == WorkTaskType.Representation
            && string.Equals(item.WorkspaceName, workspaceName, StringComparison.Ordinal)
            && string.Equals(item.SenderName, observedName, StringComparison.Ordinal)
            && item.Observers.Contains(observerName, StringComparer.Ordinal));

    /// <summary>When the unit's latest item was dead-lettered (D34), or null.</summary>
    public DateTimeOffset? LastDeadLetteredAt(string workUnitKey) =>
        _items
            .Where(item => item.Status == WorkItemStatus.DeadLettered && string.Equals(item.WorkUnitKey, workUnitKey, StringComparison.Ordinal))
            .Max(item => item.CompletedAt);

    /// <summary>
    /// The workspace's open items a drain still waits for (D40): every open item except a dream item that is neither leased
    /// nor due yet.
    /// </summary>
    public int CountOutstanding(string workspaceName, DateTimeOffset now) =>
        ItemsOf(workspaceName).Count(item =>
            item.IsOpen && (item.TaskType != WorkTaskType.Dream || item.AvailableAt <= now || IsTakenAt(item.WorkUnitKey, now)));

    /// <summary>A job's status, by the same buckets as <see cref="Status"/>.</summary>
    public JobStatus JobStatusOf(QueuedItem item, DateTimeOffset now) => item.Status switch
    {
        WorkItemStatus.Succeeded => JobStatus.Completed,
        WorkItemStatus.DeadLettered => JobStatus.DeadLettered,
        _ when IsTakenAt(item.WorkUnitKey, now) => JobStatus.InProgress,
        _ => JobStatus.Pending,
    };

    public WorkLease? TryAcquire(
        string owner,
        IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes,
        TimeSpan leaseDuration,
        DateTimeOffset now) =>
        DueUnits(taskTypes, now).FirstOrDefault() is ({ } workUnitKey, var claimable, var policy)
            ? Grant(workUnitKey, owner, leaseDuration, now, Batch(claimable, policy.BatchTokenTarget))
            : null;

    public QueueBacklog Backlog(IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, DateTimeOffset now)
    {
        var oldest = _items
            .Where(item => item.IsOpen && taskTypes.ContainsKey(item.TaskType))
            .Select(item => (DateTimeOffset?)item.CreatedAt)
            .Min();
        return new QueueBacklog(DueUnits(taskTypes, now).LongCount(), oldest);
    }

    public WorkLease? TryLease(string workUnitKey, string owner, TimeSpan leaseDuration, DateTimeOffset now) =>
        IsTakenAt(workUnitKey, now) ? null : Grant(workUnitKey, owner, leaseDuration, now, []);

    /// <exception cref="LeaseLostException">The lease is no longer held.</exception>
    public void RequireHeld(WorkLease lease)
    {
        if (!_leases.TryGetValue(lease.WorkUnitKey, out var held)
            || !string.Equals(held.Owner, lease.Owner, StringComparison.Ordinal)
            || held.FencingToken != lease.FencingToken)
        {
            throw new LeaseLostException(lease.WorkUnitKey);
        }
    }

    /// <exception cref="LeaseLostException">The lease is no longer held.</exception>
    public void Renew(WorkLease lease, TimeSpan leaseDuration, DateTimeOffset now)
    {
        RequireHeld(lease);
        _leases[lease.WorkUnitKey] = _leases[lease.WorkUnitKey] with { ExpiresAt = now + leaseDuration };
    }

    /// <param name="reason">Why the items succeeded without effect (such as <c>resource_deleted</c>), or null.</param>
    /// <exception cref="LeaseLostException">The lease is no longer held.</exception>
    public void Complete(WorkLease lease, DateTimeOffset now, string? reason = null)
    {
        foreach (var item in Release(lease))
        {
            item.Status = WorkItemStatus.Succeeded;
            item.Error = reason ?? item.Error;
            item.CompletedAt = now;
        }
    }

    /// <exception cref="LeaseLostException">The lease is no longer held.</exception>
    public void GiveBack(WorkLease lease, DateTimeOffset availableAt)
    {
        foreach (var item in Release(lease).Where(item => item.IsOpen))
        {
            item.Status = WorkItemStatus.Pending;
            item.Attempts = Math.Max(0, item.Attempts - 1);
            item.AvailableAt = availableAt;
        }
    }

    /// <exception cref="LeaseLostException">The lease is no longer held.</exception>
    public void Fail(WorkLease lease, string reason, TimeSpan retryDelay, int maxAttempts, DateTimeOffset now)
    {
        var error = reason.Length > MaxErrorLength ? reason[..MaxErrorLength] : reason;
        foreach (var item in Release(lease))
        {
            item.Error = error;
            if (item.Attempts >= maxAttempts)
            {
                item.Status = WorkItemStatus.DeadLettered;
                item.CompletedAt = now;
            }
            else
            {
                item.Status = WorkItemStatus.Failed;
                item.AvailableAt = now + retryDelay;
            }
        }
    }

    public QueueStatusRecord Status(
        string workspaceName, string? observerName, string? senderName, string? sessionName, DateTimeOffset now)
    {
        var totals = new Tally();
        var sessions = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var selected = _items.Where(item =>
            string.Equals(item.WorkspaceName, workspaceName, StringComparison.Ordinal)
            && (observerName is null || item.Observers.Contains(observerName, StringComparer.Ordinal))
            && (senderName is null || string.Equals(item.SenderName, senderName, StringComparison.Ordinal))
            && (sessionName is null || string.Equals(item.SessionName, sessionName, StringComparison.Ordinal)));

        foreach (var item in selected)
        {
            var state = item.Status switch
            {
                WorkItemStatus.Succeeded => Bucket.Completed,
                WorkItemStatus.DeadLettered => Bucket.DeadLettered,
                _ when IsTakenAt(item.WorkUnitKey, now) => Bucket.InProgress,
                _ => Bucket.Pending,
            };
            totals.Add(state);
            if (item.SessionName is { } session)
            {
                (sessions.TryGetValue(session, out var tally) ? tally : sessions[session] = new Tally()).Add(state);
            }
        }

        return new QueueStatusRecord(
            totals.ToCounts(), sessions.ToDictionary(pair => pair.Key, pair => pair.Value.ToCounts(), StringComparer.Ordinal));
    }

    public int PruneSucceeded(TimeSpan retention, DateTimeOffset now) =>
        _items.RemoveAll(item => item.Status == WorkItemStatus.Succeeded && item.CompletedAt <= now - retention);

    /// <summary>
    /// The units <see cref="TryAcquire"/> could lease, oldest lowest open item first, each with its claimable items (in
    /// <c>Id</c> order, below the first one still backing off) and the policy of its lowest item's type.
    /// </summary>
    private IEnumerable<(string WorkUnitKey, List<QueuedItem> Claimable, WorkBatchPolicy Policy)> DueUnits(
        IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, DateTimeOffset now)
    {
        // _items is in Id order, so each unit's items, and the units by their lowest open item, come out oldest first.
        var units = _items
            .Where(item => item.IsOpen && taskTypes.ContainsKey(item.TaskType))
            .GroupBy(item => item.WorkUnitKey, StringComparer.Ordinal);

        foreach (var unit in units)
        {
            if (IsTakenAt(unit.Key, now) || unit.First().AvailableAt > now)
            {
                continue;
            }

            var claimable = unit.TakeWhile(item => item.AvailableAt <= now).ToList();
            var policy = taskTypes[claimable[0].TaskType];
            var isDue = claimable.Sum(item => (long)item.TokenCount) >= policy.EligibilityTokens
                || now - claimable.Min(item => item.CreatedAt) >= policy.MaxAge;
            if (isDue)
            {
                yield return (unit.Key, claimable, policy);
            }
        }
    }

    /// <summary>True while a lease on the unit has not expired (expired means strictly past <c>ExpiresAt</c>).</summary>
    public bool IsTakenAt(string workUnitKey, DateTimeOffset now) =>
        _leases.TryGetValue(workUnitKey, out var lease) && now <= lease.ExpiresAt;

    /// <summary>
    /// Items in <c>Id</c> order while their tokens fit <paramref name="tokenTarget"/> and their count
    /// <see cref="WorkLease.MaxItems"/>, and always the first.
    /// </summary>
    private static List<QueuedItem> Batch(List<QueuedItem> claimable, int tokenTarget)
    {
        var batch = new List<QueuedItem> { claimable[0] };
        long tokens = claimable[0].TokenCount;
        foreach (var item in claimable.Skip(1))
        {
            tokens += item.TokenCount;
            if (tokens > tokenTarget || batch.Count == WorkLease.MaxItems)
            {
                break;
            }

            batch.Add(item);
        }

        return batch;
    }

    private WorkLease Grant(
        string workUnitKey, string owner, TimeSpan leaseDuration, DateTimeOffset now, List<QueuedItem> items)
    {
        var fencingToken = ++_lastFencingToken;
        _leases[workUnitKey] = new HeldLease(owner, fencingToken, now + leaseDuration, items.Select(item => item.Id).ToHashSet());
        foreach (var item in items)
        {
            item.Attempts++;
        }

        return new WorkLease(workUnitKey, owner, fencingToken, [.. items.Select(item => item.ToRecord())]);
    }

    /// <summary>Ends a held lease and returns the items it claimed (by the store's record, not the caller's copy).</summary>
    private List<QueuedItem> Release(WorkLease lease)
    {
        RequireHeld(lease);
        var ids = _leases[lease.WorkUnitKey].ItemIds;
        _leases.Remove(lease.WorkUnitKey);
        return [.. _items.Where(item => ids.Contains(item.Id))];
    }

    /// <summary>
    /// Promotes the unstarted item to the manual request (D29): a scoped request onto an unscoped item changes nothing; an
    /// unscoped request or another session clears the scope; the same session keeps it.
    /// </summary>
    private static DreamScheduleResult PromoteDream(QueuedItem item, DreamRequest request, DateTimeOffset availableAt)
    {
        if (request.SessionName is not null && item.SessionName is null)
        {
            return DreamScheduleResult.NoOp;
        }

        var scope = string.Equals(request.SessionName, item.SessionName, StringComparison.Ordinal) ? item.SessionName : null;
        item.SessionName = scope;
        item.AvailableAt = availableAt < item.AvailableAt ? availableAt : item.AvailableAt;
        DreamPayload.Promote(item.Payload, request.Rebuild, scope);
        return DreamScheduleResult.Promoted;
    }

    private sealed record HeldLease(string Owner, long FencingToken, DateTimeOffset ExpiresAt, IReadOnlySet<long> ItemIds);

    private enum Bucket
    {
        Pending,
        InProgress,
        Completed,
        DeadLettered,
    }

    private sealed class Tally
    {
        private readonly long[] _counts = new long[4];

        public void Add(Bucket bucket) => _counts[(int)bucket]++;

        public QueueCounts ToCounts() => new(
            _counts[(int)Bucket.Pending],
            _counts[(int)Bucket.InProgress],
            _counts[(int)Bucket.Completed],
            _counts[(int)Bucket.DeadLettered]);
    }

    /// <summary>
    /// The payload of a dream item (plan Task 1): the request (<c>dream_type</c>, <c>observer</c>, <c>observed</c>,
    /// <c>rebuild</c>, <c>session_id</c>, <c>trigger</c>, <c>enqueued_at</c>) and, once begun, <c>started_at</c>,
    /// <c>snapshot_new_explicit</c>, <c>phase_done</c> and <c>partial_reasons</c>. The SQL provider writes the same
    /// fields; the payload is the persisted progress a resumed dream relies on. A dead-lettered refresh that covered a
    /// deletion also gets <c>card_settled</c>.
    /// </summary>
    internal static class DreamPayload
    {
        public static JsonObject Create(DreamRequest request, DateTimeOffset now, int conflictRequeues = 0)
        {
            var payload = new JsonObject
            {
                ["dream_type"] = request.Type switch
                {
                    DreamType.Omni => "omni",
                    DreamType.CardRefresh => "card_refresh",
                    _ => throw new ArgumentOutOfRangeException(nameof(request), request.Type, "Unknown dream type."),
                },
                ["observer"] = request.ObserverName,
                ["observed"] = request.ObservedName,
                ["rebuild"] = request.Rebuild,
                ["session_id"] = request.SessionName,
                ["trigger"] = TriggerName(request.Trigger),
                ["enqueued_at"] = Timestamp(now),
            };
            if (request.Trigger == DreamTrigger.Deletion)
            {
                payload["covers_deletion"] = true;
            }

            if (conflictRequeues > 0)
            {
                payload["conflict_requeues"] = conflictRequeues;
            }

            return payload;
        }

        /// <summary>The request the payload holds now (after any promotion).</summary>
        public static DreamRequest RequestOf(string workspaceName, JsonObject payload) => new(
            workspaceName,
            (string?)payload["dream_type"] switch
            {
                "omni" => DreamType.Omni,
                "card_refresh" => DreamType.CardRefresh,
                var other => throw new FormatException($"'{other}' is not a dream type."),
            },
            (string)payload["observer"]!,
            (string)payload["observed"]!,
            (bool)payload["rebuild"]!,
            (string?)payload["session_id"],
            (string?)payload["trigger"] switch
            {
                "manual" => DreamTrigger.Manual,
                "idle" => DreamTrigger.Idle,
                "deletion" => DreamTrigger.Deletion,
                var other => throw new FormatException($"'{other}' is not a dream trigger."),
            });

        public static bool IsStarted(JsonObject payload) => payload["started_at"] is not null;

        public static DateTimeOffset EnqueuedAt(JsonObject payload) =>
            DateTimeOffset.Parse((string)payload["enqueued_at"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        /// <summary>When the dream first started.</summary>
        public static DateTimeOffset StartedAt(JsonObject payload) =>
            DateTimeOffset.Parse((string)payload["started_at"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        /// <summary>The <c>NewExplicitCount</c> persisted when the dream first started.</summary>
        public static int SnapshotNewExplicit(JsonObject payload) => (int)payload["snapshot_new_explicit"]!;

        public static IReadOnlyList<DreamPhase> PhasesDone(JsonObject payload) =>
            [.. Names(payload["phase_done"]).Select(name => name switch
            {
                "deduction" => DreamPhase.Deduction,
                "induction" => DreamPhase.Induction,
                _ => throw new FormatException($"'{name}' is not a dream phase."),
            })];

        public static IReadOnlyList<DreamPartialReason> PartialReasons(JsonObject payload) =>
            [.. Names(payload["partial_reasons"]).Select(DreamOutcomes.ParseReason)];

        /// <summary>True when the item must take a deletion's evidence out of the card: created or joined by one.</summary>
        public static bool CoversDeletion(JsonObject payload) => payload["covers_deletion"] is not null;

        /// <summary>True once the card was cleaned up after this item, which covered a deletion, was dead-lettered.</summary>
        public static bool IsSettled(JsonObject payload) => payload["card_settled"] is not null;

        public static void MarkSettled(JsonObject payload) => payload["card_settled"] = true;

        /// <summary>How often this refresh has been enqueued again after a <c>card_conflict</c>.</summary>
        public static int ConflictRequeues(JsonObject payload) => (int?)payload["conflict_requeues"] ?? 0;

        /// <summary>Records that a deletion joined this unstarted item, and removes its session scope.</summary>
        public static void CoverDeletion(JsonObject payload)
        {
            payload["covers_deletion"] = true;
            payload["session_id"] = null;
            // The deletion gets its own retries, whatever an earlier one used up.
            payload.Remove("conflict_requeues");
        }

        /// <summary>Makes the payload a manual request, widening <c>rebuild</c> and setting the scope (D29).</summary>
        public static void Promote(JsonObject payload, bool rebuild, string? sessionName)
        {
            payload["trigger"] = TriggerName(DreamTrigger.Manual);
            payload["rebuild"] = (bool)payload["rebuild"]! || rebuild;
            payload["session_id"] = sessionName;
        }

        public static void MarkStarted(JsonObject payload, int snapshotNewExplicit, DateTimeOffset now)
        {
            payload["started_at"] = Timestamp(now);
            payload["snapshot_new_explicit"] = snapshotNewExplicit;
            payload["phase_done"] = new JsonArray();
            payload["partial_reasons"] = new JsonArray();
        }

        /// <summary>Appends <paramref name="phase"/> once and stores <paramref name="reasons"/> sorted and distinct by name.</summary>
        public static void RecordProgress(JsonObject payload, DreamPhase? phase, IEnumerable<DreamPartialReason> reasons)
        {
            var phases = PhasesDone(payload);
            if (phase is { } done && !phases.Contains(done))
            {
                phases = [.. phases, done];
            }

            payload["phase_done"] = new JsonArray([.. phases.Select(p => (JsonNode)(p == DreamPhase.Deduction ? "deduction" : "induction"))]);
            payload["partial_reasons"] = new JsonArray(
                [.. reasons.Select(DreamOutcomes.ReasonName).Distinct().Order(StringComparer.Ordinal).Select(name => (JsonNode)name)]);
        }

        private static string TriggerName(DreamTrigger trigger) => trigger switch
        {
            DreamTrigger.Manual => "manual",
            DreamTrigger.Idle => "idle",
            DreamTrigger.Deletion => "deletion",
            _ => throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "Unknown dream trigger."),
        };

        private static string Timestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

        private static IEnumerable<string> Names(JsonNode? node) =>
            node is JsonArray array ? array.Select(element => (string)element!) : [];
    }
}
