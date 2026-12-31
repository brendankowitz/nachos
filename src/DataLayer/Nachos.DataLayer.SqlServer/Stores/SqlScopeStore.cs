using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.SqlServer.Entities;
using Nachos.DataLayer.SqlServer.Filtering;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>
/// A membership change locks, in this order: the workspace row (S), the session rows (X, in <c>Id</c> order), the scope
/// row, its membership rows, then inserts its work items. Names are compared with <c>DATALENGTH</c> as well, since
/// <c>=</c> ignores trailing spaces.
/// </remarks>
internal sealed partial class SqlScopeStore(SqlStoreRuntime runtime) : IScopeStore
{
    // A session being deleted is no longer a member to any reader, whatever its membership row still says.
    private const string Current =
        "m.ScopeId = t.Id AND m.RemovedAt IS NULL AND s.LifecycleState <> 2";

    private const string Columns =
        "SELECT t.Id, t.Name, t.Metadata, t.CreatedAt, " +
        "(SELECT COUNT_BIG(*) FROM dbo.ScopeSessions AS m JOIN dbo.Sessions AS s ON s.Id = m.SessionId WHERE " + Current + ") AS SessionCount " +
        "FROM dbo.Scopes AS t WHERE t.WorkspaceId = @workspace";

    private const string Named = " AND t.Name = @name AND DATALENGTH(t.Name) = DATALENGTH(@name)";

    public async Task<(ScopeRecord Scope, bool Created)> GetOrCreateAsync(
        string workspaceName, string name, JsonObject? metadata, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length > ScopeRecord.MaxNameLength)
        {
            throw new NachosValidationException($"A scope name has at most {ScopeRecord.MaxNameLength} characters.");
        }

        var stored = SqlJson.ToStorageOptional(metadata, JsonField.Metadata);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);

        var created = false;
        if (await FindAsync(db, workspaceId, name, ct) is null)
        {
            var now = runtime.Clock.GetUtcNow();
            var observer = await Upserts.EnsurePeerAsync(
                db, workspaceId, ScopeRecord.ObserverName(name), "{}", "{}", isInternal: true, now, ct);
            if (!observer.IsInternal)
            {
                throw new ConflictException("a peer already has the scope's observer name");
            }

            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT dbo.Scopes (WorkspaceId, Name, ObserverPeerId, Metadata, CreatedAt) VALUES (@workspace, @name, @observer, @metadata, @now)",
                    [
                        SqlParameters.Long("@workspace", workspaceId), SqlParameters.Text("@name", name),
                        SqlParameters.Long("@observer", observer.Id), SqlParameters.LongText("@metadata", stored ?? "{}"),
                        SqlParameters.Time("@now", now),
                    ],
                    ct);
                created = true;
            }
            catch (Exception ex) when (SqlErrors.IsUniqueViolation(ex))
            {
                // A concurrent create won, and has committed: the insert waited for it.
                if (await FindAsync(db, workspaceId, name, ct) is null)
                {
                    throw Lookups.TrailingSpaceCollision("scope", name);
                }
            }
        }

        if (!created && stored is not null)
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE t SET Metadata = @metadata FROM dbo.Scopes AS t WHERE t.WorkspaceId = @workspace" + Named,
                [
                    SqlParameters.Long("@workspace", workspaceId), SqlParameters.Text("@name", name),
                    SqlParameters.LongText("@metadata", stored),
                ],
                ct);
        }

        var row = await FindAsync(db, workspaceId, name, ct) ?? throw NotFound(workspaceName, name);
        await transaction.CommitAsync(ct);
        return (row.ToRecord(workspaceName), created);
    }

    public async Task<ScopeRecord?> GetAsync(string workspaceName, string name, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(name);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        return (await FindAsync(db, workspaceId, name, ct))?.ToRecord(workspaceName);
    }

    public async Task<long?> GetSettledRemovalAsync(string workspaceName, string name, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(name);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var found = await db.Database
            .SqlQueryRaw<long>(
                "SELECT CASE WHEN t.PurgedRevision >= t.RemovalRevision THEN t.RemovalRevision ELSE -1 END AS [Value] " +
                "FROM dbo.Scopes AS t WHERE t.WorkspaceId = @workspace" + Named,
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@name", name))
            .ToListAsync(ct);
        return found.Count == 0 ? throw NotFound(workspaceName, name) : found[0] < 0 ? null : found[0];
    }

    public async Task<Page<ScopeRecord>> ListAsync(
        string workspaceName, FilterNode? filter, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        // A scope has a peer's filterable columns: name, metadata and creation time.
        var (where, parameters) = SqlFilterCompiler.Compile(filter, ResourceKind.Peer, "t");
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var rows = db.Database.SqlQueryRaw<ScopeRow>(
            string.Concat(Columns, " AND ", where), [SqlParameters.Long("@workspace", workspaceId), .. parameters]);
        return await Paging.ToFilteredPageAsync(
            rows,
            page,
            (scopes, reverse) => reverse
                ? scopes.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
                : scopes.OrderBy(s => s.CreatedAt).ThenBy(s => s.Id),
            row => row.ToRecord(workspaceName),
            ct);
    }

    public Task AddSessionsAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, CancellationToken ct) =>
        ChangeAsync(workspaceName, name, sessionNames, JoinAsync, removes: false, ct);

    public Task RemoveSessionsAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, CancellationToken ct) =>
        ChangeAsync(workspaceName, name, sessionNames, LeaveAsync, removes: true, ct);

    public async Task<Page<SessionRecord>> ListSessionsAsync(
        string workspaceName, string name, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(name);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var scope = await FindAsync(db, workspaceId, name, ct) ?? throw NotFound(workspaceName, name);
        var rows =
            from member in db.ScopeSessions
            join session in db.Sessions on member.SessionId equals session.Id
            where member.ScopeId == scope.Id && member.RemovedAt == null && session.LifecycleState != (byte)LifecycleState.Deleting
            select new Member { Session = session, AddedAt = member.AddedAt };
        return await Paging.ToFilteredPageAsync(
            rows.AsNoTracking(),
            page,
            (members, reverse) => reverse
                ? members.OrderByDescending(m => m.AddedAt).ThenByDescending(m => m.Session.Id)
                : members.OrderBy(m => m.AddedAt).ThenBy(m => m.Session.Id),
            member => member.Session.ToRecord(workspaceName),
            ct);
    }

    public async Task<Page<SessionRecord>> FilterSessionsAsync(
        string workspaceName, string? memberOf, FilterNode? filter, PageRequest page, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        var (where, parameters) = SqlFilterCompiler.Compile(filter, ResourceKind.Session, "t");
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        // A session being deleted is in no scope to any reader, and it is still listed, so it is one of these.
        var membership = "(t.LifecycleState = 2 OR NOT EXISTS (SELECT 1 FROM dbo.ScopeSessions AS m WHERE m.WorkspaceId = @workspace AND m.SessionId = t.Id AND m.RemovedAt IS NULL))";
        var scoped = new List<SqlParameter> { SqlParameters.Long("@workspace", workspaceId) };
        if (memberOf is not null)
        {
            var scope = await FindAsync(db, workspaceId, memberOf, ct) ?? throw NotFound(workspaceName, memberOf);
            membership = "t.LifecycleState <> 2 AND EXISTS (SELECT 1 FROM dbo.ScopeSessions AS m WHERE m.ScopeId = @scope AND m.SessionId = t.Id AND m.RemovedAt IS NULL)";
            scoped.Add(SqlParameters.Long("@scope", scope.Id));
        }

        var rows = db.Sessions
            .FromSqlRaw(
                string.Concat("SELECT * FROM dbo.Sessions AS t WHERE t.WorkspaceId = @workspace AND ", membership, " AND ", where),
                [.. scoped, .. parameters])
            .AsNoTracking();
        return await Paging.ToFilteredPageAsync(
            rows, page, SqlSessionStore.InCreationOrder, session => session.ToRecord(workspaceName), ct);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ListScopeNamesAsync(
        string workspaceName, IReadOnlyCollection<string> sessionNames, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(sessionNames);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var rows = await db.Database
            .SqlQueryRaw<ScopeNameRow>(
                """
                SELECT s.Name AS SessionName, t.Name AS ScopeName
                FROM OPENJSON(@names) WITH (Name nvarchar(512) '$') AS n
                JOIN dbo.Sessions AS s ON s.WorkspaceId = @workspace AND s.Name = n.Name AND DATALENGTH(s.Name) = DATALENGTH(n.Name)
                JOIN dbo.ScopeSessions AS m ON m.WorkspaceId = s.WorkspaceId AND m.SessionId = s.Id AND m.RemovedAt IS NULL
                JOIN dbo.Scopes AS t ON t.Id = m.ScopeId
                WHERE s.LifecycleState <> 2
                """,
                SqlParameters.LongText("@names", JsonSerializer.Serialize(sessionNames.Distinct(StringComparer.Ordinal))),
                SqlParameters.Long("@workspace", workspaceId))
            .ToListAsync(ct);
        return rows.GroupBy(row => row.SessionName, StringComparer.Ordinal).ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<string>)[.. group.Select(row => row.ScopeName).Order(StringComparer.Ordinal)],
            StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<ScopeBackfillStatus>> ListBackfillsAsync(
        string workspaceName, string name, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(name);
        await using var db = await runtime.OpenAsync(ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspaceName, ct);
        var scope = await FindAsync(db, workspaceId, name, ct) ?? throw NotFound(workspaceName, name);
        var rows = await db.Database
            .SqlQueryRaw<BackfillRow>(
                "SELECT TOP (@limit) s.Name AS SessionName, m.BackfillState AS State, m.BackfillUpdatedAt AS UpdatedAt, m.DocsCopied, m.Generation FROM dbo.ScopeSessions AS m JOIN dbo.Sessions AS s ON s.Id = m.SessionId WHERE m.ScopeId = @scope AND m.RemovedAt IS NULL AND s.LifecycleState <> 2 ORDER BY CASE WHEN m.BackfillState = 1 THEN 1 ELSE 0 END, s.Name",
                SqlParameters.Int("@limit", ScopeRecord.MaxBackfillsListed),
                SqlParameters.Long("@scope", scope.Id))
            .ToListAsync(ct);
        var failed = rows.Any(row => row.State == (byte)ScopeBackfillState.Pending)
            ? await DeadLetteredBackfillsAsync(db, workspaceId, name, ct)
            : [];
        return
        [
            .. rows.OrderBy(row => row.SessionName, StringComparer.Ordinal)
                .Select(row => new ScopeBackfillStatus(
                    row.SessionName,
                    failed.Contains((WorkUnitKeys.ScopeBackfill(workspaceName, name, row.SessionName), row.Generation))
                        && row.State == (byte)ScopeBackfillState.Pending
                            ? ScopeBackfillState.Failed
                            : (ScopeBackfillState)row.State,
                    row.UpdatedAt,
                    row.DocsCopied)),
        ];
    }

    private static NotFoundException NotFound(string workspaceName, string name) =>
        new($"Scope '{name}' not found in workspace '{workspaceName}'.");

    private static async Task<ScopeRow?> FindAsync(NachosDbContext db, long workspaceId, string name, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<ScopeRow>(Columns + Named, SqlParameters.Long("@workspace", workspaceId), SqlParameters.Text("@name", name))
            .ToListAsync(ct))
        .SingleOrDefault();

    // One transaction: every session admitted, then the scope row, then each membership that changes and its work item.
    private async Task ChangeAsync(
        string workspaceName,
        string name,
        IReadOnlyCollection<string> sessionNames,
        Func<NachosDbContext, Membership, CancellationToken, Task<int?>> change,
        bool removes,
        CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(sessionNames);
        await using var db = await runtime.OpenAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspaceName, ct);
        var sessions = await WriteAdmission.AdmitSessionsExclusivelyAsync(db, workspaceName, workspaceId, sessionNames, ct);
        var scopeId = (await db.Database
            .SqlQueryRaw<long>(
                "SELECT t.Id AS [Value] FROM dbo.Scopes AS t WITH (UPDLOCK, ROWLOCK) WHERE t.WorkspaceId = @workspace" + Named,
                SqlParameters.Long("@workspace", workspaceId), SqlParameters.Text("@name", name))
            .ToListAsync(ct))
            .Cast<long?>()
            .SingleOrDefault() ?? throw NotFound(workspaceName, name);

        var now = runtime.Clock.GetUtcNow();
        var changed = false;
        foreach (var (sessionName, sessionId) in sessions.OrderBy(session => session.Value))
        {
            if (await change(db, new(workspaceId, scopeId, sessionId, now), ct) is not { } generation)
            {
                continue;
            }

            changed = true;
            await db.Database.ExecuteSqlRawAsync(
                "INSERT dbo.WorkItems (WorkspaceId, TaskType, WorkUnitKey, Payload, Status, Attempts, AvailableAt, TokenCount, SessionId, CreatedAt) VALUES (@workspace, @type, @key, @payload, 0, 0, @now, 0, @session, @now)",
                [
                    SqlParameters.Long("@workspace", workspaceId),
                    SqlParameters.Byte("@type", (byte)(removes ? WorkTaskType.ScopeRemoval : WorkTaskType.ScopeBackfill)),
                    SqlParameters.Text("@key", removes
                        ? WorkUnitKeys.ScopeRemoval(workspaceName, name, sessionName)
                        : WorkUnitKeys.ScopeBackfill(workspaceName, name, sessionName)),
                    SqlParameters.LongText("@payload", ScopePayload.Create(name, sessionName, generation).ToJsonString()),
                    SqlParameters.Time("@now", now),
                    SqlParameters.Long("@session", sessionId),
                ],
                ct);
        }

        if (changed)
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE dbo.Scopes SET Revision = Revision + 1, RemovalRevision = RemovalRevision + @removal WHERE Id = @scope",
                [SqlParameters.Long("@removal", removes ? 1 : 0), SqlParameters.Long("@scope", scopeId)],
                ct);
        }

        await transaction.CommitAsync(ct);
    }

    // The generation of the membership that began, or null when the session already was a member.
    private static async Task<int?> JoinAsync(NachosDbContext db, Membership membership, CancellationToken ct)
    {
        // Counted under the session's exclusive lock, so no other add can pass the cap with this one.
        var others = await db.Database
            .SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM dbo.ScopeSessions WHERE WorkspaceId = @workspace AND SessionId = @session AND ScopeId <> @scope AND RemovedAt IS NULL",
                membership.Parameters())
            .ToListAsync(ct);
        if (others.Single() >= ScopeRecord.MaxScopesPerSession)
        {
            // A current member of this scope is one of the cap's, so the others never reach it.
            throw new NachosValidationException($"A session is in at most {ScopeRecord.MaxScopesPerSession} scopes.");
        }

        return (await db.Database
            .SqlQueryRaw<int>(
                """
                DECLARE @next BIGINT = (SELECT NextMessageSeq FROM dbo.Sessions WHERE Id = @session);
                IF EXISTS (SELECT 1 FROM dbo.ScopeSessions WHERE ScopeId = @scope AND SessionId = @session)
                    UPDATE dbo.ScopeSessions
                    SET Generation = Generation + 1, JoinSeq = @next, AddedAt = @now, RemovedAt = NULL,
                        BackfillState = 0, BackfillCursor = 0, DocsCopied = 0, BackfillUpdatedAt = @now
                    OUTPUT inserted.Generation AS [Value]
                    WHERE ScopeId = @scope AND SessionId = @session AND RemovedAt IS NOT NULL;
                ELSE
                    INSERT dbo.ScopeSessions (WorkspaceId, ScopeId, SessionId, Generation, JoinSeq, AddedAt, BackfillState, BackfillUpdatedAt)
                    OUTPUT inserted.Generation AS [Value]
                    VALUES (@workspace, @scope, @session, 1, @next, @now, 0, @now);
                """,
                membership.Parameters())
            .ToListAsync(ct))
            .Cast<int?>()
            .SingleOrDefault();
    }

    // The generation of the membership that ended, or null when there was none.
    private static async Task<int?> LeaveAsync(NachosDbContext db, Membership membership, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<int>(
                "UPDATE dbo.ScopeSessions SET RemovedAt = @now, BackfillState = 0, BackfillUpdatedAt = @now OUTPUT inserted.Generation AS [Value] WHERE ScopeId = @scope AND SessionId = @session AND RemovedAt IS NULL",
                membership.Parameters())
            .ToListAsync(ct))
        .Cast<int?>()
        .SingleOrDefault();

    private sealed record Membership(long WorkspaceId, long ScopeId, long SessionId, DateTimeOffset Now)
    {
        public object[] Parameters() =>
        [
            SqlParameters.Long("@workspace", WorkspaceId), SqlParameters.Long("@scope", ScopeId),
            SqlParameters.Long("@session", SessionId), SqlParameters.Time("@now", Now),
        ];
    }

    private sealed class ScopeRow
    {
        public long Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string Metadata { get; set; } = "{}";

        public DateTimeOffset CreatedAt { get; set; }

        public long SessionCount { get; set; }

        public ScopeRecord ToRecord(string workspaceName) =>
            new(workspaceName, Name, SqlJson.FromStorage(Metadata), CreatedAt, SessionCount);
    }

    private sealed class Member
    {
        public SessionEntity Session { get; set; } = null!;

        public DateTimeOffset AddedAt { get; set; }
    }

    private sealed class ScopeNameRow
    {
        public string SessionName { get; set; } = string.Empty;

        public string ScopeName { get; set; } = string.Empty;
    }

    private sealed class BackfillRow
    {
        public string SessionName { get; set; } = string.Empty;

        public byte State { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public int DocsCopied { get; set; }

        public int Generation { get; set; }
    }
}
