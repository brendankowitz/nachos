using Nachos.Abstractions.Domain;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory.Stores;

/// <summary>
/// Which tombstones a dream leaves restorable, and what ends that. The invariant: a restorable conclusion never derives,
/// through any of its sources and transitively, from one that is purged or was deleted without being restorable. Nor does one
/// keep the text of a conclusion of its pair that a user deleted after it. And every conclusion that a run's card copy cites is
/// live or restorable: what ends that for one also removes the copy. The caller holds the workspace's gate, so every
/// method sees and leaves a consistent graph.
/// </summary>
internal static class DreamHistory
{
    /// <summary>
    /// Finishes the tombstones one dream commit made: each loses its embedding, and each that the invariant allows is
    /// restorable until <paramref name="until"/> (null: none is). When one is not, the runs of its pair, and of each pair where
    /// something stops being restorable with it, lose their card copies.
    /// </summary>
    public static void Keep(
        WorkspaceEntry workspace, IReadOnlyCollection<string> tombstonedIds, DateTimeOffset? until, DateTimeOffset now)
    {
        var barred = until is null ? [.. tombstonedIds] : Barred(workspace, tombstonedIds, now);
        foreach (var id in tombstonedIds)
        {
            workspace.Conclusions[id] = workspace.Conclusions[id].WithoutEmbedding() with
            {
                RestorableUntil = barred.Contains(id) ? null : until,
            };
        }

        var closed = tombstonedIds.Where(barred.Contains).ToList();
        var pairs = Revoke(workspace, closed);
        pairs.UnionWith(PairsOf(workspace, closed));
        ForgetCards(workspace, pairs);
    }

    /// <summary>
    /// Ends the restore window of <paramref name="goneIds"/> (stored or not) and of every conclusion that derives from one
    /// through any source, transitively; returns the pairs of those that had one.
    /// </summary>
    public static HashSet<(string Observer, string Observed)> Revoke(WorkspaceEntry workspace, IEnumerable<string> goneIds)
    {
        var reached = goneIds.ToHashSet(StringComparer.Ordinal);
        SpreadToDerived(reached, workspace.Conclusions.Values);
        var pairs = new HashSet<(string, string)>();
        foreach (var id in reached)
        {
            if (workspace.Conclusions.GetValueOrDefault(id) is { RestorableUntil: not null } stored)
            {
                workspace.Conclusions[id] = stored with { RestorableUntil = null };
                pairs.Add((stored.Record.ObserverName, stored.Record.ObservedName));
            }
        }

        return pairs;
    }

    /// <summary>The restorable conclusions of the pair of <paramref name="deleted"/> with the same text, at any level.</summary>
    public static IReadOnlyList<string> Twins(WorkspaceEntry workspace, StoredConclusion deleted) =>
    [
        .. workspace.Conclusions.Values
            .Where(c => c.RestorableUntil is not null
                && c.InCollection(deleted.Record.ObserverName, deleted.Record.ObservedName)
                && string.Equals(c.Record.Content, deleted.Record.Content, StringComparison.Ordinal))
            .Select(c => c.Record.PublicId),
    ];

    /// <summary>Removes the card copies of every run of the pairs.</summary>
    public static void ForgetCards(WorkspaceEntry workspace, IReadOnlySet<(string Observer, string Observed)> pairs)
    {
        foreach (var (item, run) in workspace.DreamRuns.Where(r => pairs.Contains((r.Value.Record.ObserverName, r.Value.Record.ObservedName))).ToList())
        {
            workspace.DreamRuns[item] = run with { Record = run.Record with { Card = run.Record.Card.WithoutText() } };
        }
    }

    /// <summary>
    /// Purges <paramref name="ids"/>. A purged row takes the links to its own sources with it, so a later deletion of one of
    /// those sources could not reach what derives from it, or a card copy that cites it: the first is revoked, and of the runs
    /// the copies that cite a purged or revoked row are removed.
    /// </summary>
    public static void Purge(WorkspaceEntry workspace, IReadOnlyCollection<string> ids)
    {
        var pairs = Revoke(workspace, ids);
        pairs.UnionWith(PairsOf(workspace, ids));
        foreach (var id in ids)
        {
            workspace.Conclusions.Remove(id);
        }

        foreach (var (item, run) in workspace.DreamRuns
                     .Where(r => pairs.Contains((r.Value.Record.ObserverName, r.Value.Record.ObservedName))
                         && (IsStale(r.Value.Record.Card.Before) || IsStale(r.Value.Record.Card.After)))
                     .ToList())
        {
            workspace.DreamRuns[item] = run with { Record = run.Record with { Card = run.Record.Card.WithoutText() } };
        }

        bool IsStale(DreamCardSnapshot? copy) => copy?.EntrySources.Values.SelectMany(sources => sources)
            .Any(id => workspace.Conclusions.GetValueOrDefault(id) is not { } stored || (!stored.IsLive && stored.RestorableUntil is null)) == true;
    }

    private static IEnumerable<(string Observer, string Observed)> PairsOf(WorkspaceEntry workspace, IEnumerable<string> ids) =>
        ids.Select(id => workspace.Conclusions[id].Record).Select(record => (record.ObserverName, record.ObservedName));

    /// <summary>Whether an entry of the pair's card, or of a copy one of its runs keeps, rests on <paramref name="id"/>.</summary>
    public static bool CardsCite(WorkspaceEntry workspace, (string Observer, string Observed) pair, string id)
    {
        return Cites(workspace.PeerCards.GetValueOrDefault(pair)?.EntrySources)
            || workspace.DreamRuns.Values.Any(run => (run.Record.ObserverName, run.Record.ObservedName) == pair
                && (Cites(run.Record.Card.Before?.EntrySources) || Cites(run.Record.Card.After?.EntrySources)));

        bool Cites(IReadOnlyDictionary<string, IReadOnlyList<string>>? sources) =>
            sources?.Values.Any(ids => ids.Contains(id, StringComparer.Ordinal)) == true;
    }

    /// <summary>Those of <paramref name="ids"/> with an ancestor that is purged, or deleted and not restorable now.</summary>
    private static HashSet<string> Barred(WorkspaceEntry workspace, IReadOnlyCollection<string> ids, DateTimeOffset now)
    {
        var tombstoned = ids.ToHashSet(StringComparer.Ordinal);
        var lineage = new HashSet<string>(tombstoned, StringComparer.Ordinal);
        var open = new Stack<string>(tombstoned);
        while (open.TryPop(out var id))
        {
            foreach (var source in workspace.Conclusions.GetValueOrDefault(id)?.Record.SourceIds ?? [])
            {
                if (lineage.Add(source))
                {
                    open.Push(source);
                }
            }
        }

        // What this commit tombstoned is itself being decided, so it bars nothing on its own.
        var barred = lineage
            .Where(id => !tombstoned.Contains(id)
                && (workspace.Conclusions.GetValueOrDefault(id) is not { } stored
                    || (!stored.IsLive && !(stored.RestorableUntil > now))))
            .ToHashSet(StringComparer.Ordinal);
        SpreadToDerived(barred, lineage.Select(id => workspace.Conclusions.GetValueOrDefault(id)).OfType<StoredConclusion>().ToList());
        return barred;
    }

    /// <summary>Adds to <paramref name="reached"/> those of <paramref name="among"/> that derive from it through any source.</summary>
    private static void SpreadToDerived(HashSet<string> reached, IReadOnlyCollection<StoredConclusion> among)
    {
        bool grew;
        do
        {
            grew = false;
            foreach (var conclusion in among)
            {
                grew |= !reached.Contains(conclusion.Record.PublicId)
                    && conclusion.Record.SourceIds.Any(reached.Contains)
                    && reached.Add(conclusion.Record.PublicId);
            }
        }
        while (grew);
    }
}
