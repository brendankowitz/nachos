using System.Globalization;
using System.Text;

namespace Nachos.Core.Tokens.O200k;

/// <summary>
/// Splits UTF-8 into the pieces that are merged separately, as tiktoken does with the o200k_base pattern. The pattern's
/// alternatives, in order:
/// <code>
/// 1 [^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?
/// 2 [^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?
/// 3 \p{N}{1,3}
/// 4  ?[^\s\p{L}\p{N}]+[\r\n/]*
/// 5 \s*[\r\n]+
/// 6 \s+(?!\S)
/// 7 \s+
/// </code>
/// The pattern is matched here by hand, one scalar at a time: a .NET regular expression works on UTF-16 units and gets
/// characters outside the Basic Multilingual Plane wrong. Each piece costs time linear in the run it is cut from.
/// </summary>
internal static class PreTokenizer
{
    [Flags]
    private enum Class : byte
    {
        Other = 0,
        Head = 1,     // [\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]
        Tail = 2,     // [\p{Ll}\p{Lm}\p{Lo}\p{M}]
        Letter = 4,   // \p{L}
        Number = 8,   // \p{N}
        Space = 16,   // \s, the White_Space property
        NewLine = 32, // [\r\n]
    }

    private static readonly Class[] Ascii = [.. Enumerable.Range(0, 128).Select(value => Classify(new Rune(value)))];

    /// <summary>The offset just after the piece that starts at <paramref name="start"/>.</summary>
    public static int NextEnd(ReadOnlySpan<byte> text, int start, TokenizerWork work)
    {
        var first = At(text, start, out var length, work);
        var second = start + length;
        // The optional leading character of alternatives 1 and 2 is greedy: each is tried with it first, then without.
        var prefix = (first & (Class.NewLine | Class.Letter | Class.Number)) == 0 && second < text.Length;
        int end;
        if (prefix && (end = HeadsThenTails(text, second, work)) >= 0) { return Contraction(text, end); }
        if ((end = HeadsThenTails(text, start, work)) >= 0) { return Contraction(text, end); }
        if (prefix && (end = Heads(text, second, work)) >= 0) { return Contraction(text, end); }
        if ((end = Heads(text, start, work)) >= 0) { return Contraction(text, end); }

        if ((first & Class.Number) != 0)
        {
            end = second;
            for (var more = 0; more < 2 && end < text.Length && (At(text, end, out length, work) & Class.Number) != 0; more++)
            {
                end += length;
            }

            return end;
        }

        // Alternative 4: a leading space counts only when a punctuation mark or symbol follows it.
        var punctuation = text[start] == (byte)' ' && second < text.Length && IsPunctuation(At(text, second, out _, work)) ? second
            : IsPunctuation(first) ? start : -1;
        if (punctuation >= 0)
        {
            end = punctuation;
            while (end < text.Length && IsPunctuation(At(text, end, out length, work)))
            {
                end += length;
            }

            while (end < text.Length && text[end] is (byte)'\r' or (byte)'\n' or (byte)'/')
            {
                work.Step();
                end++;
            }

            return end;
        }

        // Alternatives 5 to 7, over the whole run of white space.
        int position = start, last = start, afterNewLine = -1;
        while (position < text.Length)
        {
            var current = At(text, position, out length, work);
            if ((current & Class.Space) == 0)
            {
                break;
            }

            last = position;
            position += length;
            if ((current & Class.NewLine) != 0)
            {
                afterNewLine = position;
            }
        }

        // 5 ends after the last newline; 6 leaves the last space to what follows, unless the text ends or there is one only.
        return afterNewLine >= 0 ? afterNewLine
            : position == text.Length || last == start ? position
            : last;
    }

    // Alternative 1 from the given offset, or -1. The greedy first class gives back characters until the second can start:
    // when no Tail follows the run of Heads, the match ends after the last Tail inside it.
    private static int HeadsThenTails(ReadOnlySpan<byte> text, int start, TokenizerWork work)
    {
        int position = start, afterTail = -1;
        while (position < text.Length)
        {
            var current = At(text, position, out var length, work);
            if ((current & Class.Head) == 0)
            {
                break;
            }

            position += length;
            if ((current & Class.Tail) != 0)
            {
                afterTail = position;
            }
        }

        var end = Run(text, position, Class.Tail, work);
        return end > position ? end : afterTail;
    }

    // Alternative 2 from the given offset, or -1.
    private static int Heads(ReadOnlySpan<byte> text, int start, TokenizerWork work)
    {
        var heads = Run(text, start, Class.Head, work);
        return heads > start ? Run(text, heads, Class.Tail, work) : -1;
    }

    private static int Run(ReadOnlySpan<byte> text, int start, Class wanted, TokenizerWork work)
    {
        var position = start;
        while (position < text.Length && (At(text, position, out var length, work) & wanted) != 0)
        {
            position += length;
        }

        return position;
    }

    // (?i:'s|'t|'re|'ve|'m|'ll|'d)? with Unicode simple case folding, by which U+017F (long s) also matches s.
    private static int Contraction(ReadOnlySpan<byte> text, int end)
    {
        if (end + 1 >= text.Length || text[end] != (byte)'\'')
        {
            return end;
        }

        var rest = text[(end + 1)..];
        return (rest[0] | 0x20) switch
        {
            's' or 't' or 'm' or 'd' => end + 2,
            'r' or 'v' when rest.Length > 1 && (rest[1] | 0x20) == 'e' => end + 3,
            'l' when rest.Length > 1 && (rest[1] | 0x20) == 'l' => end + 3,
            _ => rest is [0xC5, 0xBF, ..] ? end + 3 : end,
        };
    }

    private static bool IsPunctuation(Class value) => (value & (Class.Space | Class.Letter | Class.Number)) == 0;

    private static Class At(ReadOnlySpan<byte> text, int offset, out int length, TokenizerWork work)
    {
        work.Step();
        var lead = text[offset];
        if (lead < 0x80)
        {
            length = 1;
            return Ascii[lead];
        }

        Rune.DecodeFromUtf8(text[offset..], out var rune, out length);
        return Classify(rune);
    }

    // Categories are the runtime's, which is Unicode 16.0 on .NET 10; the scalar vectors fail if that changes.
    private static Class Classify(Rune rune)
    {
        if (Rune.IsWhiteSpace(rune))
        {
            return rune.Value is '\r' or '\n' ? Class.Space | Class.NewLine : Class.Space;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.TitlecaseLetter => Class.Head | Class.Letter,
            UnicodeCategory.LowercaseLetter => Class.Tail | Class.Letter,
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => Class.Head | Class.Tail | Class.Letter,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark =>
                Class.Head | Class.Tail,
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => Class.Number,
            _ => Class.Other,
        };
    }
}
