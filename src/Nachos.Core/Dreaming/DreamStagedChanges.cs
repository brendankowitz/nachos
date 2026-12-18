using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// What one specialist run's mutation tools staged: validated changes held in memory until the run's one fenced commit
/// (<see cref="ToCommit"/>). A model's call reaches storage only through it.
/// </summary>
/// <remarks>Not thread-safe: the agent loop invokes one tool at a time.</remarks>
public sealed class DreamStagedChanges
{
    private readonly List<NewConclusion> _created = [];
    private readonly List<string> _tombstoned = [];

    /// <summary>The conclusions to create, in the order they were staged.</summary>
    public IReadOnlyList<NewConclusion> Created => _created;

    /// <summary>The public ids of the conclusions to tombstone, each once, in the order they were staged.</summary>
    public IReadOnlyList<string> TombstonedConclusionIds => _tombstoned;

    /// <summary>The whole card the run proposes, or null when no tool changed it.</summary>
    public IReadOnlyList<string>? CardEntries { get; private set; }

    /// <summary>Stages <paramref name="conclusions"/> for creation, after those staged before.</summary>
    /// <exception cref="ArgumentException">
    /// A conclusion is not one a dream creates: its level is explicit, or it has fewer sources than its level needs (two
    /// distinct for an inductive one, one otherwise).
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

        _created.AddRange(conclusions);
    }

    /// <summary>Stages the conclusions <paramref name="ids"/> for tombstoning; an id staged before is not staged twice.</summary>
    public void Tombstone(IReadOnlyList<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        foreach (var id in ids)
        {
            if (!_tombstoned.Contains(id, StringComparer.Ordinal))
            {
                _tombstoned.Add(id);
            }
        }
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
            [.. _created], [.. _tombstoned], CardEntries, expectedCardUpdatedAt, phase, [.. partialReasons], complete);
    }

    /// <summary>Replaces the staged card with <paramref name="entries"/>; a later call replaces it again.</summary>
    /// <exception cref="ArgumentException"><paramref name="entries"/> breaks <see cref="PeerCardPolicy"/>.</exception>
    public void SetCard(IReadOnlyList<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (PeerCardPolicy.Validate(entries) is { } reason)
        {
            throw new ArgumentException($"The card breaks the peer card policy: {reason}", nameof(entries));
        }

        CardEntries = [.. entries];
    }
}
