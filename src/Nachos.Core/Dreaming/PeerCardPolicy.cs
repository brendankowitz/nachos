namespace Nachos.Core.Dreaming;

/// <summary>
/// The rules an agent-written peer card must follow (spec §11.10, D19): at most <see cref="MaxEntries"/> entries, each
/// starting with one of <see cref="Categories"/>. They bind the dream agents only; <c>PUT P/card</c> stays unchecked.
/// </summary>
public static class PeerCardPolicy
{
    public const int MaxEntries = 40;

    /// <summary>The most characters one entry may hold, category included.</summary>
    public const int MaxEntryCharacters = 500;

    /// <summary>The category prefixes, one of which starts every entry.</summary>
    public static IReadOnlyList<string> Categories { get; } = ["IDENTITY:", "ATTRIBUTE:", "RELATIONSHIP:", "INSTRUCTION:"];

    /// <summary>
    /// Why <paramref name="entries"/> is not a valid agent-written card, or null when it is. A new entry is valid when it has
    /// no surrounding whitespace, starts with one of <see cref="Categories"/>, has text after it, is at most
    /// <see cref="MaxEntryCharacters"/> long and repeats no other entry (ordinally). An empty card is valid. An entry that is
    /// ordinally one of <paramref name="existing"/>, the card being replaced, may stay whatever its form, as many times as it
    /// is there, and a card that already holds more than <see cref="MaxEntries"/> entries may keep its size but not grow: a
    /// card written through the API can be maintained an entry at a time. The reason names the first offending entry by its
    /// position, for the model to correct.
    /// </summary>
    public static string? Validate(IReadOnlyList<string> entries, IReadOnlyList<string>? existing = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var limit = Math.Max(MaxEntries, existing?.Count ?? 0);
        if (entries.Count > limit)
        {
            return $"A card holds at most {limit} entries; this one has {entries.Count}.";
        }

        // The copies of each existing entry not yet matched by one of the new card.
        var unmatched = (existing ?? []).GroupBy(entry => entry, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (unmatched.TryGetValue(entry, out var copies) && copies > 0)
            {
                unmatched[entry] = copies - 1;
                seen.Add(entry);
                continue;
            }

            var category = Categories.FirstOrDefault(prefix => entry.StartsWith(prefix, StringComparison.Ordinal));
            if (entry.Length == 0 || entry.Trim().Length != entry.Length)
            {
                return $"Entry {i + 1} must be non-empty text with no leading or trailing whitespace.";
            }

            if (category is null || string.IsNullOrWhiteSpace(entry[category.Length..]))
            {
                return $"Entry {i + 1} must start with one of {string.Join(", ", Categories)} followed by its text.";
            }

            if (entry.Length > MaxEntryCharacters)
            {
                return $"Entry {i + 1} is longer than {MaxEntryCharacters} characters.";
            }

            if (!seen.Add(entry))
            {
                return $"Entry {i + 1} is a duplicate of an earlier entry.";
            }
        }

        return null;
    }
}
