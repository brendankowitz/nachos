using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>get_recent_conclusions</c>: the newest conclusions the observer holds about the observed peer, optionally of one
/// level. When the dream is scoped to a session (D29), <paramref name="sessionName"/>, only what was stated in it.
/// </summary>
public sealed class GetRecentConclusionsTool(ConclusionService conclusions, string? sessionName) : IDialecticTool
{
    private const int MaxLimit = 50;
    private const int DefaultLimit = 20;

    public string Name => DreamToolNames.GetRecentConclusions;

    public string Description =>
        "Lists the newest conclusions drawn about the peer, newest first, optionally only those of one level. Each result has "
        + "its id, level, content, creation time and the session it was stated in. When the dream is scoped to a session, "
        + "only conclusions stated in that session are listed.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":50,"default":20,"description":"How many conclusions to return."},"level":{"type":"string","enum":["explicit","deductive","inductive","contradiction"],"description":"Only conclusions of this level."}},"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "limit", "level");
        var limit = ToolArguments.OptionalInt(arguments, "limit", 1, MaxLimit, DefaultLimit);
        var level = Level(arguments);

        // The scope narrows the policy itself, so it can only hide more (D29): under a scope, a conclusion is the session's
        // when the policy can attribute it to the session, which only an explicit conclusion stated there is.
        var scoped = sessionName is null ? context : context with { Policy = context.Policy.Narrow([sessionName]) };
        var filter = ConclusionCollection.Filter(context.ObserverName, context.ObservedName,
            level is null ? null : new FilterNode.Field(FilterColumns.Level, FilterOp.Eq, JsonValue.Create(level)));
        var newest = await conclusions.ListAsync(context.WorkspaceName, scoped.Policy, filter,
            new PageRequest(Size: limit, Reverse: true), ct).ConfigureAwait(false);
        var projected = await ToolProjection.ProjectAsync(conclusions, scoped, newest.Items, ct).ConfigureAwait(false);
        return new ToolResult([.. projected.Select(p => p.Record with { SourceIds = p.SourceIds })], []);
    }

    /// <exception cref="ToolArgumentException"><c>level</c> is set but is not a level name.</exception>
    private static string? Level(JsonObject arguments)
    {
        string[] levels =
            [ConclusionLevelNames.Explicit, ConclusionLevelNames.Deductive, ConclusionLevelNames.Inductive, ConclusionLevelNames.Contradiction];
        return arguments["level"] switch
        {
            null => null,
            JsonValue value when value.GetValueKind() == JsonValueKind.String && levels.Contains(value.GetValue<string>()) =>
                value.GetValue<string>(),
            _ => throw new ToolArgumentException($"level must be one of {string.Join(", ", levels)}."),
        };
    }
}
