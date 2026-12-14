using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Memory;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>get_reasoning_chain</c>: a conclusion and the premises it was drawn from, breadth-first to a depth, each with the
/// ids of its own readable premises.
/// </summary>
/// <remarks>
/// The walk never leaves the observer→observed collection or the request policy: a premise outside them is neither
/// returned, listed as a source, nor followed. A conclusion the request cannot read is reported exactly as a missing
/// one, so the error discloses nothing.
/// </remarks>
public sealed class GetReasoningChainTool(ConclusionService conclusions) : IDialecticTool
{
    /// <summary>The most conclusions one chain returns, the requested one included.</summary>
    public const int MaxConclusions = 50;

    private const int MaxIdCharacters = 512;
    private const int MaxDepth = 5;
    private const int DefaultDepth = 3;

    public string Name => DialecticToolNames.GetReasoningChain;

    public string Description =>
        "Returns a conclusion about the peer followed by the conclusions it was drawn from, level by level, nearest first. "
        + "Each result lists source_ids, the ids of the conclusions it rests on.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"conclusion_id":{"type":"string","minLength":1,"maxLength":512,"description":"The id of the conclusion to explain."},"depth":{"type":"integer","minimum":1,"maximum":5,"default":3,"description":"How many levels of premises to follow."}},"required":["conclusion_id"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "conclusion_id", "depth");
        var id = ToolArguments.RequiredString(arguments, "conclusion_id", MaxIdCharacters);
        var depth = ToolArguments.OptionalInt(arguments, "depth", 1, MaxDepth, DefaultDepth);

        var root = await conclusions.GetAsync(context.WorkspaceName, context.Policy, id, ct).ConfigureAwait(false);
        if (root is null || root.ObserverName != context.ObserverName || root.ObservedName != context.ObservedName)
        {
            throw new ToolArgumentException($"No conclusion '{id}' is available.");
        }

        var chain = new List<ConclusionRecord> { root };
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.PublicId };
        // Every id the walk has authorized or rejected, so projecting the chain reads none of them again.
        var checkedIds = new Dictionary<string, bool>(StringComparer.Ordinal) { [root.PublicId] = true };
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

        var projected = await ToolProjection.ProjectKnownAsync(conclusions, context, chain, checkedIds, ct).ConfigureAwait(false);
        return new ToolResult([.. projected.Select(p => p.Record with { SourceIds = p.SourceIds })], []);
    }
}
