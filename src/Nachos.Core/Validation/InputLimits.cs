namespace Nachos.Core.Validation;

/// <summary>
/// Size limits on caller text that is tokenized or searched. Tokenizing is synchronous and slow on large or awkward text,
/// so each limit is checked before any of it. Lengths count Unicode characters, as OpenAPI string lengths do. These are
/// Nachos limits: Honcho's public documentation gives no query length limit, and limits cards to 40 facts.
/// </summary>
public static class InputLimits
{
    /// <summary>The longest search query, on every route that takes one.</summary>
    public const int MaxQueryCharacters = 10_000;

    /// <summary>The most entries of a card set through the API. Cards that agents write are limited separately.</summary>
    public const int MaxPeerCardEntries = 100;

    /// <summary>The longest single card entry.</summary>
    public const int MaxPeerCardEntryCharacters = 2_000;

    /// <summary>The most characters of all a card's entries together.</summary>
    public const int MaxPeerCardCharacters = 40_000;

    /// <summary>
    /// The longest custom-instruction text, per token of <c>Deriver.MaxCustomInstructionsTokens</c>. Ordinary text runs
    /// well under it. Counting one long run of the same kind of character takes time that grows with its square.
    /// </summary>
    public const int MaxInstructionCharactersPerToken = 8;

    /// <summary>The most characters of all the distinct custom-instruction texts of one request.</summary>
    public const int MaxInstructionCharactersPerRequest = 100_000;

    /// <summary>Whether <paramref name="text"/> has more than <paramref name="max"/> characters.</summary>
    public static bool Exceeds(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);

        // A string never has more characters than UTF-16 code units, so most need no walk.
        return text.Length > max && CountUpTo(text, max + 1) > max;
    }

    /// <summary>
    /// The leading entries of a stored card that are within the card limits. A card stored before the limits, or by
    /// another writer, can be larger.
    /// </summary>
    public static IReadOnlyList<string> LeadingCardEntries(IReadOnlyList<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var characters = 0;
        var count = 0;
        while (count < entries.Count && count < MaxPeerCardEntries && !Exceeds(entries[count], MaxPeerCardEntryCharacters))
        {
            characters += CountUpTo(entries[count], int.MaxValue);
            if (characters > MaxPeerCardCharacters)
            {
                break;
            }

            count++;
        }

        return count == entries.Count ? entries : [.. entries.Take(count)];
    }

    /// <summary>The characters of <paramref name="text"/>.</summary>
    public static int Length(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return CountUpTo(text, int.MaxValue);
    }

    private static int CountUpTo(string text, int stop)
    {
        var characters = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            if (++characters >= stop)
            {
                break;
            }
        }

        return characters;
    }
}
