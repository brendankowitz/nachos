using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>delete_conclusions</c> (D8, spec §11.10): stages conclusions for tombstoning, each with its <c>reason</c>:
/// <c>outdated</c> (a newer conclusion replaces it) or <c>superseded</c> (a newer one says the same, better). One specialist
/// run stages at most <see cref="DreamOptions.MaxDeletionsPerSpecialist"/> distinct conclusions.
/// </summary>
/// <remarks>
/// The whole call is checked before anything is staged: every id must be a live conclusion of the dream's collection that
/// the dream's policy shows, and the run's cap must hold. A violation is answered with
/// <see cref="BoundDialecticTool.ErrorResult"/> naming the offending argument or id, and nothing of the call is staged. The
/// reason is checked, not stored: the tombstone is the change. Nothing is written here: the run's fenced commit tombstones
/// what is still in the collection, with the support cascade (D27). Bound to one run's <see cref="DreamStagedChanges"/>.
/// </remarks>
public sealed class DeleteConclusionsTool : AIFunction
{
    private static readonly string[] Reasons = ["outdated", "superseded"];

    private static readonly JsonElement Schema = JsonElement.Parse(
        """
        {"type":"object","properties":{"items":{"type":"array","minItems":1,"items":{"type":"object","properties":{"id":{"type":"string","description":"The id of the conclusion to delete."},"reason":{"type":"string","enum":["outdated","superseded"],"description":"outdated when a newer conclusion replaces it; superseded when a newer one says the same, better."}},"required":["id","reason"],"additionalProperties":false}}},"required":["items"],"additionalProperties":false}
        """);

    private readonly ConclusionService _conclusions;
    private readonly DreamAgentContext _context;
    private readonly DreamStagedChanges _staged;
    private readonly int _maxDeletions;

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDeletions"/>, the run's cap, is less than 1.</exception>
    public DeleteConclusionsTool(ConclusionService conclusions, DreamAgentContext context, DreamStagedChanges staged, int maxDeletions)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDeletions, 1);
        _conclusions = conclusions;
        _context = context;
        _staged = staged;
        _maxDeletions = maxDeletions;
    }

    public override string Name => DreamToolNames.DeleteConclusions;

    public override string Description =>
        $"Deletes conclusions that are outdated (a newer conclusion replaces them) or superseded (a newer one says the same, "
        + $"better), each with its reason. At most {_maxDeletions} conclusions in this task. The deletions are saved when you finish.";

    public override JsonElement JsonSchema => Schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string[] ids;
        try
        {
            ids = [.. Items(arguments).Select(Read).Distinct(StringComparer.Ordinal)];
            var staged = _staged.TombstonedConclusionIds;
            if (staged.Count + ids.Count(id => !staged.Contains(id, StringComparer.Ordinal)) > _maxDeletions)
            {
                throw new ToolArgumentException(
                    $"At most {_maxDeletions} conclusions can be deleted in this task, and {staged.Count} already are.");
            }

            await RequireLiveAsync(ids, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolArgumentException ex)
        {
            return BoundDialecticTool.ErrorResult(ex.Message);
        }

        _staged.Tombstone(ids);
        return new JsonObject { ["staged"] = ids.Length }.ToJsonString();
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

    /// <returns>The id of a valid item.</returns>
    /// <exception cref="ToolArgumentException">The item has no id, or its reason is not one of <see cref="Reasons"/>.</exception>
    private static string Read(JsonObject item)
    {
        ToolArguments.RejectUnknown(item, "id", "reason");
        if (item["id"] is not JsonValue id || id.GetValueKind() != JsonValueKind.String || id.GetValue<string>().Length == 0)
        {
            throw new ToolArgumentException("id must be a conclusion id.");
        }

        return item["reason"] is JsonValue reason && reason.GetValueKind() == JsonValueKind.String
            && Reasons.Contains(reason.GetValue<string>(), StringComparer.Ordinal)
            ? id.GetValue<string>()
            : throw new ToolArgumentException($"reason must be one of {string.Join(", ", Reasons)}.");
    }

    /// <exception cref="ToolArgumentException">An id is not a live conclusion of the collection that the policy shows.</exception>
    private async Task RequireLiveAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        foreach (var id in ids)
        {
            var conclusion = await _conclusions.GetAsync(_context.WorkspaceName, _context.Policy, id, ct).ConfigureAwait(false);
            if (conclusion is null || conclusion.ObserverName != _context.ObserverName || conclusion.ObservedName != _context.ObservedName)
            {
                throw new ToolArgumentException($"id: '{id}' is not a live conclusion of this memory.");
            }
        }
    }
}
