using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <summary>Reads dream runs of one workspace; each statement has its own snapshot.</summary>
internal static class SqlDreamRunReader
{
    private const string Columns = """
        SELECT r.Id, r.PublicId, o.Name AS ObserverName, d.Name AS ObservedName, r.[Type], r.[Trigger], r.StartedAt, r.CompletedAt,
               r.Outcome, r.CardBefore, r.CardAfter, r.CardAfterUpdatedAt
        FROM dbo.DreamRuns AS r
        JOIN dbo.Collections AS c ON c.Id = r.CollectionId
        JOIN dbo.Peers AS o ON o.Id = c.ObserverPeerId
        JOIN dbo.Peers AS d ON d.Id = c.ObservedPeerId
        """;

    /// <summary>The runs of the pair {1} of the workspace {0}.</summary>
    internal const string ListSql = $"{Columns} WHERE r.WorkspaceId = {{0}} AND r.CollectionId = {{1}}";

    /// <summary>The run by its public id.</summary>
    internal const string RunSql =
        $"{Columns} WHERE r.WorkspaceId = @workspace AND r.PublicId = @run AND DATALENGTH(r.PublicId) = DATALENGTH(@run)";

    public static Task<Page<DreamRunRecord>> ListAsync(
        NachosDbContext db, long workspaceId, string workspaceName, long collectionId, PageRequest page, CancellationToken ct) =>
        Paging.ToPageAsync(
            db.Database.SqlQueryRaw<RunRow>(
                ListSql, workspaceId, collectionId),
            page,
            (rows, reverse) => reverse
                ? rows.OrderByDescending(row => row.StartedAt).ThenByDescending(row => row.Id)
                : rows.OrderBy(row => row.StartedAt).ThenBy(row => row.Id),
            row => ToRecord(row, workspaceName),
            ct);

    /// <summary>What the run created.</summary>
    internal const string CreatedSql = """
        SELECT c.Id, c.PublicId, o.Name AS ObserverName, d.Name AS ObservedName,
               CAST(NULL AS nvarchar(32)) AS ReplacedById, CAST(NULL AS tinyint) AS Cause
        FROM dbo.Conclusions AS c
        JOIN dbo.Collections AS p ON p.Id = c.CollectionId
        JOIN dbo.Peers AS o ON o.Id = p.ObserverPeerId
        JOIN dbo.Peers AS d ON d.Id = p.ObservedPeerId
        WHERE c.DreamCreatedRunId = @run AND c.WorkspaceId = @workspace
        """;

    /// <summary>What the run deleted, with what replaced it.</summary>
    internal const string DeletedSql = """
        SELECT c.Id, c.PublicId, o.Name AS ObserverName, d.Name AS ObservedName, n.PublicId AS ReplacedById, c.DreamDeleteCause AS Cause
        FROM dbo.Conclusions AS c
        JOIN dbo.Collections AS p ON p.Id = c.CollectionId
        JOIN dbo.Peers AS o ON o.Id = p.ObserverPeerId
        JOIN dbo.Peers AS d ON d.Id = p.ObservedPeerId
        LEFT JOIN dbo.Conclusions AS n ON n.Id = c.DreamReplacedById AND n.WorkspaceId = c.WorkspaceId
        WHERE c.DreamDeletedRunId = @run AND c.WorkspaceId = @workspace
        """;

    public static async Task<DreamRunDetail?> FindAsync(
        NachosDbContext db, long workspaceId, string workspaceName, string runId, CancellationToken ct)
    {
        var found = await db.Database
            .SqlQueryRaw<RunRow>(
                RunSql,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@run", runId))
            .ToListAsync(ct);
        if (found is not [var run])
        {
            return null;
        }

        var created = await db.Database
            .SqlQueryRaw<MarkedRow>(
                CreatedSql,
                SqlParameters.Long("@run", run.Id),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
        var deleted = await db.Database
            .SqlQueryRaw<MarkedRow>(
                DeletedSql,
                SqlParameters.Long("@run", run.Id),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
        return new DreamRunDetail(
            ToRecord(run, workspaceName),
            [.. created.OrderBy(row => row.Id).Select(row => new DreamRunCreation(row.PublicId, row.ObserverName, row.ObservedName))],
            [
                .. deleted.OrderBy(row => row.Id).Select(row => new DreamRunDeletion(
                    row.PublicId, row.ObserverName, row.ObservedName, row.ReplacedById, (DreamDeleteCause?)row.Cause)),
            ]);
    }

    private static DreamRunRecord ToRecord(RunRow row, string workspaceName) => new(
        row.PublicId,
        workspaceName,
        row.ObserverName,
        row.ObservedName,
        (DreamType)row.Type,
        (DreamTrigger)row.Trigger,
        row.StartedAt,
        row.CompletedAt,
        (DreamOutcome?)row.Outcome,
        DreamCardJson.Read(row.CardBefore, row.CardAfter, row.CardAfterUpdatedAt));

    private sealed record RunRow(
        long Id,
        string PublicId,
        string ObserverName,
        string ObservedName,
        byte Type,
        byte Trigger,
        DateTimeOffset StartedAt,
        DateTimeOffset? CompletedAt,
        byte? Outcome,
        string? CardBefore,
        string? CardAfter,
        DateTimeOffset? CardAfterUpdatedAt);

    private sealed record MarkedRow(long Id, string PublicId, string ObserverName, string ObservedName, string? ReplacedById, byte? Cause);
}
