using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;

namespace Nachos.Mcp;

/// <summary>
/// <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>, except that a character outside the Basic Multilingual Plane, such
/// as an emoji, is written as it is. The framework writes twelve characters for each, so a text of them would take six times
/// its length. JSON needs no escape for them. All else, half a surrogate pair included, is left to the framework.
/// </summary>
internal sealed class ResultEncoder : JavaScriptEncoder
{
    private static readonly JavaScriptEncoder Relaxed = UnsafeRelaxedJsonEscaping;

    public static ResultEncoder Instance { get; } = new();

    public override int MaxOutputCharactersPerInputCharacter => Relaxed.MaxOutputCharactersPerInputCharacter;

    public override bool WillEncode(int unicodeScalar) => unicodeScalar <= char.MaxValue && Relaxed.WillEncode(unicodeScalar);

    // The base class would write U+FFFD for half a pair without escaping it.
    public override OperationStatus Encode(ReadOnlySpan<char> source, Span<char> destination, out int charsConsumed, out int charsWritten,
        bool isFinalBlock = true)
    {
        charsConsumed = charsWritten = 0;
        while (true)
        {
            var rest = source[charsConsumed..];
            var pair = 0;
            while (pair < rest.Length && !(pair + 1 < rest.Length && char.IsSurrogatePair(rest[pair], rest[pair + 1])))
            {
                pair++;
            }

            var status = Relaxed.Encode(rest[..pair], destination[charsWritten..], out var consumed, out var written, isFinalBlock || pair < rest.Length);
            charsConsumed += consumed;
            charsWritten += written;
            if (status != OperationStatus.Done || pair == rest.Length)
            {
                return status;
            }

            if (!rest.Slice(pair, 2).TryCopyTo(destination[charsWritten..]))
            {
                return OperationStatus.DestinationTooSmall;
            }

            charsConsumed += 2;
            charsWritten += 2;
        }
    }

    public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
    {
        for (var start = 0; start < textLength;)
        {
            var found = Relaxed.FindFirstCharacterToEncode(text + start, textLength - start);
            if (found < 0)
            {
                return -1;
            }

            start += found;
            var status = Rune.DecodeFromUtf16(new ReadOnlySpan<char>(text + start, textLength - start), out var rune, out var length);
            if (status != OperationStatus.Done || rune.IsBmp)
            {
                return start;
            }

            start += length;
        }

        return -1;
    }

    public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten) =>
        Relaxed.TryEncodeUnicodeScalar(unicodeScalar, buffer, bufferLength, out numberOfCharactersWritten);
}
