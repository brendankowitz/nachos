namespace Nachos.Abstractions.Domain;

/// <summary>
/// One fenced commit of a dream run. <paramref name="CardEntries"/> null leaves the card alone; otherwise it replaces the
/// card only when <paramref name="ExpectedCardUpdatedAt"/> equals the stored card's <c>UpdatedAt</c> (null: no card).
/// <paramref name="Complete"/> false is an intermediate commit: the item stays leased.
/// </summary>
public sealed record DreamCommit(
    IReadOnlyList<NewConclusion> Created,
    IReadOnlyList<string> TombstonedConclusionIds,
    IReadOnlyList<string>? CardEntries,
    DateTimeOffset? ExpectedCardUpdatedAt,
    DreamPhase? Phase,
    IReadOnlyList<DreamPartialReason> PartialReasons,
    bool Complete)
{
    /// <summary>
    /// How often a card refresh that covers a deletion is enqueued again after ending in <c>card_conflict</c>, so that the
    /// deleted evidence still leaves the card. A later deletion starts a fresh count.
    /// </summary>
    public const int MaxCardConflictRequeues = 3;
}
