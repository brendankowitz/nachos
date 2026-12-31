using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;

namespace Nachos.DataLayer.SqlServer.Storage;

/// <summary>
/// The single SQL writer of dream items (D5, D26, D29): every producer applies the dedupe table to a unit only while it
/// holds the unit's transaction-owned application lock (<see cref="LockResource"/>), so two producers of one unit never
/// both insert. The lock is taken after the producer's admission S locks (spec §13.1) and before the unit's item rows,
/// which are locked by clustered key in ascending id, as a claim locks them.
/// </summary>
internal static class DreamEnqueue
{
    /// <summary>How long a producer waits for a unit's application lock before it fails with contention (retryable).</summary>
    internal const int LockTimeoutMilliseconds = 10_000;

    /// <summary>The application-lock resource of a dream unit: <c>nachos:dream:</c> and the lowercase SHA-256 of its key.</summary>
    internal static string LockResource(string workUnitKey) =>
        "nachos:dream:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(workUnitKey)));

    /// <summary>
    /// Enqueues the successor of a card refresh that covered a deletion, inside the transaction that ends or settles it. The
    /// caller holds the unit's application lock (<see cref="LockAsync"/>), taken before its item's row lock, as every producer does.
    /// </summary>
    internal static Task EnqueueSuccessorAsync(
        NachosDbContext db, long workspaceId, DreamRequest request, int requeues, DateTimeOffset availableAt, DateTimeOffset now, CancellationToken ct) =>
        ApplyAsync(db, workspaceId, KeyOf(request), request, sessionId: null, availableAt, now, ct, requeues);

    /// <summary>
    /// The body of one <c>ScheduleAsync</c> attempt, after its admission: locks the request's unit and applies the dedupe
    /// table to it. <paramref name="sessionId"/> is the id of the request's (admitted) session, if any.
    /// </summary>
    /// <exception cref="DreamEnqueueContentionException">The unit's application lock timed out or was a deadlock victim.</exception>
    internal static async Task<DreamScheduleResult> ScheduleAdmittedAsync(
        NachosDbContext db, long workspaceId, DreamRequest request, long? sessionId, DateTimeOffset availableAt, DateTimeOffset now, CancellationToken ct)
    {
        var key = KeyOf(request);
        await LockAsync(db, key, ct);
        return await ApplyAsync(db, workspaceId, key, request, sessionId, availableAt, now, ct);
    }

    /// <summary>
    /// The entry of a caller that already holds its own admission in an open transaction (a deletion's card refreshes, D28):
    /// applies each unscoped request in sorted ordinal key order, taking each unit's application lock before its rows, with
    /// no retry of its own. Under a workspace being deleted (or gone) it enqueues nothing and never fails its caller.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on <paramref name="db"/>.</exception>
    /// <exception cref="ArgumentException">A request is scoped to a session.</exception>
    /// <exception cref="DreamEnqueueContentionException">A unit's application lock timed out or was a deadlock victim.</exception>
    internal static async Task EnqueueAdmittedAsync(
        NachosDbContext db, long workspaceId, IReadOnlyCollection<DreamRequest> requests, DateTimeOffset availableAt, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The already-admitted dream enqueue must run inside its caller's transaction.");
        }

        if (requests.Any(request => request.SessionName is not null))
        {
            throw new ArgumentException("The already-admitted dream enqueue takes only unscoped requests.", nameof(requests));
        }

        var states = await db.Database
            .SqlQueryRaw<byte>(
                "SELECT LifecycleState AS [Value] FROM dbo.Workspaces WITH (REPEATABLEREAD) WHERE Id = @workspace",
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
        if (states is not [var state] || state == WriteAdmission.Deleting)
        {
            return;
        }

        foreach (var (key, request) in requests
                     .Select(request => (Key: KeyOf(request), Request: request))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            await LockAsync(db, key, ct);
            await ApplyAsync(db, workspaceId, key, request, sessionId: null, availableAt, now, ct);
        }
    }

    /// <summary>
    /// Maps an <c>sp_getapplock</c> result: granted (0 or 1) returns; a timeout (-1) or deadlock victim (-3) is retryable
    /// contention; a cancelled request (-2) is the caller's cancellation when <paramref name="ct"/> is cancelled and
    /// otherwise a non-retryable server cancellation. Other results (-999, a parameter or call error) are failures.
    /// </summary>
    internal static void ThrowIfLockFailed(int result, string resource, CancellationToken ct)
    {
        switch (result)
        {
            case >= 0:
                return;
            case -1:
                throw new DreamEnqueueContentionException($"The application lock '{resource}' timed out.");
            case -3:
                throw new DreamEnqueueContentionException($"The application lock '{resource}' was chosen as a deadlock victim.");
            case -2 when ct.IsCancellationRequested:
                throw new OperationCanceledException($"The application lock '{resource}' request was cancelled.", ct);
            case -2:
                throw new InvalidOperationException($"The application lock '{resource}' request was cancelled by the server (result -2).");
            default:
                throw new InvalidOperationException($"The application lock '{resource}' failed with result {result}.");
        }
    }

    private static string KeyOf(DreamRequest request) =>
        WorkUnitKeys.Dream(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);

    /// <summary>Takes the unit's exclusive application lock, owned by the caller's transaction.</summary>
    internal static async Task LockAsync(NachosDbContext db, string workUnitKey, CancellationToken ct)
    {
        var resource = LockResource(workUnitKey);
        var result = await db.Database
            .SqlQueryRaw<int>(
                """
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @timeout;
                SELECT @result AS [Value];
                """,
                SqlParameters.Text("@resource", resource),
                SqlParameters.Int("@timeout", LockTimeoutMilliseconds))
            .ToListAsync(ct);
        ThrowIfLockFailed(result.Single(), resource, ct);
    }

    /// <summary>
    /// The dedupe table (D5, D29) over the unit's open items: inserts an item, promotes the unstarted one, or does nothing;
    /// a deletion that meets an unstarted item also clears that item's session scope.
    /// </summary>
    /// <remarks>
    /// The items are found by an unlocked read (every producer of the unit is serialized by its application lock, so each
    /// committed insert is visible), then update-locked one at a time by clustered key in ascending id, as a claim locks the
    /// unit's first open row before anything else of it and a worker locks only its item's row, except a card refresh commit queuing its successor, which holds that application lock (D26, spec §13.1). Each row
    /// is re-read under its lock; one a worker ended meanwhile is no longer open and drops out (an ended item never
    /// reopens), and a started_at a worker set meanwhile is seen. Index keys are locked only by the promotion, under the
    /// row it already holds. Seeking the unit index under update locks instead would hold a key a claim holding the first
    /// row then waits on.
    /// </remarks>
    private static async Task<DreamScheduleResult> ApplyAsync(
        NachosDbContext db,
        long workspaceId,
        string key,
        DreamRequest request,
        long? sessionId,
        DateTimeOffset availableAt,
        DateTimeOffset now,
        CancellationToken ct,
        int conflictRequeues = 0)
    {
        // No dream runs over a scope's collections yet, whichever producer asks.
        if (ScopeRecord.IsObserverName(request.ObserverName))
        {
            return DreamScheduleResult.NoOp;
        }

        var candidates = await db.Database
            .SqlQueryRaw<long>(
                "SELECT i.Id AS [Value] FROM dbo.WorkItems AS i WITH (FORCESEEK) WHERE i.WorkUnitKey = @key AND i.Status IN (0, 1) ORDER BY i.Id",
                SqlParameters.Text("@key", key))
            .ToListAsync(ct);
        var open = new List<OpenItemRow>(candidates.Count);
        foreach (var id in candidates)
        {
            if (await LockOpenItemAsync(db, id, key, ct) is { } item)
            {
                open.Add(item);
            }
        }

        var unstarted = open
            .Select(item => (Row: item, Payload: SqlJson.FromStorage(item.Payload)))
            .FirstOrDefault(item => !DreamPayload.IsStarted(item.Payload));
        switch (request.Trigger)
        {
            case DreamTrigger.Idle when open.Count > 0:
            case DreamTrigger.Manual when unstarted.Row is null && open.Count > 0:
                return DreamScheduleResult.NoOp;
            case DreamTrigger.Deletion when unstarted.Row is not null:
                // The deletion is covered by the waiting item only while nothing narrows it: a scoped item's session can be
                // deleted, taking the item with it.
                await CoverDeletionAsync(db, unstarted.Row.Id, unstarted.Payload, ct);

                return DreamScheduleResult.NoOp;
            case DreamTrigger.Manual when unstarted.Row is not null:
                return await PromoteAsync(db, unstarted.Row, unstarted.Payload, request, sessionId, availableAt, ct);
        }

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT dbo.WorkItems (WorkspaceId, TaskType, WorkUnitKey, Payload, Status, Attempts, AvailableAt, TokenCount, SessionId, CreatedAt)
            VALUES (@workspace, @dream, @key, @payload, 0, 0, @availableAt, 1, @session, @now)
            """,
            [
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Byte("@dream", (byte)WorkTaskType.Dream),
                SqlParameters.Text("@key", key),
                SqlParameters.LongText("@payload", DreamPayload.Create(request, now, conflictRequeues).ToJsonString()),
                SqlParameters.Time("@availableAt", availableAt),
                SqlParameters.OptionalLong("@session", sessionId),
                SqlParameters.Time("@now", now),
            ],
            ct);
        return DreamScheduleResult.Scheduled;
    }

    /// <summary>Folds a deletion into an item the caller holds update-locked: it loses any session scope.</summary>
    private static async Task CoverDeletionAsync(NachosDbContext db, long id, JsonObject payload, CancellationToken ct)
    {
        DreamPayload.CoverDeletion(payload);
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE i SET Payload = @payload, SessionId = NULL
            FROM dbo.WorkItems AS i WITH (FORCESEEK)
            WHERE i.Id = @id
            """,
            [SqlParameters.LongText("@payload", payload.ToJsonString()), SqlParameters.Long("@id", id)],
            ct);
    }

    /// <summary>
    /// Promotes the unstarted item to the manual request (D29): a scoped request onto an unscoped item changes nothing; an
    /// unscoped request or another session clears the scope; the same session keeps it.
    /// </summary>
    private static async Task<DreamScheduleResult> PromoteAsync(
        NachosDbContext db, OpenItemRow item, JsonObject payload, DreamRequest request, long? sessionId, DateTimeOffset availableAt, CancellationToken ct)
    {
        if (sessionId is not null && item.SessionId is null)
        {
            return DreamScheduleResult.NoOp;
        }

        var keepsScope = sessionId == item.SessionId;
        DreamPayload.Promote(payload, request.Rebuild, keepsScope ? request.SessionName : null);
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE i SET Payload = @payload, SessionId = @session,
                         AvailableAt = CASE WHEN @availableAt < i.AvailableAt THEN @availableAt ELSE i.AvailableAt END
            FROM dbo.WorkItems AS i WITH (FORCESEEK)
            WHERE i.Id = @id
            """,
            [
                SqlParameters.LongText("@payload", payload.ToJsonString()),
                SqlParameters.OptionalLong("@session", keepsScope ? item.SessionId : null),
                SqlParameters.Time("@availableAt", availableAt),
                SqlParameters.Long("@id", item.Id),
            ],
            ct);
        return DreamScheduleResult.Promoted;
    }

    /// <summary>
    /// Update-locks the item's clustered row alone and reads it as last committed; null when it is no longer an open item of
    /// the unit.
    /// </summary>
    private static async Task<OpenItemRow?> LockOpenItemAsync(NachosDbContext db, long id, string key, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<OpenItemRow>(
                """
                SELECT i.Id, i.Payload, i.SessionId
                FROM dbo.WorkItems AS i WITH (UPDLOCK, READCOMMITTEDLOCK, INDEX(PK_WorkItems), FORCESEEK)
                WHERE i.Id = @id AND i.WorkUnitKey = @key AND i.Status IN (0, 1)
                """,
                SqlParameters.Long("@id", id),
                SqlParameters.Text("@key", key))
            .ToListAsync(ct))
        .SingleOrDefault();

    private sealed record OpenItemRow(long Id, string Payload, long? SessionId);

    /// <summary>
    /// The dream item payload (spec §10.1), the same fields the in-memory provider writes: <c>dream_type</c>,
    /// <c>observer</c>, <c>observed</c>, <c>rebuild</c>, <c>session_id</c>, <c>trigger</c>, <c>enqueued_at</c> and, once
    /// begun, <c>started_at</c>, <c>snapshot_new_explicit</c>, <c>phase_done</c> and <c>partial_reasons</c>; the persisted
    /// progress a resumed dream relies on. A dead-lettered refresh that covered a deletion also gets <c>card_settled</c>.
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

/// <summary>
/// A dream producer's or a collection's support application lock timed out (-1) or was chosen as a deadlock victim (-3).
/// </summary>
internal sealed class DreamEnqueueContentionException(string message) : Exception(message);
