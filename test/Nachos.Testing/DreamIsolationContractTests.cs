using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Core.Configuration;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.Core.Tokens;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// A dream of (alice, bob) never reads, cites, replaces, deletes or writes another pair's or another workspace's
/// conclusions or card, and reads messages only as alice saw them: each dream tool, and the commit, over a provider.
/// </summary>
/// <remarks>
/// One effect does cross pairs: the support cascade is workspace-wide, so a dream's deletion also removes another pair's
/// conclusion that cites the deleted one.
/// </remarks>
public abstract class DreamIsolationContractTests : M3ContractTestBase
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private const string Carol = "carol";
    private static readonly DreamGateThresholds Gates = new(1, TimeSpan.FromHours(1), TimeSpan.FromHours(8));
    // Holds nothing to release; static so the class need not be disposable.
    private static readonly DeterministicEmbeddingGenerator Embeddings = new();

    [Fact]
    public async Task ReadToolsReturnOnlyThePairsConclusions()
    {
        var world = await ArrangeWorldAsync();
        var context = Context(world);

        foreach (var agent in DreamAgentLoop.Agents)
        {
            var tools = Toolset(world.Store).For(agent, context, new InputBudget(1_000_000), []);
            foreach (var read in new[] { DreamToolNames.GetRecentConclusions, DreamToolNames.SearchConclusions })
            {
                if (tools.All(tool => tool.Name != read))
                {
                    continue;
                }

                var arguments = read == DreamToolNames.SearchConclusions
                    ? new JsonObject { ["query"] = "tea", ["top_k"] = 25 }
                    : [];
                var result = await CallAsync(tools.Single(tool => tool.Name == read), arguments);

                Ids(result, "conclusions").ShouldBe(
                    [world.InS1.PublicId, world.InS2.PublicId, world.Newest.PublicId], ignoreOrder: true, $"{agent}/{read}");
            }
        }
    }

    [Fact]
    public async Task ASessionScopeOrARestrictedPolicyNeverShowsAnotherSession()
    {
        var world = await ArrangeWorldAsync();
        var scoped = Toolset(world.Store).For(
            DreamAgentLoop.DeductionAgent, Context(world, session: world.S1), new InputBudget(1_000_000), []);
        Ids(await CallAsync(scoped.Single(t => t.Name == DreamToolNames.GetRecentConclusions), []), "conclusions")
            .ShouldBe([world.InS1.PublicId]);

        var restricted = Context(world, policy: VisibilityPolicy.Create([world.S1], null));
        var tools = Toolset(world.Store).For(DreamAgentLoop.DeductionAgent, restricted, new InputBudget(1_000_000), []);
        foreach (var read in new[] { DreamToolNames.GetRecentConclusions, DreamToolNames.SearchConclusions })
        {
            var arguments = read == DreamToolNames.SearchConclusions ? new JsonObject { ["query"] = "tea" } : [];
            Ids(await CallAsync(tools.Single(t => t.Name == read), arguments), "conclusions").ShouldBe([world.InS1.PublicId], read);
        }

        foreach (var (name, tool, arguments) in Mutations(world, restricted, new DreamStagedChanges(), world.InS2.PublicId))
        {
            var error = (await CallAsync(tool, arguments))["error"].ShouldNotBeNull(name).GetValue<string>();
            error.ShouldContain(world.InS2.PublicId, Case.Sensitive, name);
        }
    }

    [Fact]
    public async Task NoMutationToolAcceptsAnotherPairsOrWorkspacesConclusion()
    {
        var world = await ArrangeWorldAsync();

        foreach (var foreign in world.Foreign)
        {
            var staged = new DreamStagedChanges();
            foreach (var (name, tool, arguments) in Mutations(world, await ReadAsync(world, Context(world)), staged, foreign.PublicId))
            {
                var because = $"{name} with {foreign.Content}";
                var result = await CallAsync(tool, arguments);
                result["error"].ShouldNotBeNull(because).GetValue<string>().ShouldContain(foreign.PublicId, Case.Sensitive, because);
            }

            staged.CitedConclusionIds.ShouldBeEmpty();
        }

        // Control: the same calls over the pair's own conclusions are accepted.
        foreach (var (name, tool, arguments) in Mutations(world, await ReadAsync(world, Context(world)), new DreamStagedChanges(), world.InS2.PublicId))
        {
            (await CallAsync(tool, arguments)).ContainsKey("error").ShouldBeFalse(name);
        }
    }

    [Fact]
    public async Task SearchMessagesShowsOnlyWhatTheObserverSawWhileAMember()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await ArrangeWorkspaceAsync(store);
        var session = Unique("sess");
        var elsewhere = Unique("sess");
        var otherWorkspace = await ArrangeWorkspaceAsync(store);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Roster(Bob), Ct);
        await store.Sessions.GetOrCreateAsync(workspace, elsewhere, null, null, Roster(Bob, Carol), Ct);
        await store.Sessions.GetOrCreateAsync(otherWorkspace, session, null, null, Roster(Alice, Bob), Ct);

        await PostAsync(store, workspace, session, "tea before alice joined");
        await store.Sessions.AddPeersAsync(workspace, session, Roster(Alice), Ct);
        var seen = await PostAsync(store, workspace, session, "tea while alice listened");
        await store.Sessions.RemovePeersAsync(workspace, session, [Alice], Ct);
        await PostAsync(store, workspace, session, "tea after alice left");
        await PostAsync(store, workspace, elsewhere, "tea where alice never was");
        await PostAsync(store, otherWorkspace, session, "tea in another workspace");

        var context = new DreamAgentContext(
            new DreamRequest(workspace, DreamType.Omni, Alice, Bob, false, null, DreamTrigger.Manual), null, VisibilityPolicy.Unrestricted);
        foreach (var agent in DreamAgentLoop.Agents)
        {
            var tools = Toolset(store).For(agent, context, new InputBudget(1_000_000), []);
            if (tools.SingleOrDefault(t => t.Name == DreamToolNames.SearchMessages) is { } search)
            {
                Ids(await CallAsync(search, new() { ["query"] = "tea", ["limit"] = 10 }), "messages")
                    .ShouldBe([seen.PublicId], agent);
            }
        }
    }

    [Fact]
    public async Task CommitRefusesEveryForeignTargetAndSource()
    {
        var world = await ArrangeWorldAsync();
        var lease = await BegunAsync(world);
        var before = WithoutPairCounter(await SnapshotAsync(world));
        var tombstones = world.Foreign.Select(f => new DreamTombstone(f.PublicId, world.Newest.PublicId, f.Content)).ToList();
        var created = world.Foreign
            .Select(f => new NewConclusion(Alice, Bob, null, ConclusionLevel.Deductive, $"from {f.Content}", null, [f.PublicId], null))
            .Append(new NewConclusion(Carol, Bob, null, ConclusionLevel.Deductive, "for carol", null, [world.InS1.PublicId], null))
            .Append(new NewConclusion(Alice, Carol, null, ConclusionLevel.Deductive, "about carol", null, [world.InS1.PublicId], null))
            .ToList();

        var result = await world.Store.Dreams.CommitAsync(
            lease,
            Request(world.Workspace),
            new DreamCommit(created, tombstones, ["IDENTITY: foreign"], null, DreamPhase.Induction, [], Complete: true)
            {
                CardSourceIds = [world.Foreign[0].PublicId],
            },
            Ct);

        (result.Created, result.Tombstoned, result.Dropped).ShouldBe((0, 0, created.Count + tombstones.Count));
        WithoutPairCounter(await SnapshotAsync(world)).ShouldBe(before);
    }

    [Fact]
    public async Task CommitRefusesAForeignReplacementAndCardSource()
    {
        var world = await ArrangeWorldAsync();
        foreach (var foreign in world.Foreign)
        {
            var lease = await BegunAsync(world);
            var before = WithoutPairCounter(await SnapshotAsync(world));

            var result = await world.Store.Dreams.CommitAsync(
                lease,
                Request(world.Workspace),
                new DreamCommit([], [new(world.InS1.PublicId, foreign.PublicId, world.InS1.Content)], ["IDENTITY: foreign"], null, DreamPhase.Induction, [], Complete: true)
                {
                    CardSourceIds = [foreign.PublicId],
                },
                Ct);

            (result.Tombstoned, result.Dropped).ShouldBe((0, 1), foreign.Content);
            WithoutPairCounter(await SnapshotAsync(world)).ShouldBe(before, foreign.Content);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitWritesOnlyThePairsRowsAndCard(bool hasCard)
    {
        var world = await ArrangeWorldAsync();
        DateTimeOffset? read = hasCard
            ? (await world.Store.PeerCards.SetAsync(world.Workspace, Alice, Bob, ["IDENTITY: before"], PeerCardAuthor.Api, Ct)).UpdatedAt
            : null;
        var lease = await BegunAsync(world);
        var others = (await SnapshotAsync(world)).Where(line => !line.StartsWith("pair ", StringComparison.Ordinal)).ToList();

        // The new row rests on a conclusion the same commit keeps, so it must be written.
        var result = await world.Store.Dreams.CommitAsync(
            lease,
            Request(world.Workspace),
            new DreamCommit(
                [new NewConclusion(Alice, Bob, null, ConclusionLevel.Deductive, "derived", null, [world.Newest.PublicId], null)],
                [new(world.InS1.PublicId, world.InS2.PublicId, world.InS1.Content)],
                ["IDENTITY: written"],
                read,
                DreamPhase.Induction,
                [],
                Complete: true)
            {
                CardSourceIds = [world.InS2.PublicId],
            },
            Ct);

        (result.Created, result.Tombstoned, result.Dropped, result.CardConflict).ShouldBe((1, 1, 0, false));
        var after = await SnapshotAsync(world);
        after.Where(line => !line.StartsWith("pair ", StringComparison.Ordinal)).ShouldBe(others);
        after.ShouldContain("pair card IDENTITY: written");
        after.ShouldContain(line => line.StartsWith("pair ", StringComparison.Ordinal) && line.EndsWith(" derived", StringComparison.Ordinal));
    }

    /// <summary>The card a run reads into its prompt, and the one its commit returns, are the pair's own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginAndCommitReturnOnlyThePairsCard(bool hasCard)
    {
        var world = await ArrangeWorldAsync();
        if (hasCard)
        {
            await world.Store.PeerCards.SetAsync(world.Workspace, Alice, Bob, ["IDENTITY: mine"], PeerCardAuthor.Api, Ct);
        }

        var lease = await LeasedAsync(world);
        var begun = await world.Store.Dreams.BeginAsync(lease, Gates, Ct);
        var committed = await world.Store.Dreams.CommitAsync(
            lease, Request(world.Workspace), new DreamCommit([], [], null, null, DreamPhase.Induction, [], Complete: true), Ct);

        foreach (var card in new[] { begun.Snapshot.ShouldNotBeNull().Card, committed.Card })
        {
            if (hasCard)
            {
                var own = card.ShouldNotBeNull();
                (own.WorkspaceName, own.ObserverName, own.ObservedName).ShouldBe((world.Workspace, Alice, Bob));
                own.Entries.ShouldBe(["IDENTITY: mine"]);
            }
            else
            {
                card.ShouldBeNull();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitRefusesARequestThatIsNotItsLeases(bool otherWorkspace)
    {
        var world = await ArrangeWorldAsync();
        var lease = await BegunAsync(world);
        var before = await SnapshotAsync(world);
        var request = otherWorkspace
            ? Request(world.Other)
            : new DreamRequest(world.Workspace, DreamType.Omni, Carol, Bob, false, null, DreamTrigger.Manual);

        await Should.ThrowAsync<ArgumentException>(() => world.Store.Dreams.CommitAsync(
            lease,
            request,
            new DreamCommit([], [], ["IDENTITY: foreign"], null, DreamPhase.Induction, [], Complete: true),
            Ct));

        (await SnapshotAsync(world)).ShouldBe(before);
    }

    // ---------------------------------------------------------------- helpers

    private static Dictionary<string, SessionPeerConfig> Roster(params string[] names) =>
        names.ToDictionary(name => name, name => new SessionPeerConfig(ObserveOthers: name == Alice ? true : null));

    private static async Task<string> ArrangeWorkspaceAsync(IMemoryStore store)
    {
        var workspace = Unique("ws");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        foreach (var peer in new[] { Alice, Bob, Carol })
        {
            await store.Peers.GetOrCreateAsync(workspace, peer, null, null, Ct);
        }

        return workspace;
    }

    /// <summary>The pair's two conclusions, one per session, beside one of every other pair and of another workspace.</summary>
    private async Task<World> ArrangeWorldAsync()
    {
        var (store, clock) = await NewStoreAsync();
        var workspace = await ArrangeWorkspaceAsync(store);
        var other = await ArrangeWorkspaceAsync(store);
        var s1 = Unique("sess");
        var s2 = Unique("sess");
        foreach (var name in new[] { workspace, other })
        {
            await store.Sessions.GetOrCreateAsync(name, s1, null, null, Roster(Alice, Bob, Carol), Ct);
            await store.Sessions.GetOrCreateAsync(name, s2, null, null, Roster(Alice, Bob, Carol), Ct);
        }

        var inS1 = await AddAsync(store, workspace, Alice, Bob, s1, "tea in the pair, first");
        clock.Advance(TimeSpan.FromMinutes(1));
        var inS2 = await AddAsync(store, workspace, Alice, Bob, s2, "tea in the pair, second");
        List<ConclusionRecord> foreign =
        [
            await AddAsync(store, workspace, Carol, Bob, s1, "tea of another observer"),
            await AddAsync(store, workspace, Alice, Carol, s1, "tea about another peer"),
            await AddAsync(store, workspace, Bob, Alice, s1, "tea of the reversed pair"),
            await AddAsync(store, other, Alice, Bob, s1, "tea in another workspace"),
        ];
        clock.Advance(TimeSpan.FromMinutes(1));
        // Newer than every other row: a deletion is then refused for where its ids belong, never for its replacement's age.
        var newest = await AddAsync(store, workspace, Alice, Bob, s2, "tea in the pair, newest");
        foreach (var (name, observer, observed) in OtherCards(workspace, other))
        {
            await store.PeerCards.SetAsync(name, observer, observed, ["IDENTITY: untouched"], PeerCardAuthor.Api, Ct);
        }

        return new World(store, workspace, other, s1, inS1, inS2, newest, foreign);
    }

    private static (string Workspace, string Observer, string Observed)[] OtherCards(string workspace, string other) =>
        [(workspace, Carol, Bob), (workspace, Alice, Carol), (workspace, Bob, Alice), (other, Alice, Bob)];

    private static async Task<ConclusionRecord> AddAsync(
        IMemoryStore store, string workspace, string observer, string observed, string session, string content)
    {
        var vector = (await Embeddings.GenerateAsync([content]))[0].Vector.ToArray();
        return (await store.Conclusions.InsertAsync(
            workspace,
            [new NewConclusion(observer, observed, session, ConclusionLevel.Explicit, content, vector, [], null)],
            Ct)).Single();
    }

    private static async Task<MessageRecord> PostAsync(IMemoryStore store, string workspace, string session, string content)
    {
        var message = (await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([new NewMessage(Bob, content, 5, null, null)], Chunks: [[content]]), Ct)).Single();
        var pending = await store.Embeddings.ListPendingAsync(100_000, Ct);
        var vector = (await Embeddings.GenerateAsync([content]))[0].Vector.ToArray();
        await store.Embeddings.SaveAsync(
            pending.Single(p => p.Kind == PendingEmbeddingKind.MessageChunk && p.SourceId == message.PublicId), vector, "test", Ct);
        return message;
    }

    private static DreamRequest Request(string workspace) =>
        new(workspace, DreamType.Omni, Alice, Bob, false, null, DreamTrigger.Manual);

    /// <summary>Reads the pair's recent conclusions as the run would: a dream deletes only what it has read.</summary>
    private static async Task<DreamAgentContext> ReadAsync(World world, DreamAgentContext context)
    {
        var tools = Toolset(world.Store).For(DreamAgentLoop.DeductionAgent, context, new InputBudget(1_000_000), []);
        await CallAsync(tools.Single(t => t.Name == DreamToolNames.GetRecentConclusions), new JsonObject { ["limit"] = 50 });
        return context;
    }

    private static DreamAgentContext Context(World world, string? session = null, VisibilityPolicy? policy = null) =>
        new(new DreamRequest(world.Workspace, DreamType.Omni, Alice, Bob, false, session, DreamTrigger.Manual), null, policy ?? VisibilityPolicy.Unrestricted);

    private static DreamToolset Toolset(IMemoryStore store) => new(
        new ConclusionService(store, null, Embeddings),
        new HybridSearchService(store, Options.Create(new NachosOptions()), Embeddings),
        new TiktokenTokenCounter(),
        Embeddings);

    /// <summary>Every mutation tool, citing <paramref name="id"/> in each place it takes a conclusion id.</summary>
    private static (string Name, AIFunction Tool, JsonObject Arguments)[] Mutations(
        World world, DreamAgentContext context, DreamStagedChanges staged, string id)
    {
        var conclusions = new ConclusionService(world.Store, null, Embeddings);
        var own = world.InS1.PublicId;
        var card = new JsonObject { ["entries"] = new JsonArray(new JsonObject { ["text"] = "IDENTITY: Bo", ["source_ids"] = new JsonArray(id) }) };
        var deductive = new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject { ["content"] = "d", ["source_ids"] = new JsonArray(id), ["kind"] = "deductive" }),
        };
        var inductive = new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject
            {
                ["content"] = "i",
                ["source_ids"] = new JsonArray(own, id),
                ["pattern_type"] = "preference",
                ["confidence"] = "low",
            }),
        };
        static JsonObject Delete(string target, string replacement) => new()
        {
            ["items"] = new JsonArray(new JsonObject { ["id"] = target, ["reason"] = "outdated", ["replaced_by"] = replacement }),
        };

        // A replacement must be newer than its target: the newest row replaces, and the oldest is replaced.
        return
        [
            ("deductive", new CreateDeductiveConclusionsTool(conclusions, context, staged), deductive),
            ("inductive", new CreateInductiveConclusionsTool(conclusions, context, staged), inductive),
            ("delete target", new DeleteConclusionsTool(conclusions, context, new DreamStagedChanges(), 25), Delete(id, world.Newest.PublicId)),
            ("delete replacement", new DeleteConclusionsTool(conclusions, context, new DreamStagedChanges(), 25), Delete(own, id)),
            ("card", new UpdatePeerCardTool(conclusions, context, staged), card),
        ];
    }

    private static async Task<WorkLease> BegunAsync(World world)
    {
        var lease = await LeasedAsync(world);
        (await world.Store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        return lease;
    }

    private static async Task<WorkLease> LeasedAsync(World world)
    {
        await world.Store.Dreams.ScheduleAsync(Request(world.Workspace), Start, Ct);
        var lease = (await world.Store.WorkQueue.TryAcquireAsync(
            "worker-1",
            new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate },
            Lease,
            Ct)).ShouldNotBeNull();
        return lease;
    }

    /// <summary>Every live conclusion, card and dream counter of both workspaces; the dreamed pair's lines start <c>pair </c>.</summary>
    private static async Task<List<string>> SnapshotAsync(World world)
    {
        var lines = new List<string>();
        var cards = OtherCards(world.Workspace, world.Other).Append((world.Workspace, Alice, Bob)).ToList();
        foreach (var workspace in new[] { world.Workspace, world.Other })
        {
            var live = (await world.Store.Conclusions.ListAsync(
                workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct)).Items;
            lines.AddRange(live.Select(c =>
            {
                var prefix = workspace == world.Workspace && c.ObserverName == Alice && c.ObservedName == Bob ? "pair " : "";
                return $"{prefix}{c.PublicId} {c.Content}";
            }));
        }

        foreach (var (workspace, observer, observed) in cards)
        {
            var prefix = workspace == world.Workspace && observer == Alice && observed == Bob ? "pair " : "";
            var card = await world.Store.PeerCards.GetAsync(workspace, observer, observed, Ct);
            var collection = await world.Store.Conclusions.GetCollectionAsync(workspace, observer, observed, Ct);
            lines.Add($"{prefix}card {string.Join('|', card?.Entries ?? [])}");
            lines.Add($"{prefix}collection {observer}/{observed} {collection?.NewExplicitCount} {collection?.LastDreamAt:O}");
        }

        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    /// <summary>Without the dreamed pair's counter line, which every completed dream of the pair stamps.</summary>
    private static List<string> WithoutPairCounter(List<string> lines) =>
        [.. lines.Where(line => !line.StartsWith("pair collection ", StringComparison.Ordinal))];

    private static async Task<JsonObject> CallAsync(AIFunction tool, JsonObject arguments)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments.ToJsonString())!;
        return JsonNode.Parse((await tool.InvokeAsync(new AIFunctionArguments(values))).ShouldBeOfType<string>())!.AsObject();
    }

    private static string[] Ids(JsonObject result, string property) =>
        [.. result[property].ShouldNotBeNull(result.ToJsonString()).AsArray().Select(row => row!["id"]!.GetValue<string>())];

    private sealed record World(
        IMemoryStore Store,
        string Workspace,
        string Other,
        string S1,
        ConclusionRecord InS1,
        ConclusionRecord InS2,
        ConclusionRecord Newest,
        List<ConclusionRecord> Foreign);
}
