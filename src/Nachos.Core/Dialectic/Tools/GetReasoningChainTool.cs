using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Memory;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>get_reasoning_chain</c>: a conclusion and what it rests on, what rests on it, or both, breadth-first to a depth, each
/// with the ids of its own readable premises.
/// </summary>
/// <remarks>
/// The walk never leaves the observer→observed collection or the request policy: a conclusion outside them is neither
/// returned, listed as a source, nor followed, in either direction. A conclusion the request cannot read is reported
/// exactly as a missing one, so the error discloses nothing. With <c>both</c> the premises come first, then the derived
/// conclusions; the walks share one set of visited conclusions and one cap.
/// </remarks>
public sealed class GetReasoningChainTool(ConclusionService conclusions) : IDialecticTool
{
    /// <summary>The most conclusions one chain returns, the requested one included.</summary>
    public const int MaxConclusions = 50;

    private const int MaxIdCharacters = 512;
    private const int MaxDepth = 5;
    private const int DefaultDepth = 3;
    private const string Premises = "premises";
    private const string Derived = "derived";
    private const string Both = "both";

    public string Name => DialecticToolNames.GetReasoningChain;

    public string Description =>
        "Returns a conclusion about the peer together with its reasoning chain, level by level, nearest first. By default the chain "
        + "is the conclusions it was drawn from; direction derived follows the conclusions drawn from it instead, and both gives "
        + "the premises and then the derived ones. Each result lists source_ids, the ids of the conclusions it rests on.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"conclusion_id":{"type":"string","minLength":1,"maxLength":512,"description":"The id of the conclusion to explain."},"depth":{"type":"integer","minimum":1,"maximum":5,"default":3,"description":"How many levels to follow in each direction."},"direction":{"type":"string","enum":["premises","derived","both"],"default":"premises","description":"premises: the conclusions it was drawn from. derived: the conclusions drawn from it. both: premises, then derived."}},"required":["conclusion_id"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "conclusion_id", "depth", "direction");
        var id = ToolArguments.RequiredString(arguments, "conclusion_id", MaxIdCharacters);
        var depth = ToolArguments.OptionalInt(arguments, "depth", 1, MaxDepth, DefaultDepth);
        var direction = ReadDirection(arguments);

        var root = await conclusions.GetAsync(context.WorkspaceName, context.Policy, id, ct).ConfigureAwait(false);
        if (root is null || root.ObserverName != context.ObserverName || root.ObservedName != context.ObservedName)
        {
            throw new ToolArgumentException($"No conclusion '{id}' is available.");
        }

        var chain = new List<ConclusionRecord> { root };
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.PublicId };
        // Every id the walk has authorized or rejected, so projecting the chain reads none of them again.
        var checkedIds = new Dictionary<string, bool>(StringComparer.Ordinal) { [root.PublicId] = true };
        if (direction is Premises or Both)
        {
            await WalkPremisesAsync(context, root, depth, chain, seen, checkedIds, ct).ConfigureAwait(false);
        }

        if (direction is Derived or Both)
        {
            await WalkDerivedAsync(context, root, depth, chain, seen, checkedIds, ct).ConfigureAwait(false);
        }

        var projected = await ToolProjection.ProjectKnownAsync(conclusions, context, chain, checkedIds, ct).ConfigureAwait(false);
        return new ToolResult([.. projected.Select(p => p.Record with { SourceIds = p.SourceIds })], []);
    }

    /// <summary>Appends to <paramref name="chain"/> the readable premises of <paramref name="root"/>, level by level.</summary>
    private async Task WalkPremisesAsync(
        DialecticToolContext context,
        ConclusionRecord root,
        int depth,
        List<ConclusionRecord> chain,
        HashSet<string> seen,
        Dictionary<string, bool> checkedIds,
        CancellationToken ct)
    {
        IReadOnlyList<ConclusionRecord> level = [root];
        for (var step = 0; step < depth && level.Count > 0 && chain.Count < MaxConclusions; step++)
        {
            var premiseIds = level.SelectMany(c => c.SourceIds).Where(seen.Add).ToList();
            var readable = await ToolProjection.ReadAuthorizedAsync(conclusions, context, premiseIds, ct).ConfigureAwait(false);
            foreach (var premiseId in premiseIds)
            {
                checkedIds[premiseId] = readable.ContainsKey(premiseId);
            }

            level = [.. premiseIds.Where(readable.ContainsKey).Select(p => readable[p]).Take(MaxConclusions - chain.Count)];
            chain.AddRange(level);
        }
    }

    /// <summary>
    /// Appends to <paramref name="chain"/> the readable conclusions drawn from <paramref name="root"/>, level by level: each
    /// level is what cites the one before. Every conclusion the reverse read returns is authorized as a premise is.
    /// </summary>
    private async Task WalkDerivedAsync(
        DialecticToolContext context,
        ConclusionRecord root,
        int depth,
        List<ConclusionRecord> chain,
        HashSet<string> seen,
        Dictionary<string, bool> checkedIds,
        CancellationToken ct)
    {
        IReadOnlyList<ConclusionRecord> level = [root];
        for (var step = 0; step < depth && level.Count > 0 && chain.Count < MaxConclusions; step++)
        {
            var derived = await conclusions.ListDerivedFromAsync(context.WorkspaceName, context.Policy, context.ObserverName,
                context.ObservedName, [.. level.Select(c => c.PublicId)], MaxConclusions, ct).ConfigureAwait(false);
            var derivedIds = derived.Select(c => c.PublicId).Where(seen.Add).ToList();
            var readable = await ToolProjection.ReadAuthorizedAsync(conclusions, context, derivedIds, ct).ConfigureAwait(false);
            foreach (var derivedId in derivedIds)
            {
                checkedIds[derivedId] = readable.ContainsKey(derivedId);
            }

            level = [.. derivedIds.Where(readable.ContainsKey).Select(d => readable[d]).Take(MaxConclusions - chain.Count)];
            chain.AddRange(level);
        }
    }

    private static string ReadDirection(JsonObject arguments)
    {
        var node = arguments["direction"];
        if (node is null)
        {
            return Premises;
        }

        return node is JsonValue value && value.TryGetValue<string>(out var direction) && direction is Premises or Derived or Both
            ? direction
            : throw new ToolArgumentException($"direction must be one of: {Premises}, {Derived}, {Both}.");
    }
}
