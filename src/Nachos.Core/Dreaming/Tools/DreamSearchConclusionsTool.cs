using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// The dream agents' <c>search_conclusions</c>: the M4 <see cref="SearchConclusionsTool"/>, unchanged, over the
/// observer→observed collection under the run's policy. It is never narrowed to a dream's session scope (D29).
/// </summary>
public sealed class DreamSearchConclusionsTool(ConclusionService conclusions) : IDialecticTool
{
    private readonly SearchConclusionsTool _inner = new(conclusions);

    public string Name => DreamToolNames.SearchConclusions;

    public string Description =>
        "Searches every conclusion drawn about the peer, in any session, for those closest in meaning to the query, closest "
        + "first. Each result has its id, level, content, creation time and the session it was stated in.";

    public JsonElement ParametersSchema => _inner.ParametersSchema;

    public Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct) =>
        _inner.InvokeAsync(context, arguments, ct);
}
