using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>What one dream commit changed, for operators: counts and ids, never memory text.</summary>
internal static partial class DreamCommitLog
{
    /// <param name="staged">What the commit carried, or null when it carried no specialist's changes.</param>
    /// <param name="readCardUpdatedAt">The <c>UpdatedAt</c> of the card the run read; null when there was none.</param>
    public static void Write(
        ILogger logger, DreamRequest request, DreamCommitResult result, DreamStagedChanges? staged = null,
        DateTimeOffset? readCardUpdatedAt = null)
    {
        if (result.Discarded)
        {
            LogDiscarded(logger, request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);
            return;
        }

        LogCounts(
            logger, request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName,
            result.Created, result.Tombstoned, result.Dropped);
        // The result carries the live card, not whether this commit wrote it: a write leaves a dream-written card, newer than
        // the one read, holding the staged entries.
        if (staged?.CardEntries is { } entries && !result.CardConflict && !result.CardCleared
            && result.Card is { UpdatedBy: PeerCardAuthor.Dream } card && card.UpdatedAt != readCardUpdatedAt
            && card.Entries.SequenceEqual(entries, StringComparer.Ordinal))
        {
            LogCardWritten(
                logger, request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName, entries.Count,
                staged.CardEntriesRemoved, staged.CardRemovalSourceIds);
        }

        if (result.CardCleared)
        {
            LogCardCleared(logger, request.WorkspaceName, request.ObserverName, request.ObservedName);
        }

        if (result.CardKept)
        {
            LogCardKept(logger, request.WorkspaceName, request.ObserverName, request.ObservedName);
        }

        foreach (var (id, replacedBy) in result.Applied)
        {
            LogTombstone(logger, request.Type, request.WorkspaceName, id, replacedBy);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Dream {Type} of {Workspace} ({Observer}, {Observed}) committed: {Created} created, {Tombstoned} tombstoned, {Dropped} dropped.")]
    private static partial void LogCounts(
        ILogger logger, DreamType type, string workspace, string observer, string observed, int created, int tombstoned, int dropped);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dream {Type} of {Workspace} ({Observer}, {Observed}) wrote the card: {Entries} entries, {Removed} removed, justified by [{ConclusionIds}].")]
    private static partial void LogCardWritten(
        ILogger logger, DreamType type, string workspace, string observer, string observed, int entries, int removed, IReadOnlyList<string> conclusionIds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dream {Type} of {Workspace} ({Observer}, {Observed}) was discarded: the resource is being deleted.")]
    private static partial void LogDiscarded(ILogger logger, DreamType type, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dream {Type} of {Workspace} tombstoned conclusion {ConclusionId}, replaced by {ReplacementId}.")]
    private static partial void LogTombstone(ILogger logger, DreamType type, string workspace, string conclusionId, string replacementId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The card refresh after a deletion in {Workspace} ({Observer}, {Observed}) gave up: the card was cleared and one fresh refresh queued.")]
    private static partial void LogCardCleared(ILogger logger, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Error, Message = "The card refresh after a deletion in {Workspace} ({Observer}, {Observed}) gave up: the card written through the API meanwhile was kept. Check that it does not repeat a deleted fact.")]
    private static partial void LogCardKept(ILogger logger, string workspace, string observer, string observed);
}
