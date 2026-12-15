using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Search;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>grep_messages</c>: the newest messages the observer saw whose content contains a text, compared literally and
/// case-insensitively (D8).
/// </summary>
/// <remarks>
/// The match is the filter grammar's <see cref="FilterOp.IContains"/>: a substring with no wildcard or pattern syntax, so
/// <c>%</c>, <c>_</c> and <c>[x]</c> match themselves. Messages are read in the observer's perspective under the request
/// policy.
/// </remarks>
public sealed class GrepMessagesTool(HybridSearchService search) : IDialecticTool
{
    private const int MaxTextCharacters = 200;
    private const int MaxLimit = 25;
    private const int DefaultLimit = 10;

    public string Name => DialecticToolNames.GrepMessages;

    public string Description =>
        "Finds the messages the observer saw whose content contains the exact text, ignoring case, newest first. The text "
        + "is matched literally: no wildcards or patterns. Each result has its id, session, sender, creation time and content.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"text":{"type":"string","minLength":1,"maxLength":200,"description":"The text to find, matched literally and ignoring case."},"limit":{"type":"integer","minimum":1,"maximum":25,"default":10,"description":"How many messages to return."}},"required":["text"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "text", "limit");
        var text = ToolArguments.RequiredString(arguments, "text", MaxTextCharacters);
        var limit = ToolArguments.OptionalInt(arguments, "limit", 1, MaxLimit, DefaultLimit);

        var request = new MessageSearchRequest(context.WorkspaceName, new MessageSearchScope.PeerPerspective(context.ObserverName),
            new FilterNode.Field(FilterColumns.Content, FilterOp.IContains, JsonValue.Create(text)));
        var found = await search.ListAsync(request, new MessageWindow.Time(null, null, NewestFirst: true), limit, context.Policy, ct)
            .ConfigureAwait(false);
        return new ToolResult([], found);
    }
}
