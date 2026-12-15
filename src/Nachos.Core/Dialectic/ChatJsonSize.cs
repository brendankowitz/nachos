using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Json;

namespace Nachos.Core.Dialectic;

/// <summary>Counts chat JSON without serializing the tree or invoking converters attached to JsonValue.</summary>
internal static class ChatJsonSize
{
    public const int MaxMemberBytes = 1024 * 1024;

    public static int Measure(JsonNode node)
    {
        var remaining = MaxMemberBytes;
        try
        {
            return Count(node, 0, ref remaining) ? MaxMemberBytes - remaining : MaxMemberBytes + 1;
        }
        catch (Exception error) when (error is (InvalidOperationException or ArgumentException) and not ObjectDisposedException)
        {
            throw new NachosValidationException("JSON data is not valid.", error);
        }
    }

    private static bool Count(JsonNode? node, int depth, ref int remaining)
    {
        if (node is JsonObject or JsonArray && depth == StrictJsonData.DefaultMaxDepth)
        {
            throw new NachosValidationException($"JSON data is nested more than {StrictJsonData.DefaultMaxDepth} objects or arrays deep.");
        }

        // The JsonNode API exposes no raw view of lazy containers. Reading a container can initialize its immediate
        // children; the check bounds our traversal and prevents the canonical copy, not that framework allocation.
        switch (node)
        {
            case JsonObject obj:
                if (!Take(2 + Math.Max(0, obj.Count - 1), ref remaining)) return false;
                foreach (var (name, value) in obj)
                {
                    if (!Take(1, ref remaining) || !CountString(name, ref remaining) ||
                        !Count(value, depth + 1, ref remaining)) return false;
                }
                return true;
            case JsonArray array:
                if (!Take(2 + Math.Max(0, array.Count - 1), ref remaining)) return false;
                foreach (var value in array)
                {
                    if (!Count(value, depth + 1, ref remaining)) return false;
                }
                return true;
            case JsonValue scalar when scalar.TryGetValue<JsonElement>(out var element) && element.ValueKind != JsonValueKind.Undefined:
                // Count available original UTF-8 without decoding. StrictJsonData still checks the accepted contents.
                return Take(JsonMarshal.GetRawUtf8Value(element).Length, ref remaining);
            case JsonValue scalar:
                return CountScalar(scalar, ref remaining);
            default:
                return Take(4, ref remaining);
        }
    }

    private static bool CountString(ReadOnlySpan<char> text, ref int remaining)
    {
        if (!Take(2, ref remaining)) return false;
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out var rune, out var chars) != OperationStatus.Done)
            {
                throw new NachosValidationException("JSON data contains a string with an unpaired surrogate.");
            }

            var bytes = rune.Value switch
            {
                '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' => 2,
                < 32 => 6,
                _ => rune.Utf8SequenceLength,
            };
            if (!Take(bytes, ref remaining)) return false;
            text = text[chars..];
        }
        return true;
    }

    private static bool CountScalar(JsonValue scalar, ref int remaining)
    {
        _ = scalar.TryGetValue(out object? value);
        switch (value)
        {
            case string text:
                return CountString(text, ref remaining);
            case char character:
                return CountString(stackalloc char[] { character }, ref remaining);
            case bool boolean:
                return Take(boolean ? 4 : 5, ref remaining);
            case sbyte or byte or short or ushort or int or uint or long or ulong or decimal:
            case float single when float.IsFinite(single):
            case double number when double.IsFinite(number):
                Span<byte> digits = stackalloc byte[64];
                _ = ((IUtf8SpanFormattable)value).TryFormat(digits, out var written, default, CultureInfo.InvariantCulture);
                return Take(written, ref remaining);
            case Guid:
                return Take(38, ref remaining);
            case DateTime date:
                return Take(JsonValue.Create(date)!.ToJsonString().Length, ref remaining);
            case DateTimeOffset instant:
                return Take(JsonValue.Create(instant)!.ToJsonString().Length, ref remaining);
            default:
                // Keep the strict-data error for non-finite numbers, undefined elements and unsupported CLR values.
                _ = StrictJsonData.ToCanonical(scalar);
                throw new InvalidOperationException("Unexpected JSON scalar.");
        }
    }

    private static bool Take(int bytes, ref int remaining)
    {
        if (bytes > remaining) return false;
        remaining -= bytes;
        return true;
    }
}
