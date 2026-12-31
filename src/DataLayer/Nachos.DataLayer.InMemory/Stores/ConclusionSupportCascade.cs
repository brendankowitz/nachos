using Nachos.Abstractions.Domain;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory.Stores;

/// <summary>
/// The support cascade (D28): a derived conclusion whose every source is tombstoned (or purged) loses its support and is
/// tombstoned too, transitively. Only conclusions that cite a source are derived; one citing nothing is never touched.
/// </summary>
/// <remarks>
/// Seeded by the conclusions just tombstoned, it runs in rounds whose frontier is the previous round's tombstones, so it
/// reaches the fixpoint in at most one round per derivation depth and cannot loop on a cycle: a tombstoned conclusion never
/// becomes live again. The caller holds the workspace's gate.
/// </remarks>
internal static class ConclusionSupportCascade
{
    /// <summary>
    /// Tombstones every conclusion left without a live source, marked with <paramref name="dreamRunId"/> when a dream run
    /// caused it; returns their ids.
    /// </summary>
    public static IReadOnlyList<string> Run(
        WorkspaceEntry workspace, IEnumerable<string> tombstonedIds, DateTimeOffset now, string? dreamRunId = null)
    {
        var mark = dreamRunId is null ? null : new DreamDeletionMark(dreamRunId, null, DreamDeleteCause.Unsupported);
        var frontier = tombstonedIds.ToHashSet(StringComparer.Ordinal);
        var tombstoned = new List<string>();
        while (frontier.Count > 0)
        {
            var unsupported = workspace.Conclusions.Values
                .Where(c => c.IsLive
                    && c.Record.SourceIds.Count > 0
                    && c.Record.SourceIds.Any(frontier.Contains)
                    // A scope is a boundary: what it derived from anything it lost goes, whatever else supports it.
                    && (ScopeRecord.IsObserverName(c.Record.ObserverName)
                        || c.Record.SourceIds.All(id => workspace.Conclusions.GetValueOrDefault(id) is not { IsLive: true })))
                .ToList();
            foreach (var conclusion in unsupported)
            {
                workspace.Conclusions[conclusion.Record.PublicId] = conclusion with { DeletedAt = now, DreamDeletion = mark };
            }

            frontier = unsupported.Select(c => c.Record.PublicId).ToHashSet(StringComparer.Ordinal);
            tombstoned.AddRange(frontier);
        }

        return tombstoned;
    }
}
