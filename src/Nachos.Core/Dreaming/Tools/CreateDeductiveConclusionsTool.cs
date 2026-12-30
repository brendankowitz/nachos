using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>create_deductive_conclusions</c> (D8, spec §11.10): stages conclusions that follow necessarily from existing ones
/// (<c>kind</c> <c>deductive</c>, level <see cref="ConclusionLevel.Deductive"/>) and recorded contradictions between them
/// (<c>contradiction</c>, level <see cref="ConclusionLevel.Contradiction"/>), each from at least one source conclusion.
/// </summary>
/// <remarks>
/// The whole call is checked before anything is staged: every source must be a live conclusion of the dream's collection
/// that the dream's policy shows. A violation is answered with <see cref="BoundDialecticTool.ErrorResult"/> naming the
/// offending argument or id, so the model can correct the call, and nothing of the call is staged. Nothing is written here:
/// the run's fenced commit re-resolves every source and writes what survives (D27). Bound to one run's
/// <see cref="DreamStagedChanges"/>; only argument errors become results, and every other exception propagates.
/// </remarks>
public sealed class CreateDeductiveConclusionsTool : AIFunction
{
    // The API's bound on a conclusion's content, so a dream never stores what the API would reject.
    private const int MaxContentCharacters = 65_535;

    private static readonly PromptTemplate Prompt = DreamAgentLoop.Prompt(DreamAgentLoop.DeductionAgent);

    private static readonly JsonElement Schema = JsonElement.Parse(
        """
        {"type":"object","properties":{"items":{"type":"array","minItems":1,"items":{"type":"object","properties":{"content":{"type":"string","minLength":1,"description":"The conclusion, as one plain sentence about the observed peer."},"source_ids":{"type":"array","minItems":1,"items":{"type":"string"},"description":"The ids of the conclusions it follows from."},"kind":{"type":"string","enum":["deductive","contradiction"],"description":"deductive for a conclusion that follows necessarily; contradiction for sources that cannot all be true."}},"required":["content","source_ids","kind"],"additionalProperties":false}}},"required":["items"],"additionalProperties":false}
        """);

    private readonly ConclusionService _conclusions;
    private readonly DreamAgentContext _context;
    private readonly DreamStagedChanges _staged;

    public CreateDeductiveConclusionsTool(ConclusionService conclusions, DreamAgentContext context, DreamStagedChanges staged)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(staged);
        _conclusions = conclusions;
        _context = context;
        _staged = staged;
    }

    public override string Name => DreamToolNames.CreateDeductiveConclusions;

    public override string Description =>
        "Records conclusions that follow necessarily from conclusions the memory holds, each naming at least one source "
        + "conclusion id; with kind contradiction, records that its sources cannot all be true. The conclusions are saved "
        + "when you finish.";

    public override JsonElement JsonSchema => Schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        List<NewConclusion> created;
        try
        {
            created = [.. Items(arguments).Select(Read)];
            await RequireLiveAsync(created.SelectMany(c => c.SourceIds), cancellationToken).ConfigureAwait(false);
            if (created.SelectMany(c => c.SourceIds).Intersect(_staged.TombstonedConclusionIds, StringComparer.Ordinal).FirstOrDefault()
                is { } deleted)
            {
                throw new ToolArgumentException($"source_ids: '{deleted}' is being deleted in this task, so it cannot be a source.");
            }
        }
        catch (ToolArgumentException ex)
        {
            return BoundDialecticTool.ErrorResult(ex.Message);
        }

        _staged.Create(created);
        return new JsonObject { ["staged"] = created.Count }.ToJsonString();
    }

    /// <exception cref="ToolArgumentException">The arguments are not one non-empty array of objects named <c>items</c>.</exception>
    private static IEnumerable<JsonObject> Items(AIFunctionArguments arguments)
    {
        var input = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            input[name] = value is null
                ? null
                : JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions.GetTypeInfo(value.GetType()));
        }

        ToolArguments.RejectUnknown(input, "items");
        return input["items"] is JsonArray { Count: > 0 } items && items.All(item => item is JsonObject)
            ? items.Select(item => item!.AsObject())
            : throw new ToolArgumentException("items must be a non-empty array of objects.");
    }

    /// <exception cref="ToolArgumentException">The item is not a valid conclusion.</exception>
    private NewConclusion Read(JsonObject item)
    {
        ToolArguments.RejectUnknown(item, "content", "source_ids", "kind");
        var content = ToolArguments.RequiredString(item, "content", MaxContentCharacters);
        var level = item["kind"] is JsonValue kind && kind.GetValueKind() == JsonValueKind.String
            ? kind.GetValue<string>() switch
            {
                "deductive" => ConclusionLevel.Deductive,
                "contradiction" => ConclusionLevel.Contradiction,
                _ => (ConclusionLevel?)null,
            }
            : null;
        if (level is null)
        {
            throw new ToolArgumentException("kind must be one of deductive, contradiction.");
        }

        if (item["source_ids"] is not JsonArray sources
            || !sources.All(id => id is JsonValue value && value.GetValueKind() == JsonValueKind.String))
        {
            throw new ToolArgumentException("source_ids must be an array of conclusion ids.");
        }

        string[] sourceIds = [.. sources.Select(id => id!.GetValue<string>()).Distinct(StringComparer.Ordinal)];
        if (sourceIds.Length == 0)
        {
            throw new ToolArgumentException("source_ids must name at least one conclusion.");
        }

        return new NewConclusion(
            _context.ObserverName,
            _context.ObservedName,
            SessionName: null,
            level.Value,
            content,
            Embedding: null,
            sourceIds,
            new JsonObject { ["prompt_id"] = Prompt.Id, ["prompt_version"] = Prompt.Version });
    }

    /// <exception cref="ToolArgumentException">An id is not a live conclusion of the collection that the policy shows.</exception>
    private async Task RequireLiveAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var conclusion = await _conclusions.GetAsync(_context.WorkspaceName, _context.Policy, id, ct).ConfigureAwait(false);
            if (conclusion is null || conclusion.ObserverName != _context.ObserverName || conclusion.ObservedName != _context.ObservedName)
            {
                throw new ToolArgumentException($"source_ids: '{id}' is not a live conclusion of this memory.");
            }
        }
    }
}
