namespace Nachos.Abstractions.Domain;

/// <summary>A peer card's entries as they were at one moment, with the conclusions each rested on.</summary>
public sealed record DreamCardSnapshot(
    IReadOnlyList<string> Entries, IReadOnlyDictionary<string, IReadOnlyList<string>> EntrySources)
{
    /// <summary>A copy that shares nothing with <paramref name="card"/>.</summary>
    public static DreamCardSnapshot Of(PeerCardRecord card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return new DreamCardSnapshot(card.Entries, card.EntrySources).Copy();
    }

    /// <summary>A copy that shares nothing with this one.</summary>
    public DreamCardSnapshot Copy() => new(
        [.. Entries],
        EntrySources.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)[.. pair.Value], StringComparer.Ordinal));
}
