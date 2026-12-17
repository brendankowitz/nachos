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
    bool Complete);
