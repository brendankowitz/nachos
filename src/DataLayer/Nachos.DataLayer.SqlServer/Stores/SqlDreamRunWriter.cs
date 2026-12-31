using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;
using DreamPayload = Nachos.DataLayer.SqlServer.Storage.DreamEnqueue.DreamPayload;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <summary>
/// The dream run of one work item, as one commit writes it. The row is inserted by the first change that needs its id, so a
/// commit that changes nothing leaves none. It runs in the commit's transaction, under the item's update lock and the
/// collection's support lock; only a deletion or a card write, which remove the card copies under that support lock, also
/// write the row.
/// </summary>
internal sealed class SqlDreamRunWriter(
    NachosDbContext db, long workspaceId, long collectionId, long workItemId, DreamRequest request, JsonObject payload)
{
    internal const string IdSql =
        "SELECT Id AS [Value] FROM dbo.DreamRuns WHERE WorkItemId = @item";

    internal const string CardSql =
        "SELECT CardBefore, CardAfter, CardAfterUpdatedAt FROM dbo.DreamRuns WHERE Id = @id";

    internal const string RecordCardSql =
        "UPDATE dbo.DreamRuns SET CardBefore = @before, CardAfter = @after, CardAfterUpdatedAt = @updatedAt WHERE Id = @id";

    internal const string CompleteSql =
        "UPDATE r SET CompletedAt = @now, Outcome = @outcome FROM dbo.DreamRuns AS r WITH (FORCESEEK) WHERE r.WorkItemId = @item";

    private long? _id;

    /// <summary>The run's id; the row is inserted when none of the item's commits has yet.</summary>
    public async Task<long> IdAsync(CancellationToken ct)
    {
        if (_id is null)
        {
            var found = await db.Database
                .SqlQueryRaw<long>(
                    IdSql,
                    SqlParameters.Long("@item", workItemId))
                .ToListAsync(ct);
            _id = found is [var id] ? id : await InsertAsync(ct);
        }

        return _id.Value;
    }

    /// <summary>
    /// Records that this commit changed the card from <paramref name="before"/> to <paramref name="after"/>, with no copy of
    /// either when <paramref name="keepsNoText"/> says so.
    /// </summary>
    public async Task RecordCardAsync(PeerCardRecord? before, PeerCardRecord after, bool keepsNoText, CancellationToken ct)
    {
        var runId = await IdAsync(ct);
        var row = (await db.Database
                .SqlQueryRaw<CardRow>(
                    CardSql, SqlParameters.Long("@id", runId))
                .ToListAsync(ct))
            .Single();
        var history = DreamCardJson.Read(row.CardBefore, row.CardAfter, row.CardAfterUpdatedAt);
        var standing = await StandingAsync(
            runId, (before?.EntrySources ?? CardProvenance.None).Concat(history.Before?.EntrySources ?? CardProvenance.None), ct);
        var recorded = history.Record(before, after, keepsNoText, standing.Contains);
        await db.Database.ExecuteSqlRawAsync(
            RecordCardSql,
            [
                SqlParameters.OptionalLongText("@before", DreamCardJson.Write(recorded.Before)),
                SqlParameters.OptionalLongText("@after", DreamCardJson.Write(recorded.After)),
                SqlParameters.OptionalTime("@updatedAt", recorded.AfterUpdatedAt),
                SqlParameters.Long("@id", runId),
            ],
            ct);
    }

    /// <summary>Ends the item's run, if any of its commits, this one included, recorded one.</summary>
    public async Task CompleteAsync(DreamOutcome outcome, DateTimeOffset now, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(
            CompleteSql,
            [
                SqlParameters.Time("@now", now),
                SqlParameters.Byte("@outcome", (byte)outcome),
                SqlParameters.Long("@item", workItemId),
            ],
            ct);

    private async Task<long> InsertAsync(CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<long>(
                """
                INSERT dbo.DreamRuns (PublicId, WorkspaceId, CollectionId, WorkItemId, [Type], [Trigger], StartedAt)
                OUTPUT inserted.Id AS [Value]
                VALUES (@publicId, @workspace, @collection, @item, @type, @trigger, @startedAt)
                """,
                SqlParameters.Text("@publicId", PublicId.New()),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@collection", collectionId),
                SqlParameters.Long("@item", workItemId),
                SqlParameters.Byte("@type", (byte)request.Type),
                // The stored trigger: a promotion may have changed it since the caller read the request.
                SqlParameters.Byte("@trigger", (byte)DreamPayload.RequestOf(request.WorkspaceName, payload).Trigger),
                SqlParameters.Time("@startedAt", DreamPayload.StartedAt(payload)))
            .ToListAsync(ct))
        .Single();

    /// <summary>Those of the given conclusions that are live, or that the run tombstoned and left restorable.</summary>
    internal const string StandingSql = """
        SELECT c.PublicId AS [Value] FROM dbo.Conclusions AS c
        JOIN OPENJSON(@ids) AS j ON c.PublicId = j.[value] COLLATE Latin1_General_100_BIN2_UTF8 AND DATALENGTH(c.PublicId) = DATALENGTH(j.[value])
        WHERE c.WorkspaceId = @workspace AND c.CollectionId = @collection
          AND (c.DeletedAt IS NULL OR (c.DreamDeletedRunId = @run AND c.RestorableUntil IS NOT NULL))
        """;

    /// <summary>The cited conclusions of the run's collection that are live, or that this run itself tombstoned and left restorable.
    /// One it deleted for good does not stand: no later deletion by the user would find a window to end.</summary>
    private async Task<HashSet<string>> StandingAsync(
        long runId, IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> entrySources, CancellationToken ct)
    {
        var ids = entrySources.SelectMany(pair => pair.Value).Distinct(StringComparer.Ordinal).ToList();
        var rows = ids.Count == 0
            ? []
            : await db.Database
                .SqlQueryRaw<string>(
                    StandingSql,
                    SqlParameters.LongText("@ids", JsonSerializer.Serialize(ids)),
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Long("@collection", collectionId),
                    SqlParameters.Long("@run", runId))
                .ToListAsync(ct);
        return rows.ToHashSet(StringComparer.Ordinal);
    }

    private sealed record CardRow(string? CardBefore, string? CardAfter, DateTimeOffset? CardAfterUpdatedAt);
}
