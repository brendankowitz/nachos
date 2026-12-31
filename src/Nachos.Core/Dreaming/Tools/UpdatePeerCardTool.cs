using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>update_peer_card</c>: proposes the whole card (D19), each entry with the conclusions it rests on (dream-evidence@2).
/// A call that breaks <see cref="PeerCardPolicy"/> or cites no valid evidence is answered with
/// <see cref="BoundDialecticTool.ErrorResult"/> naming the reason, so the model can correct it, and nothing is staged; a
/// valid one replaces what the run staged before.
/// </summary>
/// <remarks>
/// <para>
/// An entry may cite nothing when its text is ordinally identical to an entry of the card the specialist started from
/// (<see cref="DreamAgentContext.CardEntries"/>: for Deduction the card Begin returned, for Induction the one the Deduction
/// commit returned) that has not lost its evidence. Every other entry cites 1 to <see cref="MaxSourcesPerEntry"/>
/// conclusions; the cap bounds the reads of one call. Each cited conclusion, needed or not, must be a live conclusion of the
/// dream's collection that the dream's policy shows, of level <see cref="ConclusionLevel.Explicit"/> with no source
/// conclusions, and not staged for deletion in this run. A conclusion that is explicit and has no sources is never taken by
/// the commit's support cascade.
/// </para>
/// <para>
/// An entry of the starting card that the call leaves out or changes must be listed in <c>removed</c> with such
/// conclusions. The exceptions are the entries that lost evidence in a card refresh that covers a deletion
/// (<see cref="DreamAgentContext.EntriesToReSupport"/>): such an entry is cited again or left out, without being listed.
/// Every other entry of that card follows the ordinary rules. An empty card cites nothing and is valid, except that an omni
/// dream cannot empty a card that has entries.
/// </para>
/// <para>
/// A run removes or changes at most <see cref="DreamOptions.MaxCardRemovalsPerRun"/> entries of the card, and one
/// conclusion justifies at most <see cref="DreamOptions.MaxTargetsPerReplacement"/> of them. Entries that lost evidence count
/// towards neither, and a rebuild starts from no card.
/// </para>
/// <para>
/// Staged with the card are the sources of each new or changed entry and of each entry cited again after it lost evidence;
/// the store keeps the sources of every other entry, whatever the call cites for it. Those sources and the ones that justify
/// a removal are recorded as cited in the run's <see cref="DreamStagedChanges"/>, which then refuses to delete them.
/// </para>
/// <para>
/// The check proves that the cited conclusions exist, as described, when the card is staged; it does not prove that an
/// entry follows from them. The fenced commit rechecks only that the recorded ones are still live. Nothing is written here:
/// the run's fenced commit writes the staged card. Only argument, policy and evidence errors become results; every other
/// exception propagates.
/// </para>
/// </remarks>
public sealed class UpdatePeerCardTool : AIFunction
{
    /// <summary>The most conclusions one entry may cite.</summary>
    public const int MaxSourcesPerEntry = 10;

    private static readonly JsonElement Schema = JsonElement.Parse(
        """
        {"type":"object","properties":{"entries":{"type":"array","items":{"type":"object","properties":{"text":{"type":"string","description":"The entry: unchanged from the current card, or starting with IDENTITY:, ATTRIBUTE:, RELATIONSHIP: or INSTRUCTION:."},"source_ids":{"type":"array","maxItems":10,"items":{"type":"string"},"description":"The ids of the conclusions that support the entry, each an explicit conclusion with no source conclusions of its own; at most 10."}},"required":["text","source_ids"],"additionalProperties":false},"description":"The whole card, one entry per item."},"removed":{"type":"array","items":{"type":"object","properties":{"text":{"type":"string","description":"An entry of the current card that entries leaves out, exactly as it reads."},"source_ids":{"type":"array","minItems":1,"maxItems":10,"items":{"type":"string"},"description":"The ids of the conclusions that contradict or supersede it, each an explicit conclusion with no source conclusions of its own."}},"required":["text","source_ids"],"additionalProperties":false}}},"required":["entries"],"additionalProperties":false}
        """);

    private readonly ConclusionService _conclusions;
    private readonly DreamAgentContext _context;
    private readonly DreamStagedChanges _staged;
    private readonly int _maxRemovalsPerConclusion;
    private readonly int _maxRemovalsPerRun;

    /// <exception cref="ArgumentOutOfRangeException">The cap is less than 1.</exception>
    public UpdatePeerCardTool(
        ConclusionService conclusions, DreamAgentContext context, DreamStagedChanges staged,
        int maxRemovalsPerConclusion = DreamOptions.DefaultMaxTargetsPerReplacement,
        int maxRemovalsPerRun = DreamOptions.DefaultMaxCardRemovalsPerRun)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRemovalsPerConclusion, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRemovalsPerRun, 1);
        _maxRemovalsPerRun = maxRemovalsPerRun;
        _maxRemovalsPerConclusion = maxRemovalsPerConclusion;
        _conclusions = conclusions;
        _context = context;
        _staged = staged;
    }

    public override string Name => DreamToolNames.UpdatePeerCard;

    public override string Description =>
        "Replaces the peer card with the entries given: send the whole card as it should be; one call may add, edit and remove "
        + "several entries. At most 40 entries, with no duplicates (a longer card may keep its size, and an entry kept unchanged "
        + "may stay as it is). Each entry has its text; a new or changed one starts with IDENTITY:, "
        + $"ATTRIBUTE:, RELATIONSHIP: or INSTRUCTION: and at most {PeerCardPolicy.MaxEntryCharacters} characters long, and its source_ids: 1 to 10 ids of explicit conclusions with no "
        + "source conclusions of their own that support it and are not deleted in this task. "
        + "An entry whose text is unchanged from the card you started from may have empty source_ids; it keeps the sources it has. "
        + "Each entry of the current card that you leave out or change must be listed in removed, with its text and the "
        + "source_ids of the conclusions that contradict or supersede it; one conclusion may justify at most "
        + $"{_maxRemovalsPerConclusion} removals in this task, and one task may remove or change at most {_maxRemovalsPerRun} entries. "
        + (_context.EntriesToReSupport.Count > 0
            ? "These rules differ for the entries named in entries_that_lost_evidence, because a conclusion they rested on was "
                + "deleted: keep one only with source_ids of current conclusions that support it, otherwise leave it out, with "
                + "nothing in removed. "
            : "")
        + (_context.Request.Type == DreamType.Omni
            ? "A card that has entries cannot be emptied. "
            : "An empty list clears the card. ")
        + "The card is saved when you finish.";

    public override JsonElement JsonSchema => Schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();
        List<Entry> entries;
        List<Entry> removed;
        try
        {
            (entries, removed) = ReadArguments(arguments);
        }
        catch (ToolArgumentException ex)
        {
            return BoundDialecticTool.ErrorResult(ex.Message);
        }

        // An entry that lost its evidence may be left out or changed freely, so a removal listed for it is not read.
        var lost = _context.EntriesToReSupport.ToHashSet(StringComparer.Ordinal);
        List<(Entry Entry, int Index)> listedRemovals =
            [.. removed.Select((entry, index) => (entry, index)).Where(pair => !lost.Contains(pair.entry.Text))];
        removed = [.. listedRemovals.Select(pair => pair.Entry)];

        List<string> texts = [.. entries.Select(entry => entry.Text)];
        if (PeerCardPolicy.Validate(texts, _context.CardEntries) is { } reason)
        {
            return BoundDialecticTool.ErrorResult(reason);
        }

        if (texts.Count == 0 && _context.Request.Type == DreamType.Omni && _context.CardEntries is { Count: > 0 })
        {
            return BoundDialecticTool.ErrorResult("This task cannot empty a card that has entries: send the entries that stay.");
        }

        HashSet<string> sources;
        try
        {
            sources = await RequireEvidenceAsync(entries, listedRemovals, lost, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolArgumentException ex)
        {
            return BoundDialecticTool.ErrorResult(ex.Message);
        }

        // Only what the card takes from this run: a new or changed entry's sources, those that re-support an entry, and the
        // removals' evidence. The store keeps the ids of every other entry.
        var current = _context.CardEntries ?? [];
        var newlySupported = entries
            .Where(entry => entry.Sources.Length > 0 && (lost.Contains(entry.Text) || !current.Contains(entry.Text, StringComparer.Ordinal)))
            // A card may hold a text twice, so its ids are those of every copy.
            .GroupBy(entry => entry.Text, StringComparer.Ordinal)
            .ToDictionary(
                copies => copies.Key,
                copies => (IReadOnlyList<string>)[.. copies.SelectMany(entry => entry.Sources).Distinct(StringComparer.Ordinal)],
                StringComparer.Ordinal);
        var cited = newlySupported.Values.SelectMany(ids => ids).Concat(removed.SelectMany(entry => entry.Sources))
            .Distinct(StringComparer.Ordinal).ToList();
        _staged.SetCard(texts, cited, _context.CardEntries, newlySupported);
        _staged.CardRemovalSourceIds = [.. removed.SelectMany(entry => entry.Sources).Distinct(StringComparer.Ordinal)];
        _staged.CardEntriesRemovedForLostEvidence = lost.Except(texts, StringComparer.Ordinal).Count();
        _context.CardRemovals.Entries.UnionWith(LeftOut(texts).Where(text => !lost.Contains(text)));

        foreach (var (text, ids) in removed.Select(entry => (entry.Text, entry.Sources)))
        {
            foreach (var id in ids)
            {
                RemovalsOf(id).Add(text);
            }
        }

        return new JsonObject { ["staged"] = true, ["entries"] = texts.Count }.ToJsonString();
    }

    /// <exception cref="ToolArgumentException">
    /// The arguments are not one array named <c>entries</c> and, when present, one named <c>removed</c>, of objects with a string <c>text</c> and, when present,
    /// <c>source_ids</c> of at most <see cref="MaxSourcesPerEntry"/> ids.
    /// </exception>
    private static (List<Entry> Entries, List<Entry> Removed) ReadArguments(AIFunctionArguments arguments)
    {
        var input = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            input[name] = value is null
                ? null
                : JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions.GetTypeInfo(value.GetType()));
        }

        ToolArguments.RejectUnknown(input, "entries", "removed");
        return (ReadList(input["entries"], "entries"), input["removed"] is { } removed ? ReadList(removed, "removed") : []);

        static List<Entry> ReadList(JsonNode? node, string name) =>
            node is JsonArray array && array.All(entry => entry is JsonObject)
                ? [.. array.Select((entry, index) => ReadEntry(entry!.AsObject(), $"{name}[{index}]"))]
                : throw new ToolArgumentException($"{name} must be an array of objects, each with text and source_ids.");
    }

    /// <exception cref="ToolArgumentException">The entry's text or source_ids is malformed.</exception>
    private static Entry ReadEntry(JsonObject entry, string path)
    {
        ToolArguments.RejectUnknown(entry, "text", "source_ids");
        if (entry["text"] is not JsonValue text || text.GetValueKind() != JsonValueKind.String)
        {
            throw new ToolArgumentException($"{path}.text must be a string.");
        }

        // Absent and null read as no sources: only an unchanged entry may have none, and not one that lost its evidence.
        var problem = $"{path}.source_ids must be an array of at most {MaxSourcesPerEntry} conclusion ids.";
        string[] sources = entry["source_ids"] switch
        {
            null => [],
            JsonArray ids when ids.Count <= MaxSourcesPerEntry => [.. ids.Select(id =>
                id is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Length > 0
                    ? value.GetValue<string>()
                    : throw new ToolArgumentException(problem))],
            _ => throw new ToolArgumentException(problem),
        };
        return new Entry(text.GetValue<string>(), sources);
    }

    /// <returns>The distinct conclusions the entries and the removals cite.</returns>
    /// <exception cref="ToolArgumentException">An entry or removal breaks a rule; the message names it and the id.</exception>
    private async Task<HashSet<string>> RequireEvidenceAsync(
        List<Entry> entries, List<(Entry Entry, int Index)> removed, HashSet<string> lost, CancellationToken ct)
    {
        var mayKeep = (_context.CardEntries ?? []).Where(text => !lost.Contains(text)).ToList();
        var cited = new HashSet<string>(StringComparer.Ordinal);
        // One read per distinct id: entries often share a source.
        var read = new Dictionary<string, ConclusionRecord?>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            var (text, sources) = entries[index];
            if (sources.Length == 0 && !mayKeep.Contains(text, StringComparer.Ordinal))
            {
                throw new ToolArgumentException(
                    $"entries[{index}].source_ids: cite at least one explicit conclusion with no sources that supports this entry.");
            }

            await RequireSourcesAsync($"entries[{index}]", sources, read, cited, ct).ConfigureAwait(false);
        }

        var current = _context.CardEntries ?? [];
        var kept = entries.Select(entry => entry.Text).ToHashSet(StringComparer.Ordinal);
        foreach (var (entry, index) in removed)
        {
            var (text, sources) = entry;
            if (!current.Contains(text, StringComparer.Ordinal) || kept.Contains(text))
            {
                throw new ToolArgumentException($"removed[{index}].text is not an entry of the current card that entries leaves out.");
            }

            if (sources.Length == 0)
            {
                throw new ToolArgumentException(
                    $"removed[{index}].source_ids: cite at least one explicit conclusion that contradicts or supersedes this entry.");
            }

            await RequireSourcesAsync($"removed[{index}]", sources, read, cited, ct).ConfigureAwait(false);
        }

        RequireWithinRemovalCap([.. removed.Select(pair => pair.Entry)]);
        var total = LeftOut(kept).Where(text => !lost.Contains(text))
            .Union(_context.CardRemovals.Entries, StringComparer.Ordinal).Count();
        if (total > _maxRemovalsPerRun)
        {
            throw new ToolArgumentException(
                $"This task would remove or change {total} entries of the card; one task may remove or change at most "
                + $"{_maxRemovalsPerRun} (Dream:MaxCardRemovalsPerRun).");
        }

        var listed = removed.Select(pair => pair.Entry.Text).ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < current.Count; index++)
        {
            if (!kept.Contains(current[index]) && !listed.Contains(current[index]) && !lost.Contains(current[index]))
            {
                throw new ToolArgumentException(
                    $"Entry {index + 1} of the current card is left out or changed: list it in removed, with the conclusions that "
                    + "contradict or supersede it, or keep it unchanged.");
            }
        }

        return cited;
    }

    /// <returns>The entries of the starting card that <paramref name="kept"/> leaves out or changes.</returns>
    private IEnumerable<string> LeftOut(IEnumerable<string> kept) =>
        (_context.CardEntries ?? []).Except(kept, StringComparer.Ordinal);

    /// <summary>Counts each removed entry once per conclusion that justifies it, over the run's earlier calls and this one.</summary>
    /// <exception cref="ToolArgumentException">A conclusion would justify more removals than the cap.</exception>
    private void RequireWithinRemovalCap(List<Entry> removed)
    {
        foreach (var group in removed.SelectMany(entry => entry.Sources.Select(id => (Id: id, entry.Text))).GroupBy(pair => pair.Id))
        {
            var texts = group.Select(pair => pair.Text).Concat(RemovalsOf(group.Key)).Distinct(StringComparer.Ordinal).Count();
            if (texts > _maxRemovalsPerConclusion)
            {
                throw new ToolArgumentException(
                    $"removed.source_ids: '{group.Key}' would justify removing {texts} entries in this task; one conclusion may "
                    + $"justify at most {_maxRemovalsPerConclusion}.");
            }
        }
    }

    private HashSet<string> RemovalsOf(string id) =>
        _context.CardRemovals.ByConclusion.TryGetValue(id, out var texts)
            ? texts
            : _context.CardRemovals.ByConclusion[id] = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Checks that every id may be cited, and adds it to <paramref name="cited"/>.</summary>
    /// <exception cref="ToolArgumentException">An id may not; the message names <paramref name="path"/> and the id.</exception>
    private async Task RequireSourcesAsync(
        string path, string[] sources, Dictionary<string, ConclusionRecord?> read, HashSet<string> cited, CancellationToken ct)
    {
        foreach (var id in sources)
        {
            if (_staged.TombstonedConclusionIds.Contains(id, StringComparer.Ordinal))
            {
                throw new ToolArgumentException(
                    $"{path}.source_ids: '{id}' is being deleted in this task, so it cannot support an entry.");
            }

            var conclusion = await FindAsync(id, read, ct).ConfigureAwait(false)
                ?? throw new ToolArgumentException($"{path}.source_ids: '{id}' is not a live conclusion of this memory.");
            // The level counts as well as the sources: a conclusion and its source links are read in separate statements,
            // so a derived conclusion can momentarily read as source-free, but its level comes with the row.
            if (conclusion.Level != ConclusionLevel.Explicit || conclusion.SourceIds.Count > 0)
            {
                throw new ToolArgumentException(
                    $"{path}.source_ids: '{id}' is not a conclusion stated directly; cite an explicit conclusion with no sources.");
            }

            cited.Add(id);
        }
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

    private readonly record struct Entry(string Text, string[] Sources);
}
