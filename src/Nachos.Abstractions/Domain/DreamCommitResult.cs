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
    DreamOutcome? Terminal);
