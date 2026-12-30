namespace Nachos.Abstractions.Domain;

/// <summary>
/// What a dream commit did. <paramref name="Card"/> is the live card after the commit. <paramref name="Terminal"/> is set
/// only when the commit completed the item (<see cref="DreamOutcome.Succeeded"/> or
/// <see cref="DreamOutcome.PartiallySucceeded"/>) or discarded it (<see cref="DreamOutcome.Deleted"/>), D43.
/// </summary>
public sealed record DreamCommitResult(
    bool CardConflict,
    int Created,
    int Tombstoned,
    int Dropped,
    bool Discarded,
    PeerCardRecord? Card,
    DreamOutcome? Terminal)
{
    /// <summary>
    /// The requested deletions the commit applied, by id. <see cref="Tombstoned"/> also counts the conclusions the support
    /// cascade removed with them.
    /// </summary>
    public IReadOnlyList<DreamAppliedTombstone> Applied { get; init; } = [];

    /// <summary>
    /// A card refresh that covered a deletion ended with entries on the card that had lost evidence (it wrote no card, was
    /// refused its write for the last time, or left them there), so the commit removed them
    /// (<see cref="DreamPartialReason.CardCleared"/>) and queued one fresh refresh.
    /// </summary>
    public bool CardCleared { get; init; }
}

/// <summary>One deletion a dream commit applied: the conclusion tombstoned and the one that replaces it.</summary>
public sealed record DreamAppliedTombstone(string ConclusionId, string ReplacedById);
