using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// What one specialist run's mutation tools staged: validated changes held in memory until the run's one fenced commit
/// (<see cref="ToCommit"/>). A model's call reaches storage only through it.
/// </summary>
/// <remarks>
/// It never holds a conclusion both staged for deletion and cited as evidence (a new conclusion's source, a deletion's replacement or a card
/// source)
/// in this run: the commit's support cascade would otherwise take the evidence with the deletion (dream-evidence@2). Not
/// thread-safe: the agent loop invokes one tool at a time.
/// </remarks>
public sealed class DreamStagedChanges
{
    private readonly List<NewConclusion> _created = [];
    private readonly List<DreamTombstone> _tombstones = [];
    // What the staged card rests on; a later card replaces both.
    private string[] _cardSourceIds = [];
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _cardEntrySources = CardProvenance.None;
    // Every conclusion cited in this run, including by a card a later call replaced: what it supported may still be staged.
    private readonly HashSet<string> _cited = new(StringComparer.Ordinal);

    /// <summary>The conclusions to create, in the order they were staged.</summary>
    public IReadOnlyList<NewConclusion> Created => _created;

    /// <summary>The public ids of the conclusions to tombstone, each once, in the order they were staged.</summary>
    public IReadOnlyList<string> TombstonedConclusionIds => [.. _tombstones.Select(t => t.ConclusionId)];

    /// <summary>How many staged deletions name <paramref name="replacementId"/> as their replacement.</summary>
    public int TargetsReplacedBy(string replacementId) =>
        _tombstones.Count(t => string.Equals(t.ReplacedById, replacementId, StringComparison.Ordinal));

    /// <summary>Whether the run's input budget ended its tool rounds, so what is staged may be incomplete.</summary>
    public bool InputExhausted { get; private set; }

    /// <summary>Records that the input budget ran out.</summary>
    public void ExhaustInput() => InputExhausted = true;

    /// <summary>The whole card the run proposes, or null when no tool changed it.</summary>
    public IReadOnlyList<string>? CardEntries { get; private set; }

    /// <summary>How many entries of the card the run started from the staged card leaves out or changes.</summary>
    public int CardEntriesRemoved { get; private set; }

    /// <summary>How many of <see cref="CardEntriesRemoved"/> had lost their evidence.</summary>
    public int CardEntriesRemovedForLostEvidence { get; internal set; }

    /// <summary>The conclusions the run listed as justifying those removals; none for a removal that needs no list.</summary>
    public IReadOnlyList<string> CardRemovalSourceIds { get; internal set; } = [];

    /// <summary>Stages <paramref name="conclusions"/> for creation, after those staged before.</summary>
    /// <exception cref="ArgumentException">
    /// A conclusion is not one a dream creates: its level is explicit, or it has fewer sources than its level needs (two
    /// distinct for an inductive one, one otherwise), or a source is staged for deletion. Nothing is staged.
    /// </exception>
    public void Create(IReadOnlyList<NewConclusion> conclusions)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        foreach (var conclusion in conclusions)
        {
            ArgumentNullException.ThrowIfNull(conclusion);
            var needed = conclusion.Level switch
            {
                ConclusionLevel.Deductive or ConclusionLevel.Contradiction => 1,
                ConclusionLevel.Inductive => 2,
                _ => throw new ArgumentException($"A dream does not create {conclusion.Level} conclusions.", nameof(conclusions)),
            };
            if (conclusion.SourceIds.Distinct(StringComparer.Ordinal).Count() < needed)
            {
                throw new ArgumentException(
                    $"A {conclusion.Level} conclusion needs at least {needed} distinct sources.", nameof(conclusions));
            }
        }

        string[] sources = [.. conclusions.SelectMany(c => c.SourceIds)];
        RequireNotTombstoned(sources, nameof(conclusions));
        _created.AddRange(conclusions);
        _cited.UnionWith(sources);
    }

    /// <summary>The public ids of every conclusion this run cited as a source, a replacement or a card source, in any call.</summary>
    public IReadOnlySet<string> CitedConclusionIds => _cited;

    /// <summary>
    /// Stages <paramref name="tombstones"/> and cites their replacements; a conclusion staged before is not staged twice,
    /// and keeps its first replacement.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A target is cited in this run or is a replacement of this call; or a replacement is staged for deletion. Nothing is
    /// staged.
    /// </exception>
    public void Tombstone(IReadOnlyList<DreamTombstone> tombstones)
    {
        ArgumentNullException.ThrowIfNull(tombstones);
        string[] replacements = [.. tombstones.Select(t => t.ReplacedById)];
        if (tombstones.FirstOrDefault(t => _cited.Contains(t.ConclusionId) || replacements.Contains(t.ConclusionId, StringComparer.Ordinal))
            is { } cited)
        {
            throw new ArgumentException($"Conclusion '{cited.ConclusionId}' is cited in this run and cannot be deleted.", nameof(tombstones));
        }

        RequireNotTombstoned(replacements, nameof(tombstones));
        foreach (var tombstone in tombstones)
        {
            if (!IsTombstoned(tombstone.ConclusionId))
            {
                _tombstones.Add(tombstone);
            }
        }

        _cited.UnionWith(replacements);
    }

    /// <summary>
    /// The fenced commit of what was staged, for <paramref name="phase"/>: the card, when one was staged, replaces the card
    /// whose <c>UpdatedAt</c> was <paramref name="expectedCardUpdatedAt"/> when the run read it (null: there was none).
    /// </summary>
    public DreamCommit ToCommit(
        DreamPhase? phase, DateTimeOffset? expectedCardUpdatedAt, IReadOnlyList<DreamPartialReason> partialReasons, bool complete)
    {
        ArgumentNullException.ThrowIfNull(partialReasons);
        return new DreamCommit(
            [.. _created], [.. _tombstones], CardEntries, expectedCardUpdatedAt, phase, [.. partialReasons], complete)
        {
            CardSourceIds = [.. _cardSourceIds],
            CardEntrySources = _cardEntrySources,
        };
    }

    /// <summary>
    /// Replaces the staged card with <paramref name="entries"/>, and cites <paramref name="sourceIds"/>, the conclusions its
    /// entries newly rest on; <paramref name="entrySources"/> says which entry rests on which. A later call replaces the card
    /// again.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="entries"/> breaks <see cref="PeerCardPolicy"/>, or a source is staged for deletion. Nothing is staged.
    /// </exception>
    public void SetCard(
        IReadOnlyList<string> entries,
        IReadOnlyCollection<string> sourceIds,
        IReadOnlyList<string>? existing = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? entrySources = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(sourceIds);
        if (PeerCardPolicy.Validate(entries, existing) is { } reason)
        {
            throw new ArgumentException($"The card breaks the peer card policy: {reason}", nameof(entries));
        }

        RequireNotTombstoned(sourceIds, nameof(sourceIds));
        CardEntries = [.. entries];
        CardEntriesRemoved = existing?.Distinct(StringComparer.Ordinal).Count(entry => !entries.Contains(entry, StringComparer.Ordinal)) ?? 0;
        CardRemovalSourceIds = [];
        CardEntriesRemovedForLostEvidence = 0;
        _cardEntrySources = entrySources ?? CardProvenance.None;
        _cardSourceIds = [.. sourceIds.Distinct(StringComparer.Ordinal)];
        _cited.UnionWith(sourceIds);
    }

    private bool IsTombstoned(string id) => _tombstones.Exists(t => string.Equals(t.ConclusionId, id, StringComparison.Ordinal));

    /// <exception cref="ArgumentException">One of <paramref name="evidence"/> is staged for deletion.</exception>
    private void RequireNotTombstoned(IReadOnlyCollection<string> evidence, string parameterName)
    {
        if (evidence.FirstOrDefault(IsTombstoned) is { } staged)
        {
            throw new ArgumentException($"Conclusion '{staged}' is staged for deletion and cannot be cited.", parameterName);
        }
    }
}
