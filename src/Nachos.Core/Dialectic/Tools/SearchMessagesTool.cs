using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Search;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>search_messages</c>: the messages the observer saw that best match a query, by meaning and by words (D8), best first.
/// </summary>
/// <remarks>
/// Messages are read in the observer's perspective (<see cref="MessageSearchScope.PeerPerspective"/>) under the request
/// policy, never workspace-wide. Without an embedding generator the search is lexical only, as on the search routes.
/// </remarks>
public sealed class SearchMessagesTool(HybridSearchService search) : IDialecticTool
{
    private const int MaxQueryCharacters = 1_000;
    private const int MaxLimit = 25;
    private const int DefaultLimit = 10;

    public string Name => DialecticToolNames.SearchMessages;

    public string Description =>
        "Searches the messages the observer saw, in any session, for those that best match the query by meaning and by "
        + "words, best first. Each result has its id, session, sender, creation time and content.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":1000,"description":"What to look for, in natural language."},"limit":{"type":"integer","minimum":1,"maximum":25,"default":10,"description":"How many messages to return."}},"required":["query"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "query", "limit");
        var query = ToolArguments.RequiredString(arguments, "query", MaxQueryCharacters);
        var limit = ToolArguments.OptionalInt(arguments, "limit", 1, MaxLimit, DefaultLimit);

        var request = new MessageSearchRequest(context.WorkspaceName, new MessageSearchScope.PeerPerspective(context.ObserverName), null);
        return new ToolResult([], await search.SearchAsync(request, query, limit, context.Policy, ct).ConfigureAwait(false));
    }
}
