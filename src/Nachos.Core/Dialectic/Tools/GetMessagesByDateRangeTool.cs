using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Search;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>get_messages_by_date_range</c>: the messages the observer saw that were created inside a time window, oldest first
/// unless asked otherwise (D8).
/// </summary>
/// <remarks>
/// The window is <c>after &lt;= created_at &lt; before</c>; either end may be open, not both. Times are read as the
/// filter grammar reads <c>created_at</c>: ISO 8601, a date alone is UTC midnight and a time without an offset is UTC.
/// Messages are read in the observer's perspective under the request policy.
/// </remarks>
public sealed class GetMessagesByDateRangeTool(HybridSearchService search) : IDialecticTool
{
    private const int MaxLimit = 25;
    private const int DefaultLimit = 10;

    public string Name => DialecticToolNames.GetMessagesByDateRange;

    public string Description =>
        "Lists the messages the observer saw that were created in a time window, at or after 'after' and before 'before', "
        + "oldest first unless newest_first is true. Give at least one of after and before. Each result has its id, "
        + "session, sender, creation time and content.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"after":{"type":"string","description":"The earliest creation time to include, ISO 8601, such as 2026-01-31 or 2026-01-31T09:30:00Z."},"before":{"type":"string","description":"The creation time to stop before, ISO 8601."},"limit":{"type":"integer","minimum":1,"maximum":25,"default":10,"description":"How many messages to return."},"newest_first":{"type":"boolean","default":false,"description":"Return the newest messages of the window first."}},"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "after", "before", "limit", "newest_first");
        var (after, before) = ReadWindow(arguments);
        var limit = ToolArguments.OptionalInt(arguments, "limit", 1, MaxLimit, DefaultLimit);
        var newestFirst = OptionalBool(arguments, "newest_first");

        var request = new MessageSearchRequest(context.WorkspaceName, new MessageSearchScope.PeerPerspective(context.ObserverName), null);
        var found = await search.ListAsync(request, new MessageWindow.Time(after, before, newestFirst), limit, context.Policy, ct)
            .ConfigureAwait(false);
        return new ToolResult([], found);
    }

    /// <summary>The <c>after</c> and <c>before</c> arguments: at least one, and <c>after</c> earlier than <c>before</c>.</summary>
    /// <exception cref="ToolArgumentException">Neither is given, one is not an ISO 8601 time, or the window is empty.</exception>
    internal static (DateTimeOffset? After, DateTimeOffset? Before) ReadWindow(JsonObject arguments)
    {
        var after = OptionalInstant(arguments, "after");
        var before = OptionalInstant(arguments, "before");
        if (after is null && before is null)
        {
            throw new ToolArgumentException("Give after, before or both.");
        }

        return after >= before ? throw new ToolArgumentException("after must be earlier than before.") : (after, before);
    }

    /// <summary>An optional ISO 8601 date or date-time, read as the filter grammar reads <c>created_at</c>; absent or null is null.</summary>
    private static DateTimeOffset? OptionalInstant(JsonObject arguments, string name)
    {
        var node = arguments[name];
        if (node is null)
        {
            return null;
        }

        var problem = $"{name} must be an ISO 8601 date or date-time, such as 2026-01-31 or 2026-01-31T09:30:00Z.";
        if (node.GetValueKind() != JsonValueKind.String)
        {
            throw new ToolArgumentException(problem);
        }

        try
        {
            // One parser for every created_at the API accepts, so a tool reads a time exactly as a filter would.
            return FilterParser.Parse(new JsonObject { ["created_at"] = node.GetValue<string>() }, ResourceKind.Message)
                is FilterNode.Field { Value: { } instant }
                ? instant.GetValue<DateTimeOffset>()
                : throw new ToolArgumentException(problem);
        }
        catch (NachosValidationException)
        {
            throw new ToolArgumentException(problem);
        }
    }

    private static bool OptionalBool(JsonObject arguments, string name) => arguments[name] switch
    {
        null => false,
        var node when node.GetValueKind() is JsonValueKind.True => true,
        var node when node.GetValueKind() is JsonValueKind.False => false,
        _ => throw new ToolArgumentException($"{name} must be true or false."),
    };
}
