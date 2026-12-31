using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

internal static class ScopeObservers
{
    /// <summary>
    /// The observer of each scope that holds the session. The caller's transaction locks the session row, which every
    /// membership change takes exclusively, so the answer holds until it commits.
    /// </summary>
    public static async Task<HashSet<string>> OfSessionAsync(
        NachosDbContext db, long workspaceId, long sessionId, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<string>(
                "SELECT t.Name AS [Value] FROM dbo.ScopeSessions AS m JOIN dbo.Scopes AS t ON t.Id = m.ScopeId WHERE m.WorkspaceId = @workspace AND m.SessionId = @session AND m.RemovedAt IS NULL",
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Long("@session", sessionId))
            .ToListAsync(ct))
        .Select(ScopeRecord.ObserverName)
        .ToHashSet(StringComparer.Ordinal);
}
