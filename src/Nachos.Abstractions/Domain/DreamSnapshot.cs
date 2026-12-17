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
    IReadOnlyList<DreamPartialReason> PartialReasons);
