using System.Collections.ObjectModel;

namespace Nachos.Abstractions.Domain;

/// <summary>
/// Which conclusions each peer card entry rests on, keyed by the entry's exact text: the rules both providers apply when a
/// card is written. An entry without ids was written through the API. A key that matches no entry means nothing and is
/// dropped at the next write.
/// </summary>
public static class CardProvenance
{
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> None { get; } =
        ReadOnlyDictionary<string, IReadOnlyList<string>>.Empty;

    /// <summary>The ids an API write keeps: those of the entries whose text is unchanged.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Retain(
        IReadOnlyList<string> previousEntries,
        IReadOnlyDictionary<string, IReadOnlyList<string>> previous,
        IReadOnlyList<string> entries) =>
        Merge(previousEntries, previous, entries, None, mayReplace: static _ => false);

    /// <summary>
    /// The ids of a card a dream writes. An entry whose text the card already has keeps its ids exactly, whatever
    /// <paramref name="cited"/> says, unless <paramref name="mayReplace"/> holds for them and the dream cited others; a new
    /// entry takes the cited ids.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Merge(
        IReadOnlyList<string> previousEntries,
        IReadOnlyDictionary<string, IReadOnlyList<string>> previous,
        IReadOnlyList<string> entries,
        IReadOnlyDictionary<string, IReadOnlyList<string>> cited,
        Func<IReadOnlyList<string>, bool> mayReplace)
    {
        ArgumentNullException.ThrowIfNull(previousEntries);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(cited);
        ArgumentNullException.ThrowIfNull(mayReplace);
        var existing = previousEntries.ToHashSet(StringComparer.Ordinal);
        var merged = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var kept = existing.Contains(entry) ? previous.GetValueOrDefault(entry) : null;
            var replaced = cited.GetValueOrDefault(entry) is { Count: > 0 } ids
                && (!existing.Contains(entry) || (kept is not null && mayReplace(kept)))
                    ? ids
                    : kept;
            if (replaced is { Count: > 0 })
            {
                merged[entry] = [.. replaced.Distinct(StringComparer.Ordinal)];
            }
        }

        return merged;
    }

    /// <summary>The ids with each superseded conclusion replaced by the one that superseded it.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Supersede(
        IReadOnlyDictionary<string, IReadOnlyList<string>> sources, IReadOnlyDictionary<string, string> replacedBy)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(replacedBy);
        return sources.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)[.. pair.Value.Select(id => replacedBy.GetValueOrDefault(id, id)).Distinct(StringComparer.Ordinal)],
            StringComparer.Ordinal);
    }

    /// <summary>The entries that lost evidence: at least one of their sources is not live.</summary>
    public static IReadOnlyList<string> Lost(
        IReadOnlyList<string> entries, IReadOnlyDictionary<string, IReadOnlyList<string>> sources, Func<string, bool> isLive)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(isLive);
        return [.. entries.Where(entry => sources.GetValueOrDefault(entry)?.All(isLive) == false)];
    }
}
