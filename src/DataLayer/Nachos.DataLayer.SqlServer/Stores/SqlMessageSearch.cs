using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.SqlServer.Filtering;
using Nachos.DataLayer.SqlServer.Search;
using Nachos.DataLayer.SqlServer.Storage;

namespace Nachos.DataLayer.SqlServer.Stores;

/// <remarks>
/// <para>
/// <b>Candidates</b> (alias <c>m</c>): the workspace's messages, narrowed by the scope (one session, or the sessions of
/// the peer's <c>SessionPeers</c> rows, keeping the peer's own messages and others' inside one of its membership windows:
/// by <c>Seq</c> in <c>SessionPeerWindows</c> (an open window only while the membership is active), below a session's
/// membership fence by the frozen
/// <c>LegacyJoinedAt &lt;= CreatedAt &lt; LegacyLeftAt</c>, and in an unfenced session from an earlier build by
/// <c>JoinedAt &lt;= CreatedAt &lt; LeftAt</c>; spec entry 18), then by the message filter
/// (<see cref="SqlFilterCompiler"/>). A workspace or session being deleted (<c>LifecycleState = 2</c>) has none, as of
/// the statement that reads the messages.
/// </para>
/// <para>
/// <b>Vector</b> search is exact: <c>VECTOR_DISTANCE('cosine', …)</c> over the synced chunks of the candidates, each
/// message ranked by its nearest chunk. With a candidate cap only the most recently stored synced chunks in scope (highest
/// <c>MessageEmbeddings.Id</c>) are compared.
/// </para>
/// <para>
/// <b>Lexical</b> search uses <c>CONTAINSTABLE</c> while <see cref="FullTextIndexState.IsReady"/> and
/// <see cref="FullTextCondition.For"/> gives a condition (every term a plain word): any term as a word or word prefix finds
/// a candidate, and one <c>CONTAINS</c> per term counts the terms it matched. Otherwise it is the contract's own
/// definition: a term matches as a substring, compared <c>UPPER</c>-folded under a binary collation (as <c>icontains</c>
/// is), so a term inside a word, or in unspaced (for example CJK) text, matches only on this fallback. Both rank by the
/// number of terms matched, never by full-text <c>RANK</c>, so they order alike and as the in-memory provider does.
/// </para>
/// <para>Ties go to the newest message: <c>CreatedAt</c>, then <c>Seq</c>, descending, then public id.</para>
/// <para>
/// <b>Range reads</b> (<see cref="ListAsync"/>) take the same candidates inside the window, with no index of their own:
/// a <see cref="MessageWindow.SeqRange"/> seeks <c>UQ_Messages_Session_Seq</c> in its one session. A
/// <see cref="MessageWindow.Time"/> window has no index on <c>CreatedAt</c> (D18: no new index; one is a later additive
/// change): it reads the workspace's messages inside the window and applies the scope to them row by row, sorting narrow
/// columns only, and reads in full just the <c>take</c> rows it keeps.
/// </para>
/// </remarks>
internal sealed class SqlMessageSearch(SqlStoreRuntime runtime, FullTextIndexState fullTextIndex) : IMessageSearch
{
    private const string Bin2 = "Latin1_General_100_BIN2";

    private const string Folded = $"UPPER(m.Content COLLATE {Bin2})";

    private const string HitColumns =
        "m.PublicId, s.Name AS SessionName, p.Name AS PeerName, m.Seq, m.Content, m.TokenCount, m.Metadata, m.CreatedAt";

    private const string SelectHits = "SELECT TOP (@take) " + HitColumns;

    private const string HitsFrom = """
        JOIN dbo.Sessions AS s ON s.Id = m.SessionId
        JOIN dbo.Peers AS p ON p.Id = m.PeerId
        """;

    private const string NewestFirst = "m.CreatedAt DESC, m.Seq DESC, m.PublicId";

    private const int MaxListTake = 100;

    /// <summary>The workspace's messages while neither it nor their session is being deleted (<c>LifecycleState = 2</c>).</summary>
    private const string LiveCandidates = """
        m.WorkspaceId = @workspace AND s.LifecycleState <> 2
        AND EXISTS (SELECT 1 FROM dbo.Workspaces AS lw WHERE lw.Id = @workspace AND lw.LifecycleState <> 2)
        """;

    public async Task<IReadOnlyList<MessageHit>> VectorAsync(
        MessageSearchRequest request, ReadOnlyMemory<float> query, int take, int? maxCandidates, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        if (maxCandidates is { } cap)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1, nameof(maxCandidates));
        }

        Vectors.Require(query, nameof(query));
        return await SearchAsync(
            request,
            take,
            candidates => (
                Lines(
                    SelectHits,
                    """
                    FROM (
                        SELECT e.MessageId, MIN(VECTOR_DISTANCE('cosine', e.Embedding, @query)) AS Distance
                    """,
                    maxCandidates is null ? "" : "FROM (SELECT TOP (@maxCandidates) e.MessageId, e.Embedding",
                    """
                        FROM dbo.MessageEmbeddings AS e
                        JOIN dbo.Messages AS m ON m.Id = e.MessageId
                        JOIN dbo.Sessions AS s ON s.Id = m.SessionId
                        WHERE e.WorkspaceId = @workspace AND e.SyncState = 1
                    """,
                    "AND " + candidates,
                    // Chunk ids grow in storage order, so the cap keeps the most recently stored chunks: a backward scan
                    // of the clustered key that stops after the cap, instead of a distance for every chunk in scope.
                    maxCandidates is null ? "" : "ORDER BY e.Id DESC) AS e",
                    """
                        GROUP BY e.MessageId
                    ) AS d
                    JOIN dbo.Messages AS m ON m.Id = d.MessageId
                    """,
                    HitsFrom,
                    "ORDER BY d.Distance, " + NewestFirst),
                maxCandidates is { } limit
                    ? [SqlParameters.Vector("@query", query), SqlParameters.Int("@maxCandidates", limit)]
                    : [SqlParameters.Vector("@query", query)]),
            ct);
    }

    public async Task<IReadOnlyList<MessageHit>> LexicalAsync(
        MessageSearchRequest request, IReadOnlyList<string> terms, int take, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        if (terms.Any(term => string.IsNullOrEmpty(term) || term.Length > IMessageSearch.MaxTermLength))
        {
            throw new ArgumentException(
                $"A search term must be a non-empty word of at most {IMessageSearch.MaxTermLength} characters.", nameof(terms));
        }

        // Terms equal but for case are one term, so each counts once towards the coverage.
        string[] distinct = [.. terms.Distinct(StringComparer.OrdinalIgnoreCase)];
        var fullText = fullTextIndex.IsReady ? FullTextCondition.For(distinct) : null;
        return await SearchAsync(
            request,
            take,
            candidates => distinct.Length == 0 ? null
                : fullText is not null ? FullTextQuery(candidates, fullText, distinct)
                : LikeQuery(candidates, distinct),
            ct);
    }

    public async Task<IReadOnlyList<MessageRecord>> ListAsync(
        MessageSearchRequest request, MessageWindow window, int take, CancellationToken ct)
    {
        ReentryGuard.ThrowIfReentered();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(take, MaxListTake);
        Func<string, (string Sql, SqlParameter[] Parameters)?> build = window switch
        {
            MessageWindow.Time time => candidates => TimeQuery(candidates, time),
            MessageWindow.SeqRange range => candidates => SeqRangeQuery(candidates, range),
            _ => throw new ArgumentOutOfRangeException(nameof(window), window, "Unknown message window."),
        };
        return await ReadAsync(request, take, build, ct);
    }

    /// <remarks>
    /// The window has no index, so the inner query picks the kept rows carrying only narrow columns through its sort, and
    /// the outer query reads just those rows in full: the wide columns (<c>Content</c>, <c>Metadata</c>) never pass through
    /// the sort. The inner query keeps every predicate, so the candidates are unchanged, and the outer query repeats its
    /// order over the kept keys.
    /// </remarks>
    private static (string Sql, SqlParameter[] Parameters) TimeQuery(string candidates, MessageWindow.Time window)
    {
        var bounds = new List<string>(2);
        var parameters = new List<SqlParameter>(2);
        if (window.From is { } from)
        {
            bounds.Add("AND m.CreatedAt >= @from");
            parameters.Add(SqlParameters.Time("@from", from));
        }

        if (window.Before is { } before)
        {
            bounds.Add("AND m.CreatedAt < @before");
            parameters.Add(SqlParameters.Time("@before", before));
        }

        return (
            Lines(
                "SELECT " + HitColumns,
                """
                FROM (
                    SELECT TOP (@take) m.Id, m.CreatedAt, m.Seq, m.PublicId
                    FROM dbo.Messages AS m
                    JOIN dbo.Sessions AS s ON s.Id = m.SessionId
                """,
                "WHERE " + candidates,
                Lines([.. bounds]),
                "ORDER BY " + TimeOrder("m", window.NewestFirst),
                """
                ) AS k
                JOIN dbo.Messages AS m ON m.Id = k.Id
                """,
                HitsFrom,
                "ORDER BY " + TimeOrder("k", window.NewestFirst)),
            [.. parameters]);
    }

    private static string TimeOrder(string alias, bool newestFirst) => newestFirst
        ? $"{alias}.CreatedAt DESC, {alias}.Seq DESC, {alias}.PublicId DESC"
        : $"{alias}.CreatedAt, {alias}.Seq, {alias}.PublicId";

    /// <remarks>The session is resolved by its (WorkspaceId, Name) key, so the range seeks UQ_Messages_Session_Seq in Seq order.</remarks>
    private static (string Sql, SqlParameter[] Parameters) SeqRangeQuery(string candidates, MessageWindow.SeqRange range) => (
        Lines(
            SelectHits,
            "FROM dbo.Messages AS m",
            HitsFrom,
            "WHERE " + candidates,
            """
            AND s.WorkspaceId = @workspace
            AND s.Name = @windowSession AND DATALENGTH(s.Name) = DATALENGTH(@windowSession)
            AND m.Seq >= @fromSeq AND m.Seq <= @toSeq
            """,
            "ORDER BY " + (range.NewestFirst ? "m.Seq DESC" : "m.Seq")),
        [
            SqlParameters.Text("@windowSession", range.SessionName),
            SqlParameters.Long("@fromSeq", range.FromSeq),
            SqlParameters.Long("@toSeq", range.ToSeq),
        ]);

    private static (string Sql, SqlParameter[] Parameters) FullTextQuery(string candidates, string condition, string[] terms)
    {
        // Sized, never nvarchar(max), which CONTAINSTABLE and CONTAINS refuse; FullTextCondition keeps each within it.
        var parameters = new List<SqlParameter>(terms.Length + 1) { FullTextParameter("@condition", condition) };
        var matched = new List<string>(terms.Length);
        for (var i = 0; i < terms.Length; i++)
        {
            matched.Add($"CASE WHEN CONTAINS(m.Content, @term{i}) THEN 1 ELSE 0 END");
            parameters.Add(FullTextParameter($"@term{i}", FullTextCondition.Term(terms[i])));
        }

        return (
            Lines(
                SelectHits,
                """
                FROM CONTAINSTABLE(dbo.Messages, Content, @condition) AS ft
                JOIN dbo.Messages AS m ON m.Id = ft.[KEY]
                """,
                HitsFrom,
                "WHERE " + candidates,
                $"ORDER BY {string.Join(" + ", matched)} DESC, {NewestFirst}"),
            [.. parameters]);
    }

    private static SqlParameter FullTextParameter(string name, string condition) =>
        new(name, SqlDbType.NVarChar, FullTextCondition.MaxLength) { Value = condition };

    private static (string Sql, SqlParameter[] Parameters) LikeQuery(string candidates, string[] terms)
    {
        var matched = new List<string>(terms.Length);
        var parameters = new List<SqlParameter>(terms.Length);
        for (var i = 0; i < terms.Length; i++)
        {
            matched.Add($"CASE WHEN {Folded} LIKE UPPER(@pattern{i} COLLATE {Bin2}) ESCAPE N'{LikePattern.Escape}' THEN 1 ELSE 0 END");
            parameters.Add(SqlParameters.Text($"@pattern{i}", LikePattern.For(terms[i])));
        }

        return (
            Lines(
                SelectHits,
                "FROM dbo.Messages AS m",
                HitsFrom,
                "CROSS APPLY (SELECT " + string.Join(" + ", matched) + " AS Matched) AS c",
                "WHERE " + candidates,
                "AND c.Matched > 0",
                "ORDER BY c.Matched DESC, " + NewestFirst),
            [.. parameters]);
    }

    /// <summary>SQL fragments, one per line: a raw string literal does not end with a line break.</summary>
    private static string Lines(params string[] fragments) => string.Join('\n', fragments);

    /// <summary>
    /// Runs the query <paramref name="build"/> makes from the candidate predicate over <c>m</c> and <c>s</c>, ranking its
    /// rows in the order returned; null runs nothing.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace does not exist.</exception>
    private async Task<IReadOnlyList<MessageHit>> SearchAsync(
        MessageSearchRequest request,
        int take,
        Func<string, (string Sql, SqlParameter[] Parameters)?> build,
        CancellationToken ct) =>
        [.. (await ReadAsync(request, take, build, ct)).Select((message, index) => new MessageHit(message, index + 1))];

    /// <summary>
    /// Runs the query <paramref name="build"/> makes from the candidate predicate over <c>m</c> and <c>s</c>; null runs nothing.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace does not exist.</exception>
    private async Task<IReadOnlyList<MessageRecord>> ReadAsync(
        MessageSearchRequest request,
        int take,
        Func<string, (string Sql, SqlParameter[] Parameters)?> build,
        CancellationToken ct)
    {
        var (filter, filterParameters) = SqlFilterCompiler.Compile(request.Filter, ResourceKind.Message, "m");
        await using var db = await runtime.OpenAsync(ct);
        var workspace = await db.Workspaces.Named(request.WorkspaceName)
            .Select(w => new { w.Id, w.LifecycleState })
            .FirstOrDefaultAsync(ct)
            ?? throw Lookups.WorkspaceNotFound(request.WorkspaceName);
        if (workspace.LifecycleState == (byte)LifecycleState.Deleting)
        {
            return [];
        }

        // The lookup above is its own statement, so a deletion can commit before this one runs: the statement checks the
        // workspace again itself, in the same snapshot as the messages it reads.
        var (scope, scopeParameters) = Scope(request.Scope);
        var candidates = string.Concat(LiveCandidates, " AND ", scope, " AND ", filter);
        if (build(candidates) is not { } query)
        {
            return [];
        }

        List<HitRow> rows;
        try
        {
            rows = await db.Database
                .SqlQueryRaw<HitRow>(
                    query.Sql,
                    [
                        SqlParameters.Int("@take", take),
                        SqlParameters.Long("@workspace", workspace.Id),
                        .. scopeParameters,
                        .. filterParameters,
                        .. query.Parameters,
                    ])
                .ToListAsync(ct);
        }
        catch (Exception ex) when (SqlErrors.IsTooComplex(ex))
        {
            throw new NachosValidationException(SqlFilterCompiler.TooComplex, ex);
        }

        return
        [
            .. rows.Select(row => new MessageRecord(
                row.PublicId,
                request.WorkspaceName,
                row.SessionName,
                row.PeerName,
                row.Seq,
                row.Content,
                row.TokenCount,
                SqlJson.FromStorage(row.Metadata),
                row.CreatedAt)),
        ];
    }

    /// <summary>The scope as a predicate over <c>m</c> and <c>s</c>; a session or peer that does not exist matches nothing.</summary>
    private static (string Sql, SqlParameter[] Parameters) Scope(MessageSearchScope scope) => scope switch
    {
        MessageSearchScope.Workspace => ("1 = 1", []),
        MessageSearchScope.Session { SessionName: var name } => (
            "s.Name = @scopeSession AND DATALENGTH(s.Name) = DATALENGTH(@scopeSession)",
            [SqlParameters.Text("@scopeSession", name)]),
        MessageSearchScope.PeerPerspective { PeerName: var name } => (
            """
            EXISTS (
                SELECT 1
                FROM dbo.SessionPeers AS sp
                JOIN dbo.Peers AS member ON member.Id = sp.PeerId
                WHERE sp.WorkspaceId = m.WorkspaceId AND sp.SessionId = m.SessionId
                  AND member.WorkspaceId = m.WorkspaceId
                  AND member.Name = @scopePeer AND DATALENGTH(member.Name) = DATALENGTH(@scopePeer)
                  AND (m.PeerId = sp.PeerId
                    OR (s.MembershipFenceSeq IS NULL
                      AND sp.JoinedAt <= m.CreatedAt AND (sp.LeftAt IS NULL OR m.CreatedAt < sp.LeftAt))
                    OR (m.Seq < s.MembershipFenceSeq
                      AND sp.LegacyJoinedAt <= m.CreatedAt AND (sp.LegacyLeftAt IS NULL OR m.CreatedAt < sp.LegacyLeftAt))
                    OR EXISTS (
                      SELECT 1 FROM dbo.SessionPeerWindows AS w
                      WHERE w.WorkspaceId = sp.WorkspaceId AND w.SessionId = sp.SessionId AND w.PeerId = sp.PeerId
                        AND w.FromSeq <= m.Seq AND (m.Seq < w.ToSeq OR (w.ToSeq IS NULL AND sp.LeftAt IS NULL)))))
            """,
            [SqlParameters.Text("@scopePeer", name)]),
        null => throw new ArgumentNullException(nameof(scope)),
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown message search scope."),
    };

    private sealed record HitRow(
        string PublicId,
        string SessionName,
        string PeerName,
        long Seq,
        string Content,
        int TokenCount,
        string Metadata,
        DateTimeOffset CreatedAt);
}
