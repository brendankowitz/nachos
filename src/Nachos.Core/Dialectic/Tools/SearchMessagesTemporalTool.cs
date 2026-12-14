using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Search;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>search_messages_temporal</c>: as <c>search_messages</c>, but only among the messages created inside a time window (D8).
/// </summary>
/// <remarks>
/// The window is read as <c>get_messages_by_date_range</c> reads it and applied as <c>created_at</c> <c>gte</c>/<c>lt</c>
/// filter nodes, so the store narrows the candidates before ranking. Messages are read in the observer's perspective
/// under the request policy.
/// </remarks>
public sealed class SearchMessagesTemporalTool(HybridSearchService search) : IDialecticTool
{
    private const int MaxQueryCharacters = 1_000;
    private const int MaxLimit = 25;
    private const int DefaultLimit = 10;

    public string Name => DialecticToolNames.SearchMessagesTemporal;

    public string Description =>
        "Searches the messages the observer saw that were created in a time window, at or after 'after' and before "
        + "'before', for those that best match the query by meaning and by words, best first. Give at least one of after "
        + "and before. Each result has its id, session, sender, creation time and content.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":1000,"description":"What to look for, in natural language."},"after":{"type":"string","description":"The earliest creation time to include, ISO 8601, such as 2026-01-31 or 2026-01-31T09:30:00Z."},"before":{"type":"string","description":"The creation time to stop before, ISO 8601."},"limit":{"type":"integer","minimum":1,"maximum":25,"default":10,"description":"How many messages to return."}},"required":["query"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "query", "after", "before", "limit");
        var query = ToolArguments.RequiredString(arguments, "query", MaxQueryCharacters);
        var (after, before) = GetMessagesByDateRangeTool.ReadWindow(arguments);
        var limit = ToolArguments.OptionalInt(arguments, "limit", 1, MaxLimit, DefaultLimit);

        List<FilterNode> window = [];
        if (after is { } from)
        {
            window.Add(new FilterNode.Field(FilterColumns.CreatedAt, FilterOp.Gte, JsonValue.Create(from)));
        }

        if (before is { } until)
        {
            window.Add(new FilterNode.Field(FilterColumns.CreatedAt, FilterOp.Lt, JsonValue.Create(until)));
        }

        var request = new MessageSearchRequest(context.WorkspaceName, new MessageSearchScope.PeerPerspective(context.ObserverName),
            window is [var single] ? single : new FilterNode.And(window));
        return new ToolResult([], await search.SearchAsync(request, query, limit, context.Policy, ct).ConfigureAwait(false));
    }
}
