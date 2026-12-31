using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <summary>
/// The support cascade (D7, D38): after conclusions are tombstoned, every live conclusion citing one of them whose sources
/// are now all gone (tombstoned or removed) is tombstoned too, round after round until no more fall. Runs inside the
/// caller's transaction, which has already tombstoned the starting rows.
/// </summary>
/// <remarks>
/// Each round first locks its candidates (X, by a no-op update in <c>Id</c> order) and only then re-evaluates them by a new
/// statement, whose snapshot starts once the locks are granted, as the deletion purge does: two writers that each remove
/// one of a conclusion's two sources serialize on it, and the second then sees both sources gone.
/// </remarks>
internal static class ConclusionSupportCascade
{
    /// <summary>One round: tombstones the dependents of <c>@frontier</c> that have no live source left.</summary>
    internal const string Round = """
        DECLARE @dependents TABLE (Id bigint PRIMARY KEY);
        INSERT @dependents (Id)
        SELECT DISTINCT cs.DerivedId FROM dbo.ConclusionSources AS cs JOIN OPENJSON(@frontier) WITH (Id bigint '$') AS f ON f.Id = cs.SourceId;
        UPDATE d SET DeletedAt = d.DeletedAt
        FROM dbo.Conclusions AS d WITH (FORCESEEK) JOIN @dependents AS x ON x.Id = d.Id
        WHERE d.WorkspaceId = @workspace AND d.DeletedAt IS NULL;
        UPDATE d SET DeletedAt = @now, DreamDeletedRunId = @dreamRun,
                     DreamDeleteCause = CASE WHEN @dreamRun IS NULL THEN NULL ELSE @unsupported END
        OUTPUT inserted.Id AS [Value]
        FROM dbo.Conclusions AS d WITH (FORCESEEK) JOIN @dependents AS x ON x.Id = d.Id
        WHERE d.WorkspaceId = @workspace AND d.DeletedAt IS NULL AND (
            -- A scope is a boundary: what it derived from anything it lost goes, whatever else supports it.
            EXISTS (SELECT 1 FROM dbo.Collections AS k JOIN dbo.Scopes AS t ON t.ObserverPeerId = k.ObserverPeerId WHERE k.Id = d.CollectionId)
            OR NOT EXISTS (
                SELECT 1 FROM dbo.ConclusionSources AS cs JOIN dbo.Conclusions AS src ON src.Id = cs.SourceId
                WHERE cs.DerivedId = d.Id AND src.WorkspaceId = d.WorkspaceId AND src.DeletedAt IS NULL));
        """;

    /// <summary>
    /// Tombstones the unsupported dependents of <paramref name="tombstonedIds"/>, transitively, marked with
    /// <paramref name="dreamRunId"/> when a dream run caused it, and returns their ids.
    /// </summary>
    public static async Task<IReadOnlyList<long>> RunAsync(
        NachosDbContext db,
        long workspaceId,
        IReadOnlyCollection<long> tombstonedIds,
        DateTimeOffset now,
        CancellationToken ct,
        long? dreamRunId = null)
    {
        ArgumentNullException.ThrowIfNull(tombstonedIds);
        var total = new List<long>();
        IReadOnlyCollection<long> frontier = tombstonedIds;
        while (frontier.Count > 0)
        {
            var fallen = await db.Database
                .SqlQueryRaw<long>(
                    Round,
                    SqlParameters.LongText("@frontier", JsonSerializer.Serialize(frontier.Distinct().Order())),
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Time("@now", now),
                    SqlParameters.OptionalLong("@dreamRun", dreamRunId),
                    SqlParameters.Byte("@unsupported", (byte)DreamDeleteCause.Unsupported))
                .ToListAsync(ct);
            total.AddRange(fallen);
            frontier = fallen;
        }

        return total;
    }
}
