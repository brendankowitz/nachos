using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>create_inductive_conclusions</c> (D8, spec §11.10): stages patterns (level <see cref="ConclusionLevel.Inductive"/>),
/// each shown by at least two different source conclusions, with a <c>pattern_type</c> (<c>preference</c>,
/// <c>behavior</c>, <c>personality</c>, <c>tendency</c> or <c>correlation</c>) and a <c>confidence</c> (<c>high</c>,
/// <c>medium</c> or <c>low</c>), stored in the conclusion's internal metadata as <c>pattern_type</c> and as
/// <c>confidence</c> 0.9, 0.6 or 0.3.
/// </summary>
/// <remarks>
/// The whole call is checked before anything is staged: every source must be a live conclusion of the dream's collection
/// that the dream's policy shows. A violation is answered with <see cref="BoundDialecticTool.ErrorResult"/> naming the
/// offending argument or id, so the model can correct the call, and nothing of the call is staged. Nothing is written here:
/// the run's fenced commit re-resolves every source and writes what survives (D27). Bound to one run's
/// <see cref="DreamStagedChanges"/>; only argument errors become results, and every other exception propagates.
/// </remarks>
public sealed class CreateInductiveConclusionsTool : AIFunction
{
    // The API's bound on a conclusion's content, so a dream never stores what the API would reject.
    private const int MaxContentCharacters = 65_535;

    private static readonly PromptTemplate Prompt = DreamAgentLoop.Prompt(DreamAgentLoop.InductionAgent);

    private static readonly JsonElement Schema = JsonElement.Parse(
        """
        {"type":"object","properties":{"items":{"type":"array","minItems":1,"items":{"type":"object","properties":{"content":{"type":"string","minLength":1,"description":"The pattern, as one plain sentence about the observed peer."},"source_ids":{"type":"array","minItems":2,"items":{"type":"string"},"description":"The ids of at least two different conclusions that show the pattern."},"pattern_type":{"type":"string","enum":["preference","behavior","personality","tendency","correlation"]},"confidence":{"type":"string","enum":["high","medium","low"]}},"required":["content","source_ids","pattern_type","confidence"],"additionalProperties":false}}},"required":["items"],"additionalProperties":false}
        """);

    private readonly ConclusionService _conclusions;
    private readonly DreamAgentContext _context;
    private readonly DreamStagedChanges _staged;

    public CreateInductiveConclusionsTool(ConclusionService conclusions, DreamAgentContext context, DreamStagedChanges staged)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(staged);
        _conclusions = conclusions;
        _context = context;
        _staged = staged;
    }

    private enum PatternType
    {
        Preference,
        Behavior,
        Personality,
        Tendency,
        Correlation,
    }

    public override string Name => DreamToolNames.CreateInductiveConclusions;

    public override string Description =>
        "Records patterns that several conclusions share, each naming at least two different source conclusion ids, a "
        + "pattern_type and a confidence. The conclusions are saved when you finish.";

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

    /// <exception cref="ToolArgumentException">The item is not a valid pattern.</exception>
    private NewConclusion Read(JsonObject item)
    {
        ToolArguments.RejectUnknown(item, "content", "source_ids", "pattern_type", "confidence");
        var content = ToolArguments.RequiredString(item, "content", MaxContentCharacters);
        var patternType = Text(item, "pattern_type") switch
        {
            "preference" => PatternType.Preference,
            "behavior" => PatternType.Behavior,
            "personality" => PatternType.Personality,
            "tendency" => PatternType.Tendency,
            "correlation" => PatternType.Correlation,
            _ => throw new ToolArgumentException("pattern_type must be one of preference, behavior, personality, tendency, correlation."),
        };
        double confidence = Text(item, "confidence") switch
        {
            "high" => 0.9,
            "medium" => 0.6,
            "low" => 0.3,
            _ => throw new ToolArgumentException("confidence must be one of high, medium, low."),
        };
        if (item["source_ids"] is not JsonArray sources
            || !sources.All(id => id is JsonValue value && value.GetValueKind() == JsonValueKind.String))
        {
            throw new ToolArgumentException("source_ids must be an array of conclusion ids.");
        }

        string[] sourceIds = [.. sources.Select(id => id!.GetValue<string>()).Distinct(StringComparer.Ordinal)];
        if (sourceIds.Length < 2)
        {
            throw new ToolArgumentException("source_ids must name at least two different conclusions.");
        }

        return new NewConclusion(
            _context.ObserverName,
            _context.ObservedName,
            SessionName: null,
            ConclusionLevel.Inductive,
            content,
            Embedding: null,
            sourceIds,
            new JsonObject
            {
                ["prompt_id"] = Prompt.Id,
                ["prompt_version"] = Prompt.Version,
                ["pattern_type"] = WireName(patternType),
                ["confidence"] = confidence,
            });
    }

    private static string WireName(PatternType type) => type switch
    {
        PatternType.Preference => "preference",
        PatternType.Behavior => "behavior",
        PatternType.Personality => "personality",
        PatternType.Tendency => "tendency",
        PatternType.Correlation => "correlation",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown pattern type."),
    };

    private static string? Text(JsonObject item, string name) =>
        item[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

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
