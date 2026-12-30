using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory;
using Nachos.DataLayer.SqlServer.Search;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// SQL message search against the in-memory provider (the executable reference), on a server with Full-Text Search
/// (<see cref="SqlMessageSearchFtsTests"/>) and without it (<see cref="SqlMessageSearchNoFtsTests"/>). Each corpus is
/// seeded once per fixture into a database of its own, and only then is the full-text index maintenance run, so the index's
/// first population covers the whole corpus; the tests only read it.
/// </summary>
public abstract class SqlMessageSearchTests
{
    private const string Workspace = "ws-search";
    private const string Session = "sess-main";
    private const string Other = "sess-other";

    /// <summary>A workspace whose tests mark it deleting and live again around each read.</summary>
    private const string Live = "ws-live";

    /// <summary>A workspace whose test deletes it for good.</summary>
    private const string Retired = "ws-retired";

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(2);

    private static readonly ConcurrentDictionary<(Type Fixture, string Seed), Lazy<Task<Corpus>>> Corpora = new();

    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>Whether the fixture's server has Full-Text Search, so lexical search can reach <c>CONTAINSTABLE</c>.</summary>
    protected abstract bool HasFullText { get; }

    private protected abstract Task<SqlTestDatabase> CreateDatabaseAsync();

    [Fact]
    public async Task VectorRanking_MatchesInMemory()
    {
        var corpus = await CorpusAsync(SeedVectorsAsync);

        foreach (var (query, scope) in new (float[], MessageSearchScope)[]
        {
            (Vector(0), new MessageSearchScope.Workspace()),
            (Vector(1, 0, 0.3f), new MessageSearchScope.Workspace()),
            (Vector(0, 2, 1f), new MessageSearchScope.Session(Session)),
            (Vector(2), new MessageSearchScope.PeerPerspective("alice")),
        })
        {
            var request = new MessageSearchRequest(Workspace, scope, null);
            var expected = Describe(await corpus.Reference.Search.VectorAsync(request, query, 100, null, Ct));
            expected.ShouldNotBeEmpty();
            Describe(await corpus.Ready.Search.VectorAsync(request, query, 100, null, Ct)).ShouldBe(expected);
            Describe(await corpus.Ready.Search.VectorAsync(request, query, 2, null, Ct)).ShouldBe(expected.Take(2));
        }
    }

    [Fact]
    public async Task FullText_IsSubsetOfLike_AndEqualOnWordsAndPrefixes()
    {
        var corpus = await CorpusAsync(SeedWordsAsync);
        corpus.IsFullTextReady.ShouldBe(HasFullText);
        var request = new MessageSearchRequest(Workspace, new MessageSearchScope.Workspace(), null);

        // Terms that occur only at the start of words: both modes match the same terms in the same messages, so both rank
        // exactly as the reference does (by terms matched, then newest).
        foreach (var terms in new[]
        {
            ["apple"], ["lemon", "lime"], ["LIME"], ["orange", "lemon"], ["kiwi"], ["melon"], ["lemon"], ["orange", "lime", "kiwi"],
            new[] { "what", "about", "kiwi", "apple" },
        })
        {
            var expected = Describe(await corpus.Reference.Search.LexicalAsync(request, terms, 100, Ct));

            Describe(await corpus.Like.Search.LexicalAsync(request, terms, 100, Ct)).ShouldBe(expected);
            Describe(await corpus.Ready.Search.LexicalAsync(request, terms, 100, Ct)).ShouldBe(expected);
            Describe(await corpus.Ready.Search.LexicalAsync(request, terms, 2, Ct)).ShouldBe(expected.Take(2));
        }

        // A prefix finds the longer word in both modes.
        foreach (var store in new[] { corpus.Like, corpus.Ready })
        {
            (await store.Search.LexicalAsync(request, ["lemon"], 100, Ct)).Select(hit => hit.Message.Content).ShouldContain("lemonade stand");
        }

        // Inside a word ("ade" in "lemonade") only the substring fallback matches.
        var inside = Unranked(await corpus.Like.Search.LexicalAsync(request, ["ade"], 100, Ct));
        inside.ShouldNotBeEmpty();
        Unranked(await corpus.Ready.Search.LexicalAsync(request, ["ade"], 100, Ct)).ShouldBeSubsetOf(inside);
    }

    [Fact]
    public async Task LongTerms_DoNotFail()
    {
        var corpus = await CorpusAsync(SeedWordsAsync);
        var request = new MessageSearchRequest(Workspace, new MessageSearchScope.Workspace(), null);
        var longest = IMessageSearch.MaxTermLength;

        // One longest word fits a full-text condition; five do not (over 4,000 characters) and fall back to LIKE, as does a
        // longest term of escaped wildcards (a 2,002-character pattern).
        foreach (var terms in new[]
        {
            [new string('a', longest)],
            [.. "abcde".Select(c => new string(c, longest))],
            new[] { new string('%', longest) },
        })
        {
            var expected = Describe(await corpus.Reference.Search.LexicalAsync(request, terms, 100, Ct));
            Describe(await corpus.Like.Search.LexicalAsync(request, terms, 100, Ct)).ShouldBe(expected);
            Describe(await corpus.Ready.Search.LexicalAsync(request, terms, 100, Ct)).ShouldBe(expected);
        }

        foreach (var store in new[] { corpus.Like, corpus.Ready })
        {
            await Should.ThrowAsync<ArgumentException>(
                () => store.Search.LexicalAsync(request, [new string('a', 4001)], 100, Ct));
        }
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("*")]
    [InlineData("lemon*")]
    [InlineData("NEAR")]
    [InlineData("AND")]
    [InlineData("(")]
    [InlineData("~")]
    [InlineData("the", "and")]
    [InlineData("東京")]
    [InlineData("a\"b", "\"\"")]
    [InlineData("x') OR 1=1 --")]
    [InlineData("lemon", "NEAR", "lime")]
    [InlineData("%", "_", "[", "\\")]
    public async Task HostileQueries_Return200(params string[] terms)
    {
        var corpus = await CorpusAsync(SeedWordsAsync);
        var request = new MessageSearchRequest(Workspace, new MessageSearchScope.Workspace(), null);
        var expected = Describe(await corpus.Reference.Search.LexicalAsync(request, terms, 100, Ct));

        Describe(await corpus.Like.Search.LexicalAsync(request, terms, 100, Ct)).ShouldBe(expected);

        // Full-text search matches words and word prefixes, so it can find fewer messages, never others. The index has no
        // stoplist, so stopwords still find the messages where they begin a word ("and" inside "stand" is the substring
        // search's alone).
        var ready = Unranked(await corpus.Ready.Search.LexicalAsync(request, terms, 100, Ct));
        ready.ShouldBeSubsetOf(Unranked(expected));
        if (terms.SequenceEqual(["the", "and"]))
        {
            expected.ShouldNotBeEmpty();
        }

        if (terms.SequenceEqual(["the", "and"]) && HasFullText)
        {
            ready.Select(hit => hit.Split('|')[0]).ShouldBe(
                ["lime then lemon", "the cat and the hat", "near and far", "the apple is red", "Lemon and LIME"], ignoreOrder: true);
        }
    }

    [Fact]
    public async Task LikeWildcards_AreLiteral()
    {
        var corpus = await CorpusAsync(SeedWordsAsync);
        var request = new MessageSearchRequest(Workspace, new MessageSearchScope.Workspace(), null);

        foreach (var (term, matches) in new (string, string[])[]
        {
            ("100%", ["100% sure"]),
            ("a_b", ["a_b literal"]),
            ("[x]", ["[x] marks"]),
            ("\\d", ["c:\\dir path"]),
            ("%", ["100% sure"]),
            ("_", ["a_b literal"]),
        })
        {
            Describe(await corpus.Reference.Search.LexicalAsync(request, [term], 100, Ct)).Select(Content).ShouldBe(matches);
            Describe(await corpus.Like.Search.LexicalAsync(request, [term], 100, Ct)).Select(Content).ShouldBe(matches);
            Describe(await corpus.Ready.Search.LexicalAsync(request, [term], 100, Ct)).Select(Content).ShouldBe(matches);
        }
    }

    [Fact]
    public async Task PeerPerspectiveWindows_MatchInMemory()
    {
        var corpus = await CorpusAsync(SeedVectorsAsync);

        foreach (var peer in new[] { "alice", "bob", "carol", "nobody" })
        {
            var request = new MessageSearchRequest(Workspace, new MessageSearchScope.PeerPerspective(peer), null);
            var lexical = Describe(await corpus.Reference.Search.LexicalAsync(request, ["zebra"], 100, Ct));
            Describe(await corpus.Like.Search.LexicalAsync(request, ["zebra"], 100, Ct)).ShouldBe(lexical);
            Describe(await corpus.Ready.Search.LexicalAsync(request, ["zebra"], 100, Ct)).ShouldBe(lexical);

            var vector = Describe(await corpus.Reference.Search.VectorAsync(request, Vector(0), 100, null, Ct));
            Describe(await corpus.Ready.Search.VectorAsync(request, Vector(0), 100, null, Ct)).ShouldBe(vector);
        }

        (await corpus.Reference.Search.LexicalAsync(
            new MessageSearchRequest(Workspace, new MessageSearchScope.PeerPerspective("alice"), null), ["zebra"], 100, Ct))
            .Count.ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task ListTime_PeerPerspective_MatchesInMemory()
    {
        var corpus = await CorpusAsync(SeedVectorsAsync);
        MessageWindow[] windows =
        [
            new MessageWindow.Time(null, null, false),
            new MessageWindow.Time(null, null, true),
            new MessageWindow.Time(Start.AddMinutes(10), Start.AddMinutes(20), false),
            new MessageWindow.Time(Start.AddMinutes(10), Start.AddMinutes(20), true),
            new MessageWindow.Time(Start.AddMinutes(15), null, true),
            new MessageWindow.SeqRange(Session, 1, long.MaxValue, false),
            new MessageWindow.SeqRange(Session, 2, 4, true),
            new MessageWindow.SeqRange(Other, 1, long.MaxValue, true),
        ];

        foreach (var peer in new[] { "alice", "bob", "carol", "nobody" })
        {
            var request = new MessageSearchRequest(Workspace, new MessageSearchScope.PeerPerspective(peer), null);
            foreach (var window in windows)
            {
                var expected = Describe(await corpus.Reference.Search.ListAsync(request, window, 100, Ct));
                Describe(await corpus.Ready.Search.ListAsync(request, window, 100, Ct)).ShouldBe(expected, $"{peer} {window}");
                Describe(await corpus.Ready.Search.ListAsync(request, window, 2, Ct)).ShouldBe(expected.Take(2), $"{peer} {window}");
            }
        }

        (await corpus.Reference.Search.ListAsync(
            new MessageSearchRequest(Workspace, new MessageSearchScope.PeerPerspective("alice"), null), windows[0], 100, Ct))
            .Count.ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task ListContentFilter_WildcardsAreLiteral()
    {
        var corpus = await CorpusAsync(SeedWordsAsync);

        foreach (var (op, operand, matches) in new (string, string, string[])[]
        {
            ("contains", "100%", ["100% sure"]),
            ("icontains", "100%", ["100% sure"]),
            ("contains", "a_b", ["a_b literal"]),
            ("icontains", "A_B", ["a_b literal"]),
            ("contains", "[x]", ["[x] marks"]),
            ("icontains", "[X]", ["[x] marks"]),
        })
        {
            var filter = FilterParser.Parse(
                new JsonObject { ["content"] = new JsonObject { [op] = operand } }, ResourceKind.Message);
            var request = new MessageSearchRequest(Workspace, new MessageSearchScope.Workspace(), filter);
            foreach (var window in new MessageWindow[] { new MessageWindow.Time(null, null, false), new MessageWindow.SeqRange(Session, 1, long.MaxValue, true) })
            {
                Describe(await corpus.Reference.Search.ListAsync(request, window, 100, Ct)).Select(Content).ShouldBe(matches);
                Describe(await corpus.Ready.Search.ListAsync(request, window, 100, Ct)).Select(Content).ShouldBe(matches);
            }
        }
    }

    /// <summary>
    /// A deletion that commits between a read's workspace lookup and the statement reading the messages: the lookup saw
    /// the workspace live, so only the statement's own predicate can leave out its messages. The session stays live.
    /// </summary>
    [Fact]
    public async Task WorkspaceMarkedDeletingAfterTheLookup_EveryStatementReadsNothing()
    {
        var corpus = await CorpusAsync(SeedWorkspacesAsync);
        corpus.IsFullTextReady.ShouldBe(HasFullText);
        using var deleting = new DeletingBeforeMessageStatement(corpus.ConnectionString);

        var marked = 0;
        foreach (var (name, count) in Readers(corpus, Live))
        {
            (await count()).ShouldBe(2, name);
            deleting.Arm();
            try
            {
                (await count()).ShouldBe(0, name);
            }
            finally
            {
                await ExecuteAsync(corpus.ConnectionString, "UPDATE dbo.Workspaces SET LifecycleState = 0 WHERE Name = @name", ("@name", Live));
            }

            deleting.Marked.ShouldBe(++marked, name);
        }
    }

    /// <summary>
    /// This test covers the end state only; it passes through the lookup's early return, so the in-statement workspace check
    /// is pinned by <see cref="WorkspaceMarkedDeletingAfterTheLookup_EveryStatementReadsNothing"/>.
    /// </summary>
    [Fact]
    public async Task DeletingWorkspace_WithAnInactiveSession_HasNoMessages()
    {
        var corpus = await CorpusAsync(SeedWorkspacesAsync);
        foreach (var (name, count) in Readers(corpus, Retired))
        {
            (await count()).ShouldBe(2, name);
        }

        // No store write makes a session inactive, which workspace deletion requires; an earlier build or an import can.
        // Its session then stays inactive while the workspace is deleting, so only the workspace's state hides it.
        const string SessionState = "FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId WHERE w.Name = @workspace";
        await ExecuteAsync(
            corpus.ConnectionString,
            "UPDATE s SET LifecycleState = @inactive " + SessionState,
            ("@inactive", (byte)LifecycleState.Inactive),
            ("@workspace", Retired));
        await corpus.Like.Deletion.BeginDeleteWorkspaceAsync(Retired, Ct);
        (await corpus.Like.Workspaces.GetAsync(Retired, Ct)).ShouldNotBeNull().State.ShouldBe(LifecycleState.Deleting);
        (await ScalarAsync(corpus.ConnectionString, "SELECT s.LifecycleState " + SessionState, ("@workspace", Retired)))
            .ShouldBe((byte)LifecycleState.Inactive);

        foreach (var (name, count) in Readers(corpus, Retired))
        {
            (await count()).ShouldBe(0, name);
        }
    }

    /// <summary>
    /// A peer's own message is its own whatever the membership: here in a session an earlier build left unfenced, dated
    /// before the peer's timestamp membership, beside another peer's message of the same time that stays hidden.
    /// </summary>
    [Fact]
    public async Task PeerPerspective_UnfencedLegacySession_KeepsTheOwnMessageOutsideTheTimestampWindow()
    {
        var corpus = await CorpusAsync(SeedWorkspacesAsync);
        var workspace = $"ws-legacy-{Guid.NewGuid():N}";
        await corpus.Like.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await ExecuteAsync(
            corpus.ConnectionString,
            """
            DECLARE @w BIGINT = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace);
            INSERT dbo.Peers (WorkspaceId, Name, CreatedAt) VALUES (@w, N'alice', @t0), (@w, N'bob', @t0);
            INSERT dbo.Sessions (WorkspaceId, Name, LifecycleState, NextMessageSeq, CreatedAt) VALUES (@w, @session, 0, 4, @t0);
            DECLARE @s BIGINT = SCOPE_IDENTITY();
            INSERT dbo.SessionPeers (WorkspaceId, SessionId, PeerId, JoinedAt)
                SELECT @w, @s, Id, CASE Name WHEN N'alice' THEN @t10 ELSE @t0 END FROM dbo.Peers WHERE WorkspaceId = @w;
            INSERT dbo.Messages (WorkspaceId, SessionId, PeerId, PublicId, Seq, Content, TokenCount, CreatedAt)
                SELECT @w, @s, p.Id, CONCAT(N'legacy', v.Seq, N'_', @s), v.Seq, v.Content, 1, v.CreatedAt
                FROM (VALUES
                    (1, N'alice', N'gnu from alice before joining', @t5),
                    (2, N'bob', N'gnu from bob before alice joined', @t5),
                    (3, N'bob', N'gnu from bob after alice joined', @t12)) AS v (Seq, Peer, Content, CreatedAt)
                JOIN dbo.Peers AS p ON p.WorkspaceId = @w AND p.Name = v.Peer;
            """,
            ("@workspace", workspace),
            ("@session", Session),
            ("@t0", Start),
            ("@t5", Start.AddMinutes(5)),
            ("@t10", Start.AddMinutes(10)),
            ("@t12", Start.AddMinutes(12)));

        var alice = new MessageSearchRequest(workspace, new MessageSearchScope.PeerPerspective("alice"), null);
        string[] visible = ["gnu from alice before joining", "gnu from bob after alice joined"];
        async Task<IEnumerable<string>> ListAsync(MessageSearchRequest request, MessageWindow window) =>
            (await corpus.Like.Search.ListAsync(request, window, 100, Ct)).Select(message => message.Content);

        (await ListAsync(alice, new MessageWindow.Time(null, null, false))).ShouldBe(visible);
        (await ListAsync(alice, new MessageWindow.Time(Start, Start.AddMinutes(10), false))).ShouldBe(["gnu from alice before joining"]);
        (await ListAsync(alice, new MessageWindow.SeqRange(Session, 1, 10, false))).ShouldBe(visible);
        (await corpus.Like.Search.LexicalAsync(alice, ["gnu"], 100, Ct)).Select(hit => hit.Message.Content)
            .ShouldBe(["gnu from bob after alice joined", "gnu from alice before joining"]);
        (await ListAsync(alice with { Scope = new MessageSearchScope.PeerPerspective("bob") }, new MessageWindow.Time(null, null, false)))
            .Count().ShouldBe(3);
    }

    /// <summary>A hit as the tests compare it: rank, content, session, sender and seq (public ids differ between stores).</summary>
    private static List<string> Describe(IReadOnlyList<MessageHit> hits) =>
        [.. hits.Select(hit => $"{hit.Rank}|{hit.Message.Content}|{hit.Message.SessionName}|{hit.Message.PeerName}|{hit.Message.Seq}")];

    /// <summary>Messages as the tests compare them, with their position as the rank.</summary>
    private static List<string> Describe(IReadOnlyList<MessageRecord> messages) =>
        Describe(messages.Select((message, index) => new MessageHit(message, index + 1)).ToList());

    private static string Content(string described) => described.Split('|')[1];

    /// <summary>The hits without their ranks, for comparing a full-text result with a substring result as sets.</summary>
    private static List<string> Unranked(IReadOnlyList<MessageHit> hits) => Unranked(Describe(hits));

    private static List<string> Unranked(List<string> described) => [.. described.Select(hit => hit[(hit.IndexOf('|', StringComparison.Ordinal) + 1)..])];

    private static float[] Vector(int axis, int? towards = null, float tilt = 0)
    {
        var vector = new float[VectorSpace.Dimensions];
        vector[axis] = 1;
        if (towards is { } other)
        {
            vector[other] = tilt;
        }

        return vector;
    }

    private static NewMessage Msg(string peer, string content, DateTimeOffset createdAt) => new(peer, content, 1, null, createdAt);

    /// <summary>
    /// Seeds the same corpus into the in-memory reference and a new SQL database, then runs the full-text index
    /// maintenance until the index is ready (on a server without Full-Text Search, one check that must leave it not ready).
    /// </summary>
    private Task<Corpus> CorpusAsync(Func<IMemoryStore, FakeTimeProvider, Task> seed) =>
        Corpora.GetOrAdd((GetType(), seed.Method.Name), _ => new Lazy<Task<Corpus>>(() => SeedCorpusAsync(seed))).Value;

    private async Task<Corpus> SeedCorpusAsync(Func<IMemoryStore, FakeTimeProvider, Task> seed)
    {
        var referenceClock = new FakeTimeProvider(Start);
        var reference = new InMemoryMemoryStore(referenceClock);
        await seed(reference, referenceClock);

        var database = await CreateDatabaseAsync();
        var sqlClock = new FakeTimeProvider(Start);
        await seed(database.CreateStore(sqlClock), sqlClock);

        var state = new FullTextIndexState();
        var maintenance = database.CreateFullTextIndexMaintenance(state, TimeProvider.System);
        await maintenance.CheckAsync(Ct);
        if (HasFullText)
        {
            var deadline = DateTimeOffset.UtcNow + ReadyTimeout;
            while (!state.IsReady)
            {
                DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "the full-text index did not become ready");
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                await maintenance.CheckAsync(Ct);
            }
        }

        return new Corpus(
            reference, database.CreateStore(sqlClock), database.CreateStore(sqlClock, state), state.IsReady, database.ConnectionString);
    }

    private static async Task SeedWordsAsync(IMemoryStore store, FakeTimeProvider clock)
    {
        await store.Workspaces.GetOrCreateAsync(Workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(Workspace, Session, null, null, null, Ct);
        string[] contents =
        [
            "Lemon and LIME", "lemon lemon lime", "only lemon here", "lime then lemon", "orange lemon lime lemon",
            "kiwi alone", "the apple is red", "near and far", "東京 is big", "東京タワーに行きました",
            "100% sure", "100 percent", "a_b literal", "axb literal", "[x] marks", "x marks", "c:\\dir path", "lemonade stand",
            "the cat and the hat",
        ];
        await store.Messages.AppendAsync(
            Workspace,
            Session,
            [.. contents.Select((content, i) => Msg(i % 2 == 0 ? "bob" : "carol", content, Start.AddMinutes(i % 5)))],
            idempotency: null,
            Ct);
    }

    /// <summary>
    /// Two sessions with chunked, embedded messages: alice is a member of <see cref="Session"/> from minute 10 to 20 and
    /// of <see cref="Other"/> from minute 30; bob and carol send.
    /// </summary>
    private static async Task SeedVectorsAsync(IMemoryStore store, FakeTimeProvider clock)
    {
        await store.Workspaces.GetOrCreateAsync(Workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(Workspace, Session, null, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(Workspace, Other, null, null, null, Ct);
        var vectors = new List<float[]>();

        async Task AppendAsync(string session, string peer, string content, int minute, params float[][] chunkVectors)
        {
            await store.Messages.AppendAsync(
                Workspace,
                session,
                new MessageAppend(
                    [Msg(peer, content, Start.AddMinutes(minute))],
                    Chunks: [[.. chunkVectors.Select((_, i) => $"{content} part {i}")]]),
                Ct);
            vectors.AddRange(chunkVectors);
        }

        await AppendAsync(Session, "bob", "zebra before joining", 5, Vector(0), Vector(1));
        clock.SetUtcNow(Start.AddMinutes(10));
        await store.Sessions.AddPeersAsync(Workspace, Session, new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }, Ct);
        await AppendAsync(Session, "carol", "zebra at joining", 10, Vector(0, 1, 0.5f));
        await AppendAsync(Session, "bob", "zebra while member", 15, Vector(2), Vector(0, 2, 0.2f));
        await AppendAsync(Session, "carol", "zebra tied", 15, Vector(0, 1, 0.5f));
        clock.SetUtcNow(Start.AddMinutes(20));
        await store.Sessions.RemovePeersAsync(Workspace, Session, ["alice"], Ct);
        await AppendAsync(Session, "bob", "zebra at leaving", 20, Vector(1));
        await AppendAsync(Other, "bob", "zebra elsewhere before rejoining", 25, Vector(2));
        clock.SetUtcNow(Start.AddMinutes(30));
        await store.Sessions.AddPeersAsync(Workspace, Other, new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }, Ct);
        await AppendAsync(Other, "carol", "zebra elsewhere after rejoining", 35, Vector(2, 0, 0.7f), Vector(1, 2, 0.1f));
        await AppendAsync(Other, "bob", "zebra not embedded", 36);

        // Chunks are embedded in append order; content identifies each one in both stores.
        var pending = (await store.Embeddings.ListPendingAsync(1000, Ct)).ToDictionary(p => p.Content);
        var order = 0;
        foreach (var content in new[]
        {
            "zebra before joining", "zebra at joining", "zebra while member", "zebra tied", "zebra at leaving",
            "zebra elsewhere before rejoining", "zebra elsewhere after rejoining",
        })
        {
            for (var i = 0; pending.TryGetValue($"{content} part {i}", out var chunk); i++)
            {
                await store.Embeddings.SaveAsync(chunk, vectors[order++], "test-model", Ct);
            }
        }

        order.ShouldBe(vectors.Count);
    }

    /// <summary>
    /// <see cref="Live"/> and <see cref="Retired"/>, each with one session of embedded messages, for the tests that change
    /// rows under the store; the in-memory reference is not used.
    /// </summary>
    private static async Task SeedWorkspacesAsync(IMemoryStore store, FakeTimeProvider clock)
    {
        foreach (var workspace in new[] { Live, Retired })
        {
            await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
            await store.Sessions.GetOrCreateAsync(workspace, Session, null, null, null, Ct);
            var messages = await store.Messages.AppendAsync(
                workspace,
                Session,
                new MessageAppend(
                    [Msg("bob", "yak one", Start.AddMinutes(1)), Msg("bob", "yak two", Start.AddMinutes(2))],
                    Chunks: [["yak one"], ["yak two"]]),
                Ct);
            var ids = messages.Select(message => message.PublicId).ToHashSet(StringComparer.Ordinal);
            foreach (var chunk in (await store.Embeddings.ListPendingAsync(1000, Ct)).Where(chunk => ids.Contains(chunk.SourceId)))
            {
                await store.Embeddings.SaveAsync(chunk, Vector(0), "test-model", Ct);
            }
        }
    }

    /// <summary>Every reader of <paramref name="workspace"/>'s messages, one per statement shape the search builds, as its count.</summary>
    private static (string Name, Func<Task<int>> Count)[] Readers(Corpus corpus, string workspace)
    {
        var request = new MessageSearchRequest(workspace, new MessageSearchScope.Workspace(), null);
        var bob = request with { Scope = new MessageSearchScope.PeerPerspective("bob") };
        return
        [
            ("vector", async () => (await corpus.Ready.Search.VectorAsync(request, Vector(0), 100, null, Ct)).Count),
            ("vector capped", async () => (await corpus.Ready.Search.VectorAsync(request, Vector(0), 100, 10, Ct)).Count),
            ("lexical like", async () => (await corpus.Like.Search.LexicalAsync(request, ["yak"], 100, Ct)).Count),
            ("lexical ready", async () => (await corpus.Ready.Search.LexicalAsync(request, ["yak"], 100, Ct)).Count),
            ("list time", async () => (await corpus.Ready.Search.ListAsync(request, new MessageWindow.Time(null, null, true), 100, Ct)).Count),
            ("list time bounded", async () => (await corpus.Ready.Search.ListAsync(
                bob, new MessageWindow.Time(Start, Start.AddMinutes(5), false), 100, Ct)).Count),
            ("list seq", async () => (await corpus.Ready.Search.ListAsync(
                request, new MessageWindow.SeqRange(Session, 1, 10, false), 100, Ct)).Count),
        ];
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync(Ct);
    }

    /// <param name="Like">A SQL store whose lexical search always uses LIKE.</param>
    /// <param name="Ready">A SQL store using the full-text index whenever the maintenance found it ready.</param>
    /// <param name="ConnectionString">The SQL stores' database, for rows a test writes beneath them.</param>
    private sealed record Corpus(IMemoryStore Reference, IMemoryStore Like, IMemoryStore Ready, bool IsFullTextReady, string ConnectionString);

    /// <summary>
    /// Marks <see cref="Live"/> deleting on a connection of its own as each armed read's message statement is about to run:
    /// after the read's workspace lookup saw it live, so only the statement's own predicate can see the deletion. It watches
    /// SqlClient's command events, which every connection in the process raises, so it acts only on its own database.
    /// </summary>
    private sealed class DeletingBeforeMessageStatement : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _connectionString;
        private readonly string _database;
        private readonly List<IDisposable> _subscriptions = [];
        private int _armed;
        private int _marked;

        public DeletingBeforeMessageStatement(string connectionString)
        {
            _connectionString = connectionString;
            _database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
            lock (_subscriptions)
            {
                _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
            }
        }

        /// <summary>How many message statements ran after the workspace was marked deleting beneath them.</summary>
        public int Marked => Volatile.Read(ref _marked);

        /// <summary>Marks the workspace deleting before the next message statement on this database, once.</summary>
        public void Arm() => Volatile.Write(ref _armed, 1);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key != "Microsoft.Data.SqlClient.WriteCommandBefore"
                || value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is not SqlCommand command
                || command.Connection?.Database != _database
                || !command.CommandText.Contains("dbo.Messages", StringComparison.Ordinal)
                || !command.Parameters.Contains("@workspace")
                || Interlocked.Exchange(ref _armed, 0) == 0)
            {
                return;
            }

            // Synchronous: the command waits for this to commit.
            using var connection = new SqlConnection(_connectionString);
            connection.Open();
            using var mark = new SqlCommand("UPDATE dbo.Workspaces SET LifecycleState = 2 WHERE Name = @name", connection);
            mark.Parameters.AddWithValue("@name", Live);
            mark.ExecuteNonQuery().ShouldBe(1);
            Interlocked.Increment(ref _marked);
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                _subscriptions.ForEach(subscription => subscription.Dispose());
            }
        }
    }
}

[Collection(SqlServerDockerGroup.Name)]
public sealed class SqlMessageSearchFtsTests(SqlServerFixture fixture) : SqlMessageSearchTests
{
    protected override bool HasFullText => true;

    private protected override Task<SqlTestDatabase> CreateDatabaseAsync() => SqlTestDatabase.CreateAsync(fixture);
}

[Collection(SqlServerNoFtsDockerGroup.Name)]
public sealed class SqlMessageSearchNoFtsTests(SqlServerNoFtsFixture fixture) : SqlMessageSearchTests
{
    protected override bool HasFullText => false;

    private protected override Task<SqlTestDatabase> CreateDatabaseAsync() => SqlTestDatabase.CreateAsync(fixture);
}
