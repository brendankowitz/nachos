using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>Entries are stored as a JSON array of strings; a set replaces the whole card (update, else insert)
/// and keeps the source ids of the entries it leaves unchanged (<see cref="CardProvenance.Retain"/>).</remarks>
internal sealed class SqlPeerCardStore(SqlStoreRuntime runtime) : IPeerCardStore
{
    public async Task<PeerCardRecord?> GetAsync(string workspaceName, string observerName, string observedName, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var row = (await db.Database
                .SqlQueryRaw<CardRow>(
                    """
                    SELECT c.Entries, c.EntrySources, c.UpdatedAt, c.UpdatedBy
                    FROM dbo.PeerCards AS c
                    JOIN dbo.Peers AS o ON o.Id = c.ObserverPeerId
                    JOIN dbo.Peers AS d ON d.Id = c.ObservedPeerId
                    WHERE c.WorkspaceId = @workspace
                      AND o.Name = @observer AND DATALENGTH(o.Name) = DATALENGTH(@observer)
                      AND d.Name = @observed AND DATALENGTH(d.Name) = DATALENGTH(@observed)
                    """,
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Text("@observer", observerName),
                    SqlParameters.Text("@observed", observedName))
                .ToListAsync(ct))
            .SingleOrDefault();
        return row is null ? null : ToRecord(row, workspaceName, observerName, observedName);
    }

    internal static PeerCardRecord ToRecord(CardRow row, string workspaceName, string observerName, string observedName) =>
        new(
            workspaceName,
            observerName,
            observedName,
            JsonSerializer.Deserialize<string[]>(row.Entries) ?? throw new InvalidOperationException("A stored peer card is JSON null."),
            row.UpdatedAt,
            (PeerCardAuthor)row.UpdatedBy)
        {
            EntrySources = ReadSources(row.EntrySources),
        };

    /// <summary>The <c>EntrySources</c> column's form of <paramref name="sources"/>: NULL when no entry has any.</summary>
    internal static SqlParameter SourcesParameter(IReadOnlyDictionary<string, IReadOnlyList<string>> sources) =>
        new("@sources", SqlDbType.NVarChar, -1) { Value = sources.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(sources) };

    // The column has no CHECK, so it can hold any text. A value of another shape means no sources are known, so it neither
    // fails the card read nor marks an entry as having lost its evidence.
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadSources(string? stored)
    {
        if (stored is null)
        {
            return CardProvenance.None;
        }

        try
        {
            return (JsonSerializer.Deserialize<Dictionary<string, string?[]?>>(stored) ?? [])
                .Where(pair => pair.Value is { Length: > 0 } ids && ids.All(id => id is not null))
                .ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value!, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return CardProvenance.None;
        }
    }

    /// <remarks>
    /// One transaction behind the workspace's S lock (spec §13.1), then the pair's support lock
    /// (<see cref="SqlConclusionStore.LockSupportAsync"/>), then the card and last the pair's dream runs. A dream commit may
    /// write its run before the card, so without the support lock the two could each hold what the other waits for.
    /// Concurrent first sets race on the unique key; the loser of the insert then updates the winner's row. Lock contention
    /// is retried (<see cref="DeadlockRetry"/>).
    /// </remarks>
    public async Task<PeerCardRecord> SetAsync(
        string workspaceName,
        string observerName,
        string observedName,
        IReadOnlyList<string> entries,
        PeerCardAuthor updatedBy,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(entries);
        string[] owned = [.. entries];
        return await DeadlockRetry.RunAsync(
            attempt => SetOnceAsync(workspaceName, observerName, observedName, owned, updatedBy, attempt), ct);
    }

    private async Task<PeerCardRecord> SetOnceAsync(
        string workspaceName, string observerName, string observedName, string[] owned, PeerCardAuthor updatedBy, CancellationToken ct)
    {
        var stored = JsonSerializer.Serialize(owned);
        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);
        var observer = await RequirePeerIdAsync(db, workspaceId, workspaceName, observerName, ct);
        var observed = await RequirePeerIdAsync(db, workspaceId, workspaceName, observedName, ct);

        if (await SqlDreamStore.FindCollectionIdAsync(db, workspaceId, observer, observed, ct) is { } known)
        {
            await SqlConclusionStore.LockSupportAsync(db, [known], ct);
        }

        // The ids of unchanged entries are carried over from the row as it is under its update lock.
        async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> RetainedAsync()
        {
            var row = (await db.Database
                    .SqlQueryRaw<CardRow>(
                        """
                        SELECT Entries, EntrySources, UpdatedAt, UpdatedBy FROM dbo.PeerCards WITH (UPDLOCK, ROWLOCK)
                        WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed
                        """,
                        SqlParameters.Long("@workspace", workspaceId),
                        SqlParameters.Long("@observer", observer),
                        SqlParameters.Long("@observed", observed))
                    .ToListAsync(ct))
                .SingleOrDefault();
            if (row is null)
            {
                return CardProvenance.None;
            }

            var previous = ToRecord(row, workspaceName, observerName, observedName);
            return CardProvenance.Retain(previous.Entries, previous.EntrySources, owned);
        }

        object[] Parameters(IReadOnlyDictionary<string, IReadOnlyList<string>> sources) =>
        [
            SqlParameters.Long("@workspace", workspaceId),
            SqlParameters.Long("@observer", observer),
            SqlParameters.Long("@observed", observed),
            SqlParameters.LongText("@entries", stored),
            SourcesParameter(sources),
            SqlParameters.Time("@now", now),
            SqlParameters.Byte("@by", (byte)updatedBy),
        ];
        // In SQL, so it also moves past a card another writer inserted since the read above found none.
        const string Update = """
            UPDATE dbo.PeerCards SET Entries = @entries, EntrySources = @sources,
                UpdatedAt = CASE WHEN @now > UpdatedAt THEN @now ELSE DATEADD(NANOSECOND, 100, UpdatedAt) END,
                UpdatedBy = @by
            OUTPUT inserted.UpdatedAt AS [Value]
            WHERE WorkspaceId = @workspace AND ObserverPeerId = @observer AND ObservedPeerId = @observed
            """;
        async Task<DateTimeOffset?> UpdateAsync(IReadOnlyDictionary<string, IReadOnlyList<string>> sources) =>
            (await db.Database.SqlQueryRaw<DateTimeOffset>(Update, Parameters(sources)).ToListAsync(ct))
                .Select(value => (DateTimeOffset?)value)
                .SingleOrDefault();

        var retained = await RetainedAsync();
        var updatedAt = await UpdateAsync(retained);
        if (updatedAt is null)
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT dbo.PeerCards (WorkspaceId, ObserverPeerId, ObservedPeerId, Entries, EntrySources, UpdatedAt, UpdatedBy)
                    VALUES (@workspace, @observer, @observed, @entries, @sources, @now, @by)
                    """,
                    Parameters(retained),
                    ct);
                updatedAt = now;
            }
            catch (Exception ex) when (SqlErrors.IsUniqueViolation(ex))
            {
                retained = await RetainedAsync();
                updatedAt = await UpdateAsync(retained);
            }
        }

        // Looked up again: a dream that created the pair's collection meanwhile had its card write serialized by the card's row.
        if (await SqlDreamStore.FindCollectionIdAsync(db, workspaceId, observer, observed, ct) is { } collectionId)
        {
            await SqlDreamHistory.ForgetCardsAsync(db, workspaceId, [collectionId], ct);
        }

        await transaction.CommitAsync(ct);
        return new PeerCardRecord(workspaceName, observerName, observedName, [.. owned], updatedAt!.Value, updatedBy)
        {
            EntrySources = retained,
        };
    }

    private static async Task<long> RequirePeerIdAsync(
        NachosDbContext db, long workspaceId, string workspaceName, string peerName, CancellationToken ct) =>
        await db.Peers.Named(workspaceId, peerName).Select(p => (long?)p.Id).FirstOrDefaultAsync(ct)
            ?? throw Lookups.PeerNotFound(workspaceName, peerName);

    internal sealed record CardRow(string Entries, string? EntrySources, DateTimeOffset UpdatedAt, byte UpdatedBy);
}
