using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>delete_conclusions</c> (D8, spec §11.10): stages conclusions for tombstoning, each with its <c>reason</c>
/// (<c>outdated</c>: a newer conclusion replaces it; <c>superseded</c>: a newer one says the same, better) and its
/// <c>replaced_by</c>, the conclusion that replaces it (dream-evidence@2). One specialist run stages at most
/// <see cref="DreamOptions.MaxDeletionsPerSpecialist"/> distinct conclusions.
/// </summary>
/// <remarks>
/// <para>
/// The whole call is checked before anything is staged: every id must be a live conclusion of the dream's collection
/// that the dream's policy shows, and not one this run cited as evidence (a new conclusion's source,
/// a replacement or a card source); the run's
/// cap must hold; no target may read differently from what a read tool of this run showed in full; and every <c>replaced_by</c> must be another live conclusion of the collection that the policy
/// shows, of level <see cref="ConclusionLevel.Explicit"/> and with no source conclusions, created strictly after
/// its target, and not staged for deletion in this run (before, or as a target of the same call). A replacement that
/// is explicit and has no sources is never taken by the commit's support cascade, so the deletion cannot remove the
/// evidence it rests on. A violation is answered with <see cref="BoundDialecticTool.ErrorResult"/> naming the offending
/// argument or id, and nothing of the call is staged. The reason goes with the staged
/// deletion, and the commit records it.
/// </para>
/// <para>
/// The check proves that the replacement exists, as described, when the deletion is staged; it does not prove that the
/// replacement makes the target outdated. The fenced commit rechecks only
/// that the replacement is still live and that the target reads as it did when staged. Nothing is written here: the run's
/// fenced commit tombstones what is still in the collection, with the support cascade (D27). Bound to one run's
/// <see cref="DreamStagedChanges"/>.
/// </para>
/// </remarks>
public sealed class DeleteConclusionsTool : AIFunction
{
    private static readonly OrderedDictionary<string, DreamDeleteCause> Reasons = new(StringComparer.Ordinal)
    {
        ["outdated"] = DreamDeleteCause.Outdated,
        ["superseded"] = DreamDeleteCause.Superseded,
    };

    private static readonly JsonElement Schema = JsonElement.Parse(
        """
        {"type":"object","properties":{"items":{"type":"array","minItems":1,"items":{"type":"object","properties":{"id":{"type":"string","description":"The id of the conclusion to delete."},"reason":{"type":"string","enum":["outdated","superseded"],"description":"outdated when a newer conclusion replaces it; superseded when a newer one says the same, better."},"replaced_by":{"type":"string","description":"The id of the newer conclusion that replaces it: an explicit conclusion with no source conclusions of its own, and not deleted in this task."}},"required":["id","reason","replaced_by"],"additionalProperties":false}}},"required":["items"],"additionalProperties":false}
        """);

    private readonly ConclusionService _conclusions;
    private readonly DreamAgentContext _context;
    private readonly DreamStagedChanges _staged;
    private readonly int _maxDeletions;
    private readonly int _maxTargetsPerReplacement;

    /// <exception cref="ArgumentOutOfRangeException">A cap of the run is less than 1.</exception>
    public DeleteConclusionsTool(
        ConclusionService conclusions, DreamAgentContext context, DreamStagedChanges staged, int maxDeletions,
        int maxTargetsPerReplacement = DreamOptions.DefaultMaxTargetsPerReplacement)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDeletions, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTargetsPerReplacement, 1);
        _conclusions = conclusions;
        _context = context;
        _staged = staged;
        _maxDeletions = maxDeletions;
        _maxTargetsPerReplacement = maxTargetsPerReplacement;
    }

    public override string Name => DreamToolNames.DeleteConclusions;

    public override string Description =>
        "Deletes conclusions you have read in this task that are outdated (a newer conclusion replaces them) or superseded (a newer one says the same, "
        + "better), each with its reason and replaced_by: the id of the newer conclusion that replaces it, an explicit conclusion "
        + "(with no source conclusions of its own) and not deleted in this task. A conclusion you cite as a source, a "
        + $"replacement or a card source cannot be deleted in this task. At most {_maxDeletions} conclusions in this task, and "
        + $"at most {_maxTargetsPerReplacement} replaced by any one conclusion. The deletions are "
        + "saved when you finish.";

    public override JsonElement JsonSchema => Schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Deletion[] items;
        string[] ids;
        Dictionary<string, ConclusionRecord> targets;
        try
        {
            items = [.. Items(arguments).Select(Read)];
            ids = [.. items.Select(item => item.Id).Distinct(StringComparer.Ordinal)];
            var staged = _staged.TombstonedConclusionIds;
            if (staged.Count + ids.Count(id => !staged.Contains(id, StringComparer.Ordinal)) > _maxDeletions)
            {
                throw new ToolArgumentException(
                    $"At most {_maxDeletions} conclusions can be deleted in this task, and {staged.Count} already are.");
            }

            targets = await RequireEvidenceAsync(items, ids, cancellationToken).ConfigureAwait(false);
            RequireReplacementsWithinCap(items);
        }
        catch (ToolArgumentException ex)
        {
            return BoundDialecticTool.ErrorResult(ex.Message);
        }

        _staged.Tombstone([.. items.Select(item => new DreamTombstone(item.Id, item.ReplacedBy, targets[item.Id].Content) { Reason = item.Reason })]);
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

    /// <returns>The deletion item <paramref name="index"/> asks for.</returns>
    /// <exception cref="ToolArgumentException">
    /// The item has no id or no replaced_by, or its reason is not one of <see cref="Reasons"/>.
    /// </exception>
    private static Deletion Read(JsonObject item, int index)
    {
        ToolArguments.RejectUnknown(item, "id", "reason", "replaced_by");
        var id = RequiredId(item, "id", index);
        if (item["reason"] is not JsonValue reason || reason.GetValueKind() != JsonValueKind.String
            || !Reasons.TryGetValue(reason.GetValue<string>(), out var cause))
        {
            throw new ToolArgumentException($"items[{index}].reason must be one of {string.Join(", ", Reasons.Keys)}.");
        }

        return new Deletion(id, RequiredId(item, "replaced_by", index), cause);
    }

    /// <exception cref="ToolArgumentException">The item's <paramref name="name"/> is not a non-empty string.</exception>
    private static string RequiredId(JsonObject item, string name, int index) =>
        item[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Length > 0
            ? value.GetValue<string>()
            : throw new ToolArgumentException($"items[{index}].{name} must be a conclusion id.");

    /// <summary>No replacement may stand for more than the cap of targets, counting those staged before.</summary>
    /// <exception cref="ToolArgumentException">An item takes its replacement over the cap.</exception>
    private void RequireReplacementsWithinCap(Deletion[] items)
    {
        var counted = new HashSet<string>(_staged.TombstonedConclusionIds, StringComparer.Ordinal);
        var perReplacement = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < items.Length; index++)
        {
            var (id, replacedBy, _) = items[index];
            // A target staged before, or repeated, keeps its first replacement and is counted once.
            if (!counted.Add(id))
            {
                continue;
            }

            var targets = perReplacement.GetValueOrDefault(replacedBy, _staged.TargetsReplacedBy(replacedBy)) + 1;
            if (targets > _maxTargetsPerReplacement)
            {
                throw new ToolArgumentException(
                    $"items[{index}].replaced_by: '{replacedBy}' can replace at most {_maxTargetsPerReplacement} conclusions in this task.");
            }

            perReplacement[replacedBy] = targets;
        }
    }

    /// <summary>Checks every item's target and replacement (<see cref="DeleteConclusionsTool"/>); <paramref name="ids"/> are the call's targets.</summary>
    /// <returns>Each target as it reads now, by id.</returns>
    /// <exception cref="ToolArgumentException">An item breaks a rule; the message names the item, the argument and the id.</exception>
    private async Task<Dictionary<string, ConclusionRecord>> RequireEvidenceAsync(Deletion[] items, string[] ids, CancellationToken ct)
    {
        // One read per distinct id: a target can be another item's replacement, and ids repeat.
        var read = new Dictionary<string, ConclusionRecord?>(StringComparer.Ordinal);
        var targets = new Dictionary<string, ConclusionRecord>(StringComparer.Ordinal);
        // A conclusion the model got only the start of was not shown: it cannot judge what it did not see.
        var shown = _context.Reads.Conclusions.Where(c => !c.Shortened)
            .ToDictionary(c => c.Record.PublicId, c => c.Record.Content, StringComparer.Ordinal);
        for (var index = 0; index < items.Length; index++)
        {
            var (id, replacedBy, _) = items[index];
            if (_staged.CitedConclusionIds.Contains(id))
            {
                throw new ToolArgumentException(
                    $"items[{index}].id: '{id}' is cited in this task as a source, a replacement or a card source, so it cannot be deleted.");
            }

            var target = await FindAsync(id, read, ct).ConfigureAwait(false)
                ?? throw new ToolArgumentException($"items[{index}].id: '{id}' is not a live conclusion of this memory.");
            // The commit keeps a target whose text is not what is staged here, so what is staged must be what the model judged.
            if (!shown.TryGetValue(id, out var seen))
            {
                throw new ToolArgumentException(
                    $"items[{index}].id: '{id}' has not been read in full in this task, so it cannot be deleted; read it with the conclusion tools first.");
            }

            if (!string.Equals(seen, target.Content, StringComparison.Ordinal))
            {
                throw new ToolArgumentException($"items[{index}].id: '{id}' has changed since you read it, so it cannot be deleted in this task.");
            }

            targets[id] = target;
            if (replacedBy == id)
            {
                throw new ToolArgumentException($"items[{index}].replaced_by: '{replacedBy}' is the conclusion being deleted.");
            }

            if (ids.Contains(replacedBy, StringComparer.Ordinal)
                || _staged.TombstonedConclusionIds.Contains(replacedBy, StringComparer.Ordinal))
            {
                throw new ToolArgumentException(
                    $"items[{index}].replaced_by: '{replacedBy}' is being deleted in this task, so it cannot replace another.");
            }

            var replacement = await FindAsync(replacedBy, read, ct).ConfigureAwait(false)
                ?? throw new ToolArgumentException(
                    $"items[{index}].replaced_by: '{replacedBy}' is not a live conclusion of this memory.");
            // The level counts as well as the sources: a conclusion and its source links are read in separate statements, so
            // a derived conclusion can momentarily read as source-free, but its level comes with the row.
            if (replacement.Level != ConclusionLevel.Explicit || replacement.SourceIds.Count > 0)
            {
                throw new ToolArgumentException(
                    $"items[{index}].replaced_by: '{replacedBy}' is not a conclusion stated directly; a replacement must be "
                    + "an explicit conclusion with no sources.");
            }

            if (replacement.CreatedAt <= target.CreatedAt)
            {
                throw new ToolArgumentException($"items[{index}].replaced_by: '{replacedBy}' is not newer than '{id}'.");
            }
        }

        return targets;
    }

    /// <returns>
    /// The live conclusion <paramref name="id"/> of the dream's collection, or null when it is missing, deleted, hidden by
    /// the policy or of another collection.
    /// </returns>
    private async Task<ConclusionRecord?> FindAsync(string id, Dictionary<string, ConclusionRecord?> read, CancellationToken ct)
    {
        if (!read.TryGetValue(id, out var conclusion))
        {
            conclusion = await _conclusions.GetAsync(_context.WorkspaceName, _context.Policy, id, ct).ConfigureAwait(false);
            if (conclusion is not null
                && (conclusion.ObserverName != _context.ObserverName || conclusion.ObservedName != _context.ObservedName))
            {
                conclusion = null;
            }

            read[id] = conclusion;
        }

        return conclusion;
    }

    private readonly record struct Deletion(string Id, string ReplacedBy, DreamDeleteCause Reason);
}
