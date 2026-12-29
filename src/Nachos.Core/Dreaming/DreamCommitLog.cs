using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>What one dream commit changed, for operators: counts and ids, never memory text.</summary>
internal static partial class DreamCommitLog
{
    public static void Write(ILogger logger, DreamRequest request, DreamCommitResult result)
    {
        LogCounts(
            logger, request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName,
            result.Created, result.Tombstoned, result.Dropped);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Dream {Type} of {Workspace} tombstoned conclusion {ConclusionId}, replaced by {ReplacementId}.")]
    private static partial void LogTombstone(ILogger logger, DreamType type, string workspace, string conclusionId, string replacementId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The card refresh after a deletion in {Workspace} ({Observer}, {Observed}) gave up: the card was cleared and one fresh refresh queued.")]
    private static partial void LogCardCleared(ILogger logger, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Error, Message = "The card refresh after a deletion in {Workspace} ({Observer}, {Observed}) gave up: the card written through the API meanwhile was kept. Check that it does not repeat a deleted fact.")]
    private static partial void LogCardKept(ILogger logger, string workspace, string observer, string observed);
}
