namespace Nachos.Abstractions.Domain;

/// <summary>
/// The state a dream run starts from. <paramref name="NewExplicitCount"/>, <paramref name="PhasesDone"/> and
/// <paramref name="PartialReasons"/> are persisted with the item, so a retry sees what the first start saw and what earlier
/// commits did; <paramref name="Card"/> is always the live card (null when there is none).
/// </summary>
public sealed record DreamSnapshot(
    int NewExplicitCount,
    DateTimeOffset? LastDreamAt,
    PeerCardRecord? Card,
    IReadOnlyList<DreamPhase> PhasesDone,
    IReadOnlyList<DreamPartialReason> PartialReasons)
{
    /// <summary>
    /// True when the item was created or joined by a deletion, so its card refresh must take that evidence out of the card.
    /// A later manual request changes the item's trigger and not this.
    /// </summary>
    public bool CoversDeletion { get; init; }

    /// <summary>The entries of <see cref="Card"/> with a source that is no longer live, as of this begin.</summary>
    public IReadOnlyList<string> CardEntriesLostEvidence { get; init; } = [];
}
