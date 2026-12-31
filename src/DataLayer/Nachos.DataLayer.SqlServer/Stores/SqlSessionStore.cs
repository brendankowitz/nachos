using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.SqlServer.Entities;
using Nachos.DataLayer.SqlServer.Filtering;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>
/// Every write is admitted by <see cref="WriteAdmission"/> (spec §13.1) in its own transaction; membership changes then
/// follow the lock order documented on <see cref="Upserts"/>.
/// </remarks>
internal sealed class SqlSessionStore(SqlStoreRuntime runtime) : ISessionStore
{
    public async Task<SessionRecord> GetOrCreateAsync(
        string workspaceName,
        string name,
        JsonObject? metadata,
        JsonObject? configuration,
        IReadOnlyDictionary<string, SessionPeerConfig>? peers,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ColumnLimits.RequireName(name);
        ColumnLimits.RequireNames(peers?.Keys ?? []);
        var storedMetadata = SqlJson.ToStorage(metadata, JsonField.Metadata);
        var storedConfiguration = SqlJson.ToStorage(configuration, JsonField.Configuration);
        await using var db = await runtime.OpenAsync(ct);

        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);

        var session = await EnsureSessionAsync(db, workspaceId, name, storedMetadata, storedConfiguration, now, ct);
        if (session.LifecycleState == WriteAdmission.Deleting)
        {
            throw WriteAdmission.SessionDeleting();
        }

        if (peers is { Count: > 0 })
        {
            await WriteAdmission.LockSessionAsync(db, workspaceName, name, session.Id, ct);
            var key = new SessionKey(workspaceId, session.Id);
            await MembershipWindows.FenceAsync(db, key, at: null, ct);
            await Upserts.ActivateMembersAsync(db, key, peers, now, ct);
        }

        await transaction.CommitAsync(ct);
        return session.ToRecord(workspaceName);
    }

    public async Task<SessionRecord> CloneAsync(string workspaceName, SessionClone clone, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(clone);
        ColumnLimits.RequireName(clone.CloneName);
        if (clone.Idempotency is { } given)
        {
            ColumnLimits.RequireIdempotency(given.Key, given.RequestHash);
        }

        await using var db = await runtime.OpenAsync(ct);
        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // The source row's update lock: appends and membership changes wait, so messages and windows are one cut.
        var source = await WriteAdmission.AdmitSessionForMembershipAsync(db, workspaceName, clone.SourceName, ct);
        var idempotency = clone.Idempotency;
        if (idempotency?.SessionCreatedAt is { } incarnation
            && incarnation != await db.Sessions.AsNoTracking().Where(s => s.Id == source.SessionId).Select(s => s.CreatedAt)
                .SingleAsync(ct))
        {
            throw Lookups.SessionNotFound(workspaceName, clone.SourceName);
        }

        // A plain read, so a repeat does not copy the session to learn it is one. The range lock on the key is taken only
        // after the copy: the key index is shared by all workspaces, and appends elsewhere must not wait for a clone.
        var keyHash = idempotency is null ? null : SHA256.HashData(Encoding.UTF8.GetBytes(idempotency.Key));
        if (idempotency is not null
            && await SqlMessageStore.IsIdempotencyKeyLiveAsync(db, source.WorkspaceId, keyHash!, now, ct))
        {
            throw new IdempotencyDuplicateException(idempotency.Key);
        }

        var through = await ThroughSeqAsync(db, workspaceName, source, clone, ct);
        var sequences = await db.Messages.AsNoTracking()
            .Where(message => message.SessionId == source.SessionId && message.Seq <= through)
            .OrderBy(message => message.Seq)
            .Select(message => message.Seq)
            .Take(clone.MaxMessages + 1)
            .ToListAsync(ct);
        if (sequences.Count > clone.MaxMessages)
        {
            throw SessionCloneLimit.Exceeded(clone.MaxMessages);
        }

        var created = await InsertCloneAsync(db, workspaceName, source, clone.CloneName, through, now, ct);
        var ids = JsonSerializer.Serialize(sequences.Select((seq, index) => new { n = index + 1, s = seq, p = PublicId.New() }));
        await db.Database.ExecuteSqlRawAsync(
            CopyRows,
            [
                SqlParameters.Long("@workspace", source.WorkspaceId),
                SqlParameters.Long("@source", source.SessionId),
                SqlParameters.Long("@clone", created.Id),
                SqlParameters.Long("@through", through),
                SqlParameters.LongText("@ids", ids),
                SqlParameters.Int("@batch", CopyBatchRows),
                SqlParameters.Time("@now", now),
            ],
            ct);

        var record = created.ToRecord(workspaceName);
        if (idempotency is not null)
        {
            var body = ReentryGuard.Invoke(idempotency.SerializeResponse, created.ToRecord(workspaceName));
            // The claim holds until commit, so it is the last thing before the record. A request that took the key during
            // the copy makes this a duplicate, which rolls the copy back.
            await SqlMessageStore.ClaimIdempotencyKeyAsync(db, source.WorkspaceId, idempotency.Key, keyHash!, now, ct);
            await SqlMessageStore.InsertIdempotencyRecordAsync(
                db, source.WorkspaceId, idempotency.Key, idempotency.RequestHash, idempotency.ResponseStatus, idempotency.Ttl,
                keyHash!, body, now, ct);
        }

        await transaction.CommitAsync(ct);
        return record;
    }

    private static async Task<long> ThroughSeqAsync(
        NachosDbContext db, string workspaceName, SessionKey source, SessionClone clone, CancellationToken ct)
    {
        if (clone.ThroughMessageId is not { } messageId)
        {
            return (await db.Sessions.AsNoTracking().Where(s => s.Id == source.SessionId).Select(s => s.NextMessageSeq)
                .SingleAsync(ct)) - 1;
        }

        return await db.Messages.AsNoTracking().Identified(source.SessionId, messageId)
            .Select(message => (long?)message.Seq).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException(
                $"Message '{messageId}' not found in session '{clone.SourceName}' of workspace '{workspaceName}'.");
    }

    /// <remarks>A fence above the cut is lowered to it, so every message the clone later receives is read by its windows.</remarks>
    private static async Task<SessionEntity> InsertCloneAsync(
        NachosDbContext db, string workspaceName, SessionKey source, string name, long through, DateTimeOffset now,
        CancellationToken ct)
    {
        try
        {
            return (await db.Sessions
                .FromSqlRaw(
                    """
                    INSERT dbo.Sessions (WorkspaceId, Name, LifecycleState, NextMessageSeq, Metadata, InternalMetadata, Configuration, CreatedAt, MembershipFenceSeq)
                    OUTPUT inserted.*
                    SELECT WorkspaceId, @name, 0, @through + 1, Metadata, InternalMetadata, Configuration, @now,
                           CASE WHEN MembershipFenceSeq > @through + 1 THEN @through + 1 ELSE MembershipFenceSeq END
                    FROM dbo.Sessions WHERE Id = @source
                    """,
                    SqlParameters.Text("@name", name),
                    SqlParameters.Long("@through", through),
                    SqlParameters.Time("@now", now),
                    SqlParameters.Long("@source", source.SessionId))
                .AsNoTracking()
                .ToListAsync(ct)).Single();
        }
        catch (Exception ex) when (SqlErrors.IsUniqueViolation(ex))
        {
            throw new ConflictException($"Session '{name}' already exists in workspace '{workspaceName}'.");
        }
    }

    /// <summary>
    /// The most rows one statement of a clone inserts. SQL Server replaces a statement's row locks with a table lock at
    /// about 5,000, which would block every workspace's writes until the clone commits.
    /// </summary>
    private const int CopyBatchRows = 1000;

    /// <summary>
    /// Copies the source's messages through <c>@through</c> (new public ids from <c>@ids</c>, by <c>Seq</c>), their
    /// chunks, and its memberships and windows into <c>@clone</c>, <c>@batch</c> rows a statement. A chunk that still
    /// waits for its vector is dated <c>@now</c>, so it queues behind what was waiting before the clone.
    /// </summary>
    /// <remarks>
    /// Keep <c>OPTION (LOOP JOIN)</c>: it makes the foreign key checks seek. Without it they scan, and take page locks
    /// on <c>dbo.Messages</c> that other workspaces' appends wait for until commit.
    /// </remarks>
    private const string CopyRows =
        """
        CREATE TABLE #ids (N INT NOT NULL PRIMARY KEY, Seq BIGINT NOT NULL, PublicId NVARCHAR(32) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL);
        INSERT #ids (N, Seq, PublicId)
        SELECT j.n, j.s, j.p FROM OPENJSON(@ids) WITH (n INT '$.n', s BIGINT '$.s', p NVARCHAR(32) '$.p') AS j;

        DECLARE @done INT = 0, @count INT = (SELECT COUNT(*) FROM #ids);
        WHILE @done < @count
        BEGIN
            INSERT dbo.Messages (WorkspaceId, SessionId, PeerId, PublicId, Seq, Content, TokenCount, Metadata, InternalMetadata, CreatedAt)
            SELECT m.WorkspaceId, @clone, m.PeerId, i.PublicId, m.Seq, m.Content, m.TokenCount, m.Metadata, m.InternalMetadata, m.CreatedAt
            FROM #ids AS i
            JOIN dbo.Messages AS m ON m.SessionId = @source AND m.Seq = i.Seq
            WHERE i.N > @done AND i.N <= @done + @batch
            OPTION (LOOP JOIN);
            SET @done += @batch;
        END;

        CREATE TABLE #chunks (N INT IDENTITY(1, 1) PRIMARY KEY, ChunkId BIGINT NOT NULL, MessageId BIGINT NOT NULL);
        INSERT #chunks (ChunkId, MessageId)
        SELECT e.Id, c.Id
        FROM #ids AS i
        JOIN dbo.Messages AS m ON m.SessionId = @source AND m.Seq = i.Seq
        JOIN dbo.MessageEmbeddings AS e ON e.MessageId = m.Id
        JOIN dbo.Messages AS c ON c.SessionId = @clone AND c.Seq = i.Seq
        ORDER BY i.N, e.ChunkIndex;

        SELECT @done = 0, @count = COUNT(*) FROM #chunks;
        WHILE @done < @count
        BEGIN
            INSERT dbo.MessageEmbeddings (WorkspaceId, MessageId, SessionId, ChunkIndex, Content, Embedding, SyncState, Attempts, CreatedAt)
            SELECT e.WorkspaceId, x.MessageId, @clone, e.ChunkIndex, e.Content, e.Embedding, e.SyncState, e.Attempts,
                   CASE WHEN e.SyncState = 1 THEN e.CreatedAt ELSE @now END
            FROM #chunks AS x
            JOIN dbo.MessageEmbeddings AS e ON e.Id = x.ChunkId
            WHERE x.N > @done AND x.N <= @done + @batch
            OPTION (LOOP JOIN);
            SET @done += @batch;
        END;

        CREATE TABLE #members (N INT IDENTITY(1, 1) PRIMARY KEY, PeerId BIGINT NOT NULL);
        INSERT #members (PeerId)
        SELECT PeerId FROM dbo.SessionPeers WHERE WorkspaceId = @workspace AND SessionId = @source ORDER BY PeerId;

        SELECT @done = 0, @count = COUNT(*) FROM #members;
        WHILE @done < @count
        BEGIN
            INSERT dbo.SessionPeers (WorkspaceId, SessionId, PeerId, Configuration, JoinedAt, LeftAt, LegacyJoinedAt, LegacyLeftAt)
            SELECT s.WorkspaceId, @clone, s.PeerId, s.Configuration, s.JoinedAt, s.LeftAt, s.LegacyJoinedAt, s.LegacyLeftAt
            FROM #members AS x
            JOIN dbo.SessionPeers AS s ON s.WorkspaceId = @workspace AND s.SessionId = @source AND s.PeerId = x.PeerId
            WHERE x.N > @done AND x.N <= @done + @batch
            OPTION (LOOP JOIN);
            SET @done += @batch;
        END;

        CREATE TABLE #windows (N INT IDENTITY(1, 1) PRIMARY KEY, PeerId BIGINT NOT NULL, FromSeq BIGINT NOT NULL, ToSeq BIGINT NULL);
        INSERT #windows (PeerId, FromSeq, ToSeq)
        SELECT PeerId,
               CASE WHEN FromSeq > @through + 1 THEN @through + 1 ELSE FromSeq END,
               CASE WHEN ToSeq > @through + 1 THEN @through + 1 ELSE ToSeq END
        FROM dbo.SessionPeerWindows
        WHERE WorkspaceId = @workspace AND SessionId = @source AND (ToSeq IS NULL OR FromSeq <= @through)
        ORDER BY PeerId, FromSeq;

        SELECT @done = 0, @count = COUNT(*) FROM #windows;
        WHILE @done < @count
        BEGIN
            INSERT dbo.SessionPeerWindows (WorkspaceId, SessionId, PeerId, FromSeq, ToSeq)
            SELECT @workspace, @clone, PeerId, FromSeq, ToSeq FROM #windows WHERE N > @done AND N <= @done + @batch
            OPTION (LOOP JOIN);
            SET @done += @batch;
        END;

        DROP TABLE #ids, #chunks, #members, #windows;
        """;

    public async Task<SessionRecord?> GetAsync(string workspaceName, string name, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);

        if (await Lookups.FindWorkspaceIdAsync(db, workspaceName, ct) is not { } workspaceId)
        {
            return null;
        }

        return (await db.Sessions.AsNoTracking().Named(workspaceId, name).FirstOrDefaultAsync(ct))?.ToRecord(workspaceName);
    }

    public async Task<SessionRecord> UpdateAsync(
        string workspaceName, string name, JsonObject? metadata, JsonObject? configuration, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        var storedMetadata = SqlJson.ToStorageOptional(metadata, JsonField.Metadata);
        var storedConfiguration = SqlJson.ToStorageOptional(configuration, JsonField.Configuration);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // The update takes the session row's exclusive lock itself, after the workspace's S (spec §13.1).
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);
        var updated = await JsonUpdate.ApplyAsync(
            db.Sessions,
            "dbo.Sessions",
            "WorkspaceId = @workspace AND Name = @name AND DATALENGTH(Name) = DATALENGTH(@name) AND LifecycleState <> 2",
            storedMetadata,
            storedConfiguration,
            [SqlParameters.Long("@workspace", workspaceId), SqlParameters.Text("@name", name)],
            ct);
        if (updated is null)
        {
            // Nothing to change, or no row matched: a missing session, or one being deleted.
            updated = await db.Sessions.AsNoTracking().Named(workspaceId, name).FirstOrDefaultAsync(ct)
                ?? throw Lookups.SessionNotFound(workspaceName, name);
            if (updated.LifecycleState == WriteAdmission.Deleting)
            {
                throw WriteAdmission.SessionDeleting();
            }
        }

        await transaction.CommitAsync(ct);
        return updated.ToRecord(workspaceName);
    }

    public async Task<Page<SessionRecord>> ListAsync(
        string workspaceName, FilterNode? filter, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        var (where, parameters) = SqlFilterCompiler.Compile(filter, ResourceKind.Session, "t");
        await using var db = await runtime.OpenAsync(ct);

        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var rows = db.Sessions
            .FromSqlRaw(
                string.Concat("SELECT * FROM dbo.Sessions AS t WHERE t.WorkspaceId = @workspace AND ", where),
                [SqlParameters.Long("@workspace", workspaceId), .. parameters])
            .AsNoTracking();
        return await Paging.ToFilteredPageAsync(rows, page, InCreationOrder, session => session.ToRecord(workspaceName), ct);
    }

    public async Task AddPeersAsync(
        string workspaceName,
        string sessionName,
        IReadOnlyDictionary<string, SessionPeerConfig> peers,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ColumnLimits.RequireNames(peers.Keys);
        await using var db = await runtime.OpenAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var session = await WriteAdmission.AdmitSessionForMembershipAsync(db, workspaceName, sessionName, ct);
        await MembershipWindows.FenceAsync(db, session, at: null, ct);
        await Upserts.ActivateMembersAsync(db, session, peers, runtime.Clock.GetUtcNow(), ct);
        await transaction.CommitAsync(ct);
    }

    public async Task SetPeersAsync(
        string workspaceName,
        string sessionName,
        IReadOnlyDictionary<string, SessionPeerConfig> peers,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ColumnLimits.RequireNames(peers.Keys);
        await using var db = await runtime.OpenAsync(ct);

        var now = runtime.Clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var session = await WriteAdmission.AdmitSessionForMembershipAsync(db, workspaceName, sessionName, ct);
        await MembershipWindows.FenceAsync(db, session, at: null, ct);
        await Upserts.ActivateMembersAsync(db, session, peers, now, ct);

        // Every listed peer is now an active member, so "not listed" is "not among the given names".
        var names = new JsonArray([.. peers.Keys.Select(key => (JsonNode)key)]).ToJsonString();
        await MembershipWindows.CloseAsync(db, session, names, exceptNamed: true, ct);
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE m SET LeftAt = @now
            FROM dbo.SessionPeers AS m
            JOIN dbo.Peers AS p ON p.WorkspaceId = m.WorkspaceId AND p.Id = m.PeerId
            WHERE m.WorkspaceId = @workspace AND m.SessionId = @session AND m.LeftAt IS NULL
              AND NOT EXISTS (
                SELECT 1 FROM OPENJSON(@names) AS n
                WHERE n.[value] COLLATE Latin1_General_100_BIN2 = p.Name AND DATALENGTH(n.[value]) = DATALENGTH(p.Name))
            """,
            [
                SqlParameters.Time("@now", now),
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.LongText("@names", names),
            ],
            ct);
        await transaction.CommitAsync(ct);
    }

    public async Task RemovePeersAsync(
        string workspaceName, string sessionName, IReadOnlyList<string> peerNames, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var session = await WriteAdmission.AdmitSessionForMembershipAsync(db, workspaceName, sessionName, ct);
        await MembershipWindows.FenceAsync(db, session, at: null, ct);
        var names = new JsonArray([.. peerNames.Select(name => (JsonNode)name)]).ToJsonString();
        await MembershipWindows.CloseAsync(db, session, names, exceptNamed: false, ct);
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE m SET LeftAt = @now
            FROM dbo.SessionPeers AS m
            JOIN dbo.Peers AS p ON p.WorkspaceId = m.WorkspaceId AND p.Id = m.PeerId
            WHERE m.WorkspaceId = @workspace AND m.SessionId = @session AND m.LeftAt IS NULL
              AND EXISTS (
                SELECT 1 FROM OPENJSON(@names) AS n
                WHERE n.[value] COLLATE Latin1_General_100_BIN2 = p.Name AND DATALENGTH(n.[value]) = DATALENGTH(p.Name))
            """,
            [
                SqlParameters.Time("@now", runtime.Clock.GetUtcNow()),
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.LongText("@names", names),
            ],
            ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<Page<PeerRecord>> ListPeersAsync(
        string workspaceName, string sessionName, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);

        var session = await Lookups.RequireSessionAsync(db, workspaceName, sessionName, ct);
        var rows = db.Peers.AsNoTracking().Where(peer => db.SessionPeers.Any(member =>
            member.WorkspaceId == session.WorkspaceId
            && member.SessionId == session.SessionId
            && member.PeerId == peer.Id
            && member.LeftAt == null));
        return await Paging.ToPageAsync(rows, page, SqlPeerStore.InCreationOrder, peer => peer.ToRecord(workspaceName), ct);
    }

    public async Task<SessionPeerConfig> GetPeerConfigAsync(
        string workspaceName, string sessionName, string peerName, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);

        var session = await Lookups.RequireSessionAsync(db, workspaceName, sessionName, ct);
        var stored = await ActiveMember(db, session, peerName).Select(member => member.Configuration).FirstOrDefaultAsync(ct)
            ?? throw NotAnActiveMember(sessionName, peerName);
        return Records.DeserializePeerConfig(stored);
    }

    public async Task SetPeerConfigAsync(
        string workspaceName, string sessionName, string peerName, SessionPeerConfig config, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var session = await WriteAdmission.AdmitSessionForMembershipAsync(db, workspaceName, sessionName, ct);
        var updated = await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE m SET Configuration = @config
            FROM dbo.SessionPeers AS m
            JOIN dbo.Peers AS p ON p.WorkspaceId = m.WorkspaceId AND p.Id = m.PeerId
            WHERE m.WorkspaceId = @workspace AND m.SessionId = @session AND m.LeftAt IS NULL
              AND p.Name = @peer AND DATALENGTH(p.Name) = DATALENGTH(@peer)
            """,
            [
                SqlParameters.LongText("@config", Records.Serialize(config)),
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.Text("@peer", peerName),
            ],
            ct);
        if (updated == 0)
        {
            throw NotAnActiveMember(sessionName, peerName);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<bool> IsActiveMemberAsync(
        string workspaceName, string sessionName, string peerName, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        await using var db = await runtime.OpenAsync(ct);

        var session = await Lookups.RequireSessionAsync(db, workspaceName, sessionName, ct);
        return await ActiveMember(db, session, peerName).AnyAsync(ct);
    }

    internal static IQueryable<SessionEntity> InCreationOrder(IQueryable<SessionEntity> sessions, bool reverse) =>
        reverse
            ? sessions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            : sessions.OrderBy(s => s.CreatedAt).ThenBy(s => s.Id);

    /// <summary>Returns the session, inserting it when missing (see <see cref="Upserts"/> for the race handling).</summary>
    private static async Task<SessionEntity> EnsureSessionAsync(
        NachosDbContext db,
        long workspaceId,
        string name,
        string metadata,
        string configuration,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (await db.Sessions.AsNoTracking().Named(workspaceId, name).FirstOrDefaultAsync(ct) is { } existing)
        {
            return existing;
        }

        try
        {
            // Fenced at 1: a new session has no timestamp membership to keep (Sessions.MembershipFenceSeq).
            var inserted = await db.Sessions
                .FromSqlRaw(
                    "INSERT dbo.Sessions (WorkspaceId, Name, LifecycleState, Metadata, Configuration, CreatedAt, MembershipFenceSeq) OUTPUT inserted.* VALUES (@workspace, @name, 0, @metadata, @configuration, @now, 1)",
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Text("@name", name),
                    SqlParameters.LongText("@metadata", metadata),
                    SqlParameters.LongText("@configuration", configuration),
                    SqlParameters.Time("@now", now))
                .AsNoTracking()
                .ToListAsync(ct);
            return inserted.Single();
        }
        catch (Exception ex) when (SqlErrors.IsUniqueViolation(ex))
        {
            return await db.Sessions.AsNoTracking().Named(workspaceId, name).FirstOrDefaultAsync(ct)
                ?? throw Lookups.TrailingSpaceCollision("session", name);
        }
    }

    private static IQueryable<SessionPeerEntity> ActiveMember(NachosDbContext db, SessionKey session, string peerName) =>
        db.SessionPeers.AsNoTracking().Where(member =>
            member.WorkspaceId == session.WorkspaceId
            && member.SessionId == session.SessionId
            && member.LeftAt == null
            && db.Peers.Any(peer => peer.Id == member.PeerId
                && peer.Name == peerName
                && EF.Functions.DataLength(peer.Name) == EF.Functions.DataLength(peerName)));

    private static NotFoundException NotAnActiveMember(string sessionName, string peerName) =>
        new($"Peer '{peerName}' is not an active member of session '{sessionName}'.");
}
