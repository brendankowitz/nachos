using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;

namespace Nachos.Mcp;

/// <summary>
/// Refuses a call with an argument its tool does not declare, before the tool runs. The SDK would ignore the argument, and a
/// caller who misspelled a filter would take the answer for a filtered one. The tool's own input schema decides, also for the
/// entries of a list whose schema accepts nothing else.
/// </summary>
internal static class ToolArguments
{
    private const int MaxNames = 3;
    private const int MaxNameLength = 40;

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => (request, cancellationToken) =>
    {
        // Without a match the tool is unknown or hidden, and the SDK answers the same for both, whatever the arguments.
        if (request.MatchedPrimitive is McpServerTool tool && request.Params.Arguments is { } arguments)
        {
            string[] unknown = [.. Undeclared(tool.ProtocolTool.InputSchema, arguments, "")];
            if (unknown.Length > 0)
            {
                var more = unknown.Length > MaxNames ? $" and {unknown.Length - MaxNames} more" : "";
                throw new NachosValidationException(
                    $"Unknown argument{(unknown.Length > 1 ? "s" : "")}: {string.Join(", ", unknown.Take(MaxNames))}{more}.");
            }
        }

        return next(request, cancellationToken);
    };

    /// <param name="schema">The schema of an object that accepts its declared members only.</param>
    /// <param name="members">The members the caller gave.</param>
    /// <param name="path">Where the object is, for the message: <c>messages.0.</c>, or nothing for the arguments themselves.</param>
    private static IEnumerable<string> Undeclared(JsonElement schema, IEnumerable<KeyValuePair<string, JsonElement>> members, string path)
    {
        var declared = schema.GetProperty("properties");
        foreach (var (name, value) in members)
        {
            if (!declared.TryGetProperty(name, out var member))
            {
                yield return path + Clean(name);
            }
            else if (value.ValueKind == JsonValueKind.Array && member.TryGetProperty("items", out var entry) &&
                entry.TryGetProperty("additionalProperties", out var others) && others.ValueKind == JsonValueKind.False)
            {
                foreach (var (index, item) in value.EnumerateArray().Index().Where(item => item.Item.ValueKind == JsonValueKind.Object))
                {
                    var inner = item.EnumerateObject().Select(property => KeyValuePair.Create(property.Name, property.Value));
                    foreach (var unknown in Undeclared(entry, inner, $"{path}{name}.{index}."))
                    {
                        yield return unknown;
                    }
                }
            }
        }
    }

    /// <summary>The caller's own text, so only its start, and only characters that names are made of.</summary>
    private static string Clean(string name)
    {
        var clean = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            if (clean.Length >= MaxNameLength)
            {
                return clean.Append("...").ToString();
            }

            clean.Append(Rune.IsLetterOrDigit(rune) || rune.Value is '_' or '-' or '.' ? rune.ToString() : "?");
        }

        return clean.Length > 0 ? clean.ToString() : "(empty)";
    }
}
