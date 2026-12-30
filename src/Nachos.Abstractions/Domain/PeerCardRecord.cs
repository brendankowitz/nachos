namespace Nachos.Abstractions.Domain;

/// <summary>The card <paramref name="ObserverName"/> keeps about <paramref name="ObservedName"/>: short entries, in order.</summary>
public sealed record PeerCardRecord(
    string WorkspaceName,
    string ObserverName,
    string ObservedName,
    IReadOnlyList<string> Entries,
    DateTimeOffset UpdatedAt,
    PeerCardAuthor UpdatedBy)
{
    /// <summary>
    /// The <see cref="UpdatedAt"/> a write at <paramref name="now"/> stores over a card last written at
    /// <paramref name="stored"/>. It is the card's revision, so it always moves forward, by a tick when the clock has not.
    /// </summary>
    public static DateTimeOffset NextUpdatedAt(DateTimeOffset now, DateTimeOffset? stored) =>
        stored is { } previous && now <= previous ? previous.AddTicks(1) : now;

    /// <summary>The conclusions each entry rests on (<see cref="CardProvenance"/>). Stored, and no part of the wire card.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> EntrySources { get; init; } = CardProvenance.None;
}
