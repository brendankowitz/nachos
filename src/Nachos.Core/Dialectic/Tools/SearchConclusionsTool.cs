using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Core.Memory;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>search_conclusions</c>: the conclusions the observer holds about the observed peer that are semantically nearest
/// to a query, nearest first.
/// </summary>
public sealed class SearchConclusionsTool(ConclusionService conclusions) : IDialecticTool
{
    private const int MaxQueryCharacters = 1_000;
    private const int MaxTopK = 25;
    private const int DefaultTopK = 10;

    public string Name => DialecticToolNames.SearchConclusions;

    public string Description =>
        "Searches the conclusions already drawn about the peer for those closest in meaning to the query, closest first. "
        + "Each result has its id, level, content, creation time and the session it was stated in.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":1000,"description":"What to look for, in natural language."},"top_k":{"type":"integer","minimum":1,"maximum":25,"default":10,"description":"How many conclusions to return."}},"required":["query"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "query", "top_k");
        var query = ToolArguments.RequiredString(arguments, "query", MaxQueryCharacters);
        var topK = ToolArguments.OptionalInt(arguments, "top_k", 1, MaxTopK, DefaultTopK);

        var found = await conclusions.QueryAsync(context.WorkspaceName, context.Policy, query, topK, maxDistance: null,
            ConclusionCollection.Filter(context.ObserverName, context.ObservedName), ct).ConfigureAwait(false);
        var projected = await ToolProjection.ProjectAsync(conclusions, context, found, ct).ConfigureAwait(false);
        return new ToolResult([.. projected.Select(p => p.Record with { SourceIds = p.SourceIds })], []);
    }
}
