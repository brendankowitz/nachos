namespace Nachos.Abstractions.Domain;

/// <summary>
/// A collection the scheduler may dream about: its counters, the completion time of its latest dead-lettered omni dream
/// (<paramref name="LastFailedOmniAt"/>, D34), and whether a derivation of its observed peer's messages for its observer
/// is still open (<paramref name="HasPendingDerivation"/>, D21).
/// </summary>
public sealed record DreamCandidate(
    string WorkspaceName,
    string ObserverName,
    string ObservedName,
    int NewExplicitCount,
    DateTimeOffset? LastActivityAt,
    DateTimeOffset? LastDreamAt,
    DateTimeOffset? LastFailedOmniAt,
    bool HasPendingDerivation);
