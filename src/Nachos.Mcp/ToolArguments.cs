using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;

namespace Nachos.Mcp;

/// <summary>
/// Refuses a call with an argument its tool does not declare, before the tool runs. The SDK would ignore the argument, and a
/// caller who misspelled a filter would take the answer for a filtered one. The tool's own input schema decides.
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
            RefuseUndeclared(tool.ProtocolTool, arguments.Keys);
        }

        return next(request, cancellationToken);
    };

    private static void RefuseUndeclared(Tool tool, IEnumerable<string> names)
    {
        var declared = tool.InputSchema.GetProperty("properties");
        string[] unknown = [.. names.Where(name => !declared.TryGetProperty(name, out _))];
        if (unknown.Length > 0)
        {
            var more = unknown.Length > MaxNames ? $" and {unknown.Length - MaxNames} more" : "";
            throw new NachosValidationException(
                $"Unknown argument{(unknown.Length > 1 ? "s" : "")}: {string.Join(", ", unknown.Take(MaxNames).Select(Clean))}{more}.");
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
