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
    /// <exception cref="ToolArgumentException">It is not an integer, or is out of range.</exception>
    public static int OptionalInt(JsonObject arguments, string name, int min, int max, int defaultValue)
    {
        var node = arguments[name];
        if (node is null)
        {
            return defaultValue;
        }

        // The JSON text is the one representation every number node has, whatever CLR value it wraps.
        return node.GetValueKind() == JsonValueKind.Number
            && int.TryParse(node.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            && value >= min && value <= max
            ? value
            : throw new ToolArgumentException($"{name} must be an integer from {min} to {max}.");
    }
}
