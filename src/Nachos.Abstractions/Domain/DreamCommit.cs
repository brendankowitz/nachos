namespace Nachos.Abstractions.Domain;

/// <summary>
/// One fenced commit of a dream run. <paramref name="CardEntries"/> null leaves the card alone; otherwise it replaces the
/// card only when <paramref name="ExpectedCardUpdatedAt"/> equals the stored card's <c>UpdatedAt</c> (null: no card).
/// <paramref name="Complete"/> false is an intermediate commit: the item stays leased. Evidence is rechecked in the commit:
/// a tombstone whose replacement is gone is skipped, and a card one of whose <see cref="CardSourceIds"/> is gone is not
/// written; either adds <c>invalid_reference</c>.
/// </summary>
public sealed record DreamCommit(
    IReadOnlyList<NewConclusion> Created,
    IReadOnlyList<DreamTombstone> Tombstones,
    IReadOnlyList<string>? CardEntries,
    DateTimeOffset? ExpectedCardUpdatedAt,
    DreamPhase? Phase,
    IReadOnlyList<DreamPartialReason> PartialReasons,
    bool Complete)
{
    /// <summary>
    /// How often a card refresh that covers a deletion is enqueued again after its card write is refused (<c>card_conflict</c>, or a source gone), so that the
    /// deleted evidence still leaves the card. A later deletion starts a fresh count.
    /// </summary>
    public const int MaxCardConflictRequeues = 3;

    /// <summary>The conclusions that <see cref="CardEntries"/> rests on.</summary>
    public IReadOnlyList<string> CardSourceIds { get; init; } = [];

    /// <summary>
    /// The sources of the entries of <see cref="CardEntries"/> that take new ones: the new and changed entries, and in a
    /// card refresh that covers a deletion the ones that lost evidence (<see cref="CardProvenance.Merge"/>).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> CardEntrySources { get; init; } = CardProvenance.None;

    /// <summary>
    /// How long the conclusions this commit deletes stay restorable. Zero, the default, keeps no history: they are purged like
    /// any other tombstone, and the run keeps no copy of the card.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan HistoryRetention
    {
        get;
        init => field = value >= TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The history retention must not be negative.");
    }

    /// <summary>When a conclusion deleted at <paramref name="now"/> stops being restorable; null when no history is kept.</summary>
    public DateTimeOffset? RestorableUntil(DateTimeOffset now) =>
        HistoryRetention == TimeSpan.Zero ? null
        : HistoryRetention >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue
        : now + HistoryRetention;
}

/// <summary>
/// One deletion of a dream: the conclusion to tombstone and the newer conclusion that replaces it, which must still be
/// live when the commit applies it. <paramref name="ExpectedContent"/> is the target's content when the deletion was staged:
/// a target whose content has changed since (a derivation enriched it) is kept.
/// </summary>
public sealed record DreamTombstone(string ConclusionId, string ReplacedById, string ExpectedContent)
{
    /// <summary>Why the dream deletes it, recorded with the deletion; null when the caller gave no reason.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is not one a dream gives: <see cref="DreamDeleteCause.Unsupported"/> is set only by the support cascade.
    /// </exception>
    public DreamDeleteCause? Reason
    {
        get;
        init => field = value is null or DreamDeleteCause.Outdated or DreamDeleteCause.Superseded
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "A dream deletes a conclusion as outdated or superseded.");
    }
}
