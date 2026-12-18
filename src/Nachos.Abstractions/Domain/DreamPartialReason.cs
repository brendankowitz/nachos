namespace Nachos.Abstractions.Domain;

/// <summary>
/// Why a completed dream did less than it was asked to. Persisted with the item, as <c>card_conflict</c>,
/// <c>deduction_failed</c>, <c>induction_failed</c>, <c>tool_round_cap</c> and <c>invalid_reference</c>.
/// </summary>
public enum DreamPartialReason
{
    CardConflict,
    DeductionFailed,
    InductionFailed,
    ToolRoundCap,
    InvalidReference,
}
