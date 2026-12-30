namespace Nachos.Abstractions.Domain;

/// <summary>A request for one dream of the collection (<paramref name="ObserverName"/>, <paramref name="ObservedName"/>).</summary>
/// <param name="WorkspaceName">The workspace of the collection.</param>
/// <param name="Type">What the dream does.</param>
/// <param name="ObserverName">The observing peer.</param>
/// <param name="ObservedName">The observed peer (the observer itself for self-observation).</param>
/// <param name="Rebuild">Rebuild the card from the current conclusions instead of updating it; <see cref="DreamType.CardRefresh"/> only.</param>
/// <param name="SessionName">The session a manual dream is scoped to (D29), or null; <see cref="DreamTrigger.Manual"/> only.</param>
/// <param name="Trigger">Why the dream runs: <see cref="DreamType.Omni"/> allows Manual or Idle, <see cref="DreamType.CardRefresh"/> Manual or Deletion.</param>
public sealed record DreamRequest(
    string WorkspaceName,
    DreamType Type,
    string ObserverName,
    string ObservedName,
    bool Rebuild,
    string? SessionName,
    DreamTrigger Trigger)
{
    public bool Rebuild { get; } = !Rebuild || Type == DreamType.CardRefresh
        ? Rebuild
        : throw new ArgumentException("Only a card refresh can rebuild the card.", nameof(Rebuild));

    public string? SessionName { get; } = SessionName is null || Trigger == DreamTrigger.Manual
        ? SessionName
        : throw new ArgumentException("Only a manual dream can be scoped to a session.", nameof(SessionName));

    public DreamTrigger Trigger { get; } = (Type, Trigger) switch
    {
        (DreamType.Omni, DreamTrigger.Manual or DreamTrigger.Idle) => Trigger,
        (DreamType.CardRefresh, DreamTrigger.Manual or DreamTrigger.Deletion) => Trigger,
        _ => throw new ArgumentException($"A {Type} dream cannot have the {Trigger} trigger.", nameof(Trigger)),
    };
}
