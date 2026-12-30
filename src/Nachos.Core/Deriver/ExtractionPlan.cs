using Nachos.Abstractions.Domain;

namespace Nachos.Core.Deriver;

/// <summary>One model call of a batch: what it is shown and whom it is for.</summary>
/// <param name="Observers">The observers its facts may reach, ordinal-sorted. Each could read every message shown.</param>
/// <param name="Targets">The messages facts are extracted from, in <c>Seq</c> order; never empty.</param>
/// <param name="Context">Messages that may be shown to help read the targets, in no particular order.</param>
internal sealed record Extraction(
    IReadOnlyList<string> Observers, IReadOnlyList<MessageRecord> Targets, IReadOnlyList<MessageRecord> Context);

/// <summary>
/// Splits a batch into model calls so that no observer receives a fact worded from a message it could not read (spec §11.2).
/// </summary>
/// <remarks>
/// An observer can read the targets whose snapshot names it, whatever the visibility read says, and the messages that read
/// returned. Observers that can read the same messages share one extraction. When there are too many different views, there
/// is one extraction per target instead, for the observers in its snapshot, showing only what all of them could read.
/// Either way each target an observer observes is a target of exactly one extraction that serves that observer.
/// </remarks>
internal static class ExtractionPlan
{
    /// <summary>
    /// How many views always get an extraction each. Every one is a paid, sequential model call, and members joining at
    /// different times could otherwise make as many views as there are observers. Four covers a few late joiners; a larger
    /// batch may use as many calls as it has targets, which is what the fallback costs, so no batch makes more than the
    /// larger of the two.
    /// </summary>
    public const int MaxExtractionGroups = 4;

    /// <param name="batch">Supplies each target's snapshot.</param>
    /// <param name="targets">The batch's target messages, in <c>Seq</c> order.</param>
    /// <param name="context">The other messages that may be shown.</param>
    /// <param name="visible">For every observer of a target, the ids of the messages above that it can read.</param>
    /// <param name="fallbackContext">The most context messages of an extraction that serves one target alone.</param>
    /// <returns>The extractions in a fixed order: by first observer, or by target when there is one per target.</returns>
    public static IReadOnlyList<Extraction> Create(
        WorkBatch batch,
        IReadOnlyList<MessageRecord> targets,
        IReadOnlyList<MessageRecord> context,
        IReadOnlyDictionary<string, IReadOnlySet<string>> visible,
        int fallbackContext)
    {
        var readable = visible.ToDictionary(
            pair => pair.Key,
            pair => pair.Value
                .Union(targets.Select(target => target.PublicId).Where(id => batch.IsObserver(pair.Key, id)))
                .ToHashSet(),
            StringComparer.Ordinal);
        var groups = readable
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .GroupBy(pair => pair.Value, pair => pair.Key, HashSet<string>.CreateSetComparer())
            .ToList();
        return groups.Count <= Math.Max(MaxExtractionGroups, targets.Count)
            ? [.. groups.Select(group => new Extraction([.. group], ReadableIn(group.Key, targets), ReadableIn(group.Key, context)))]
            : [.. targets.Select(PerTarget).Where(extraction => extraction.Observers.Count > 0)];

        Extraction PerTarget(MessageRecord target)
        {
            var observers = batch.WorkOf(target.PublicId).Observers;
            var shared = targets.Concat(context)
                .Where(message => message.Seq < target.Seq && observers.All(observer => readable[observer].Contains(message.PublicId)))
                .OrderByDescending(message => message.Seq)
                .Take(fallbackContext);
            return new Extraction(observers, [target], [.. shared]);
        }
    }

    private static List<MessageRecord> ReadableIn(HashSet<string> ids, IReadOnlyList<MessageRecord> messages) =>
        [.. messages.Where(message => ids.Contains(message.PublicId))];
}
