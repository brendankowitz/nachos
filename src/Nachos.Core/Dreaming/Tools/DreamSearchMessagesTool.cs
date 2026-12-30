using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Search;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// The dream agents' <c>search_messages</c>: the M4 <see cref="SearchMessagesTool"/>, unchanged, reading the messages the
/// observer saw under the run's policy, further narrowed to <paramref name="sessionName"/> when the dream is scoped to a
/// session (D29).
/// </summary>
public sealed class DreamSearchMessagesTool(HybridSearchService search, string? sessionName) : IDialecticTool
{
    private readonly SearchMessagesTool _inner = new(search);

    public string Name => DreamToolNames.SearchMessages;

    public string Description =>
        "Searches the messages the observer saw for those that best match the query, best first. Each result has its id, "
        + "session, sender, creation time and content. When the dream is scoped to a session, only that session's messages "
        + "are searched.";

    public JsonElement ParametersSchema => _inner.ParametersSchema;

    public Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        // The scope narrows the policy itself, so it can only hide more, never show what the policy hides (D29).
        return _inner.InvokeAsync(
            sessionName is null ? context : context with { Policy = context.Policy.Narrow([sessionName]) }, arguments, ct);
    }
}
