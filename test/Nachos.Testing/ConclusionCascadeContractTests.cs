using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// The support cascade (plan D38): tombstoning a conclusion tombstones, to a fixpoint, every live conclusion that has
/// sources and no live source left. Driven through dream commits; a provider's test project derives from this class.
/// </summary>
public abstract class ConclusionCascadeContractTests : M3ContractTestBase
{
    private const string Alice = "alice";
    private const string Bob = "bob";

    private static readonly DreamGateThresholds Gates = new(1, TimeSpan.FromHours(1), TimeSpan.FromHours(8));

    /// <summary>
    /// Appends <paramref name="sourceId"/> to the sources of <paramref name="derivedId"/> in the provider's storage. No
    /// public operation can (sources resolve only to conclusions that already exist), so this is how a test stores a cycle.
    /// </summary>
    protected abstract Task AddSourceAsync(IMemoryStore store, string workspace, string derivedId, string sourceId);

    [Fact]
    public async Task CascadeTombstonesDependentWithoutLiveSource()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        await AddAsync(store, workspace, "d", null, a);

        (await TombstoneByDreamAsync(store, workspace, a)).ShouldBe(2);

        (await LiveAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CascadeStopsAtFixpoint()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var b = await AddAsync(store, workspace, "b", session);
        var d1 = await AddAsync(store, workspace, "d1", null, a);
        var d2 = await AddAsync(store, workspace, "d2", null, d1);
        await AddAsync(store, workspace, "d3", null, d2, b);
        await AddAsync(store, workspace, "d4", null, b);

        (await TombstoneByDreamAsync(store, workspace, a)).ShouldBe(3);

        (await LiveAsync(store, workspace)).ShouldBe(["b", "d3", "d4"], ignoreOrder: true);
    }

    [Fact]
    public async Task ConclusionSurvivesWhileAnySourceIsLive()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var b = await AddAsync(store, workspace, "b", session);
        await AddAsync(store, workspace, "both", null, a, b);

        (await TombstoneByDreamAsync(store, workspace, a)).ShouldBe(1);
        (await LiveAsync(store, workspace)).ShouldBe(["b", "both"], ignoreOrder: true);

        (await TombstoneByDreamAsync(store, workspace, b)).ShouldBe(2);
        (await LiveAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CascadeTerminatesOnSourceCycles()
    {
        // x and y cite each other; x also cites a.
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var x = await AddAsync(store, workspace, "x", null, a);
        var y = await AddAsync(store, workspace, "y", null, x);
        await AddSourceAsync(store, workspace, x, y);
        // On the pool, so a cascade that loops fails at the bound instead of hanging the run (InMemory runs synchronously).
        var bound = TimeSpan.FromSeconds(30);

        // The cycle supports itself: x keeps a live source (y) after a goes.
        (await Task.Run(() => TombstoneByDreamAsync(store, workspace, a), Ct).WaitAsync(bound, Ct)).ShouldBe(1);
        (await LiveAsync(store, workspace)).ShouldBe(["x", "y"], ignoreOrder: true);

        // Tombstoning x leaves y unsupported; y's tombstone reaches x again, already tombstoned, and the cascade stops.
        (await Task.Run(() => TombstoneByDreamAsync(store, workspace, x), Ct).WaitAsync(bound, Ct)).ShouldBe(2);
        (await LiveAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CascadeCountsDiamondDescendantsOnce()
    {
        // Descendants reached along several paths in the same round are tombstoned and counted once.
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var x = await AddAsync(store, workspace, "x", null, a);
        var y = await AddAsync(store, workspace, "y", null, a);
        var z = await AddAsync(store, workspace, "z", null, x, y);
        await AddAsync(store, workspace, "w", null, z, x, y);

        (await TombstoneByDreamAsync(store, workspace, a)).ShouldBe(5);

        (await LiveAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CascadeHandlesDeepChains()
    {
        const int depth = 300;
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var root = await AddAsync(store, workspace, "root", session);
        var previous = root;
        for (var level = 1; level <= depth; level++)
        {
            previous = await AddAsync(store, workspace, $"level {level}", null, previous);
        }

        var keep = await AddAsync(store, workspace, "keep", session);

        (await TombstoneByDreamAsync(store, workspace, root)).ShouldBe(depth + 1);

        (await LiveAsync(store, workspace)).ShouldBe(["keep"]);
        (await store.Conclusions.GetAsync(workspace, keep, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ExplicitConclusionWithoutSourcesIsNeverCascaded()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        await AddAsync(store, workspace, "b", session);
        await AddAsync(store, workspace, "unsourced", null);
        await AddAsync(store, workspace, "from a", null, a);

        (await TombstoneByDreamAsync(store, workspace, a)).ShouldBe(2);

        (await LiveAsync(store, workspace)).ShouldBe(["b", "unsourced"], ignoreOrder: true);
    }

    private static async Task<(string Workspace, string Session)> NewPairAsync(IMemoryStore store)
    {
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members(Alice, Bob), Ct);
        return (workspace, session);
    }

    /// <summary>Inserts a conclusion of (alice, bob): explicit in <paramref name="session"/> without sources, else deductive.</summary>
    private static async Task<string> AddAsync(IMemoryStore store, string workspace, string content, string? session, params string[] sources)
    {
        var level = session is null ? ConclusionLevel.Deductive : ConclusionLevel.Explicit;
        var inserted = await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion(Alice, Bob, session, level, content, null, sources, null)], Ct);
        var record = inserted.ShouldHaveSingleItem();
        record.SourceIds.Count.ShouldBe(sources.Distinct().Count());
        return record.PublicId;
    }

    /// <summary>The content prefix of the replacements the helper states, which <see cref="LiveAsync"/> leaves out.</summary>
    private const string Replacement = "replacement of";

    /// <summary>Tombstones <paramref name="id"/> by a completed manual omni dream; returns the commit's tombstone count.</summary>
    private static async Task<int> TombstoneByDreamAsync(IMemoryStore store, string workspace, string id)
    {
        var replacement = (await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion(Alice, Bob, null, ConclusionLevel.Explicit, $"{Replacement} {id}", null, [], null)], Ct))
            .Single().PublicId;
        var content = (await store.Conclusions.GetAsync(workspace, id, Ct)).ShouldNotBeNull().Content;
        var request = new DreamRequest(workspace, DreamType.Omni, Alice, Bob, false, null, DreamTrigger.Manual);
        (await store.Dreams.ScheduleAsync(request, Start, Ct)).ShouldBe(DreamScheduleResult.Scheduled);
        var lease = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        var result = await store.Dreams.CommitAsync(
            lease, request, new DreamCommit([], [new(id, replacement, content)], null, null, DreamPhase.Induction, [], Complete: true), Ct);
        return result.Tombstoned;
    }

    private static async Task<IReadOnlyList<string>> LiveAsync(IMemoryStore store, string workspace) =>
        [.. (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct))
            .Items.Select(c => c.Content).Where(content => !content.StartsWith(Replacement, StringComparison.Ordinal))];
}
