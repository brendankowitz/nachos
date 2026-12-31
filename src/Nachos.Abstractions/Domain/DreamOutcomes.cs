namespace Nachos.Abstractions.Domain;

/// <summary>The canonical error texts of completed dream items and their outcomes (D30).</summary>
/// <remarks>
/// A dream item that ends without a full success is still completed (<see cref="JobStatus.Completed"/>); its error text
/// alone tells the outcome. Only a dead-lettered item is a failure.
/// </remarks>
public static class DreamOutcomes
{
    /// <summary>An idle dream cancelled because its collection saw activity, or a derivation was pending, before it began.</summary>
    public const string CancelledNewActivity = "cancelled_new_activity";

    /// <summary>An idle dream cancelled because only its count or interval gate failed when it began.</summary>
    public const string CancelledNotDue = "cancelled_not_due";

    /// <summary>A dream cancelled because dreaming or reasoning is disabled for it.</summary>
    public const string CancelledDisabled = "cancelled_disabled";

    /// <summary>A dream cancelled because its observer is a scope's; no dream runs over a scope.</summary>
    public const string CancelledScope = "cancelled_scope";

    /// <summary>A dream whose workspace, session or peer is being deleted.</summary>
    public const string ResourceDeleted = "resource_deleted";

    /// <summary>A queued item superseded by its workspace's deletion (the deletion job's own text).</summary>
    public const string SupersededByWorkspaceDeletion = "superseded_by_workspace_deletion";

    /// <summary>The prefix of a partial success, followed by the sorted, comma-separated reasons.</summary>
    public const string PartialPrefix = "partially_succeeded:";

    /// <summary>The outcome of a finished dream item from its status and error text.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is not a finished status.</exception>
    public static DreamOutcome Classify(JobStatus status, string? error) => status switch
    {
        JobStatus.DeadLettered => DreamOutcome.Failed,
        JobStatus.Completed => error switch
        {
            null => DreamOutcome.Succeeded,
            CancelledNewActivity or CancelledNotDue or CancelledDisabled or CancelledScope => DreamOutcome.Cancelled,
            ResourceDeleted or SupersededByWorkspaceDeletion => DreamOutcome.Deleted,
            _ when error.StartsWith(PartialPrefix, StringComparison.Ordinal) && error.Length > PartialPrefix.Length =>
                DreamOutcome.PartiallySucceeded,
            _ => DreamOutcome.Unknown,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A dream item that is still open has no outcome."),
    };

    /// <summary>The canonical error text of a partial success, or null when <paramref name="reasons"/> is empty.</summary>
    public static string? PartialError(IReadOnlyList<DreamPartialReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        return reasons.Count == 0
            ? null
            : PartialPrefix + string.Join(',', reasons.Distinct().Select(ReasonName).Order(StringComparer.Ordinal));
    }

    /// <summary>The canonical (snake_case) name of <paramref name="reason"/>, as persisted and reported.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is not a defined reason.</exception>
    public static string ReasonName(DreamPartialReason reason) => reason switch
    {
        DreamPartialReason.CardConflict => "card_conflict",
        DreamPartialReason.DeductionFailed => "deduction_failed",
        DreamPartialReason.InductionFailed => "induction_failed",
        DreamPartialReason.ToolRoundCap => "tool_round_cap",
        DreamPartialReason.InvalidReference => "invalid_reference",
        DreamPartialReason.InputBudget => "input_budget",
        DreamPartialReason.CardCleared => "card_cleared",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown partial reason."),
    };

    /// <summary>The reason that <see cref="ReasonName"/> names <paramref name="name"/>.</summary>
    /// <exception cref="FormatException"><paramref name="name"/> names no reason.</exception>
    public static DreamPartialReason ParseReason(string name) =>
        Enum.GetValues<DreamPartialReason>().Where(r => ReasonName(r) == name).Select(r => (DreamPartialReason?)r).FirstOrDefault()
        ?? throw new FormatException($"'{name}' is not a dream partial reason.");
}
