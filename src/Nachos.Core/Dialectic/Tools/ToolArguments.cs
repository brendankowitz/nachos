using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// Reads a tool's arguments object as the model sent it. Every violation is a <see cref="ToolArgumentException"/> whose
/// message names only the argument, so the model can correct the call.
/// </summary>
internal static class ToolArguments
{
    /// <exception cref="ToolArgumentException">An argument is not one of <paramref name="known"/>.</exception>
    public static void RejectUnknown(JsonObject arguments, params ReadOnlySpan<string> known)
    {
        foreach (var (name, _) in arguments)
        {
            if (!known.Contains(name))
            {
                throw new ToolArgumentException($"Unknown argument '{name}'. The arguments are: {string.Join(", ", known.ToArray())}.");
            }
        }
    }

    /// <summary>A required string of 1 to <paramref name="maxCharacters"/> Unicode characters.</summary>
    /// <exception cref="ToolArgumentException">It is missing, not a string, empty or too long.</exception>
    public static string RequiredString(JsonObject arguments, string name, int maxCharacters)
    {
        var problem = $"{name} must be a string of 1 to {maxCharacters} characters.";
        if (arguments[name] is not JsonValue node || node.GetValueKind() != JsonValueKind.String)
        {
            throw new ToolArgumentException(problem);
        }

        var value = node.GetValue<string>();
        var characters = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            // Lengths count Unicode characters, not UTF-16 code units, as the API's do.
            if (++characters > maxCharacters)
            {
                throw new ToolArgumentException(problem);
            }
        }

        return characters == 0 ? throw new ToolArgumentException(problem) : value;
    }

    /// <summary>An optional integer from <paramref name="min"/> to <paramref name="max"/>; absent or null is the default.</summary>
    /// <remarks>
    /// An integer is any integral JSON number, however it is spelled (<c>3</c>, <c>3.0</c>, <c>30e-1</c>), as JSON Schema
    /// and M4-2's validator read <c>integer</c>. The text is read exactly, so a fraction is never rounded away.
    /// </remarks>
    /// <exception cref="ToolArgumentException">It is not an integral number, or is out of range.</exception>
    public static int OptionalInt(JsonObject arguments, string name, int min, int max, int defaultValue)
    {
        var node = arguments[name];
        if (node is null)
        {
            return defaultValue;
        }

        // The JSON text is the one representation every number node has, whatever CLR value it wraps.
        return node.GetValueKind() == JsonValueKind.Number
            && TryReadIntegral(node.ToJsonString(), out var value)
            && value >= min && value <= max
            ? (int)value
            : throw new ToolArgumentException($"{name} must be an integer from {min} to {max}.");
    }

    /// <summary>Reads JSON number text whose value is an integer of at most 18 digits.</summary>
    private static bool TryReadIntegral(string number, out long value)
    {
        value = 0;
        var negative = number.StartsWith('-');
        var unsigned = negative ? number[1..] : number;
        var e = unsigned.IndexOfAny(['e', 'E']);
        var exponent = 0;
        if (e >= 0 && !int.TryParse(unsigned.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return false;
        }

        var mantissa = e >= 0 ? unsigned[..e] : unsigned;
        var point = mantissa.IndexOf('.', StringComparison.Ordinal);
        var whole = point >= 0 ? mantissa[..point] : mantissa;
        var digits = whole + (point >= 0 ? mantissa[(point + 1)..] : "");
        // How many of the digits come before the decimal point once the exponent is applied.
        var integerDigits = (long)whole.Length + exponent;
        var significant = digits.TrimStart('0');
        integerDigits -= digits.Length - significant.Length;
        significant = significant.TrimEnd('0');
        if (significant.Length == 0)
        {
            return true;
        }

        if (significant.Length > integerDigits || integerDigits > 18)
        {
            return false;
        }

        value = long.Parse(significant, CultureInfo.InvariantCulture);
        for (var i = significant.Length; i < integerDigits; i++)
        {
            value *= 10;
        }

        value = negative ? -value : value;
        return true;
    }
}
