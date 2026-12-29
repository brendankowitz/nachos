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
    /// Why <paramref name="entries"/> is not a valid agent-written card, or null when it is. An entry is valid when it has no
    /// surrounding whitespace, starts with one of <see cref="Categories"/> and has text after it; entries are compared
    /// ordinally for duplicates. An empty card is valid. The reason names the first offending entry by its position, for the
    /// model to correct. An entry that is ordinally one of <paramref name="existing"/>, the card being replaced, is not held
    /// to <see cref="MaxEntryCharacters"/>, so a longer card can be kept and reduced an entry at a time.
    /// </summary>
    public static string? Validate(IReadOnlyList<string> entries, IReadOnlyList<string>? existing = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > MaxEntries)
        {
            return $"A card holds at most {MaxEntries} entries; this one has {entries.Count}.";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var category = Categories.FirstOrDefault(prefix => entry.StartsWith(prefix, StringComparison.Ordinal));
            if (entry.Length == 0 || entry.Trim().Length != entry.Length)
            {
                return $"Entry {i + 1} must be non-empty text with no leading or trailing whitespace.";
            }

            if (category is null || string.IsNullOrWhiteSpace(entry[category.Length..]))
            {
                return $"Entry {i + 1} must start with one of {string.Join(", ", Categories)} followed by its text.";
            }

            if (entry.Length > MaxEntryCharacters && existing?.Contains(entry, StringComparer.Ordinal) != true)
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
