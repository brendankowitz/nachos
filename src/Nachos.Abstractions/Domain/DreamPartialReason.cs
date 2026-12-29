namespace Nachos.Abstractions.Domain;

/// <summary>
/// Why a completed dream did less than it was asked to. Persisted with the item, as <c>card_conflict</c>,
/// <c>deduction_failed</c>, <c>induction_failed</c>, <c>tool_round_cap</c>, <c>invalid_reference</c>, <c>input_budget</c>,
/// <c>card_cleared</c> and <c>card_kept</c>.
/// </summary>
public enum DreamPartialReason
{
    CardConflict,
    DeductionFailed,
    InductionFailed,
    ToolRoundCap,
    InvalidReference,

    /// <summary>A specialist's input budget ran out, so it stopped reading and changing before it was done.</summary>
    InputBudget,

    /// <summary>A deletion refresh gave up, so the card was emptied.</summary>
    CardCleared,

    /// <summary>A deletion refresh gave up, and the card written through the API meanwhile was left as it is.</summary>
    CardKept,
}
