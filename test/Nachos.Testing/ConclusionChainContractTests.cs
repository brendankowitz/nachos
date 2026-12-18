using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// The reverse source query, <see cref="IConclusionStore.ListDerivedFromAsync"/>: the live conclusions of one collection
/// that cite any of the given sources, by id. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class ConclusionChainContractTests : M3ContractTestBase
{
    private const string Alice = "alice";
    private const string Bob = "bob";

    [Fact]
    public async Task DerivedFromReturnsLiveDependentsOnly()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var b = await AddAsync(store, workspace, "b", session);
        var fromA = await AddAsync(store, workspace, "from a", null, a);
        var fromBoth = await AddAsync(store, workspace, "from both", null, a, b);
        var gone = await AddAsync(store, workspace, "gone", null, b, a);
        await AddAsync(store, workspace, "from b", null, b);
        await AddAsync(store, workspace, "unsourced", null);
        await store.Conclusions.TombstoneAsync(workspace, gone, Ct);

        var derived = await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [a], 10, Ct);

        derived.Select(c => c.PublicId).ShouldBe([fromA, fromBoth]);
        derived[1].Content.ShouldBe("from both");
        derived[1].SourceIds.ShouldBe([a, b], ignoreOrder: true);
    }

    [Fact]
    public async Task DerivedFromIsCollectionScoped()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var own = await AddAsync(store, workspace, "own", null, a);
        await AddForAsync(store, workspace, Bob, Alice, "other collection", null, a);
        var other = await NewPairAsync(store);
        var foreignSource = await AddAsync(store, other.Workspace, "a", other.Session);
        await AddAsync(store, other.Workspace, "other workspace", null, foreignSource);

        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [a], 10, Ct)).Select(c => c.PublicId).ShouldBe([own]);
        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [foreignSource], 10, Ct)).ShouldBeEmpty();
        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, "carol", [a], 10, Ct)).ShouldBeEmpty();
        await Should.ThrowAsync<NotFoundException>(() => store.Conclusions.ListDerivedFromAsync(Unique("ws"), Alice, Bob, [a], 10, Ct));
    }

    [Fact]
    public async Task DerivedFromRespectsLimitAndOrder()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        var b = await AddAsync(store, workspace, "b", session);
        var first = await AddAsync(store, workspace, "first", null, b);
        var second = await AddAsync(store, workspace, "second", null, a);
        var third = await AddAsync(store, workspace, "third", null, b, a);

        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [a, b], 2, Ct)).Select(c => c.PublicId).ShouldBe([first, second]);
        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [b, a, b], 10, Ct)).Select(c => c.PublicId)
            .ShouldBe([first, second, third]);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [a], 0, Ct));
    }

    [Fact]
    public async Task DerivedFromEmptySourcesReturnsEmpty()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewPairAsync(store);
        var a = await AddAsync(store, workspace, "a", session);
        await AddAsync(store, workspace, "from a", null, a);

        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [], 10, Ct)).ShouldBeEmpty();
        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [Unique("missing")], 10, Ct)).ShouldBeEmpty();
    }

    /// <summary>
    /// A source purged with its session is gone, not merely tombstoned: it no longer finds the dependent it supported,
    /// while the dependent stays live on its surviving source, which still finds it.
    /// </summary>
    [Fact]
    public async Task DerivedFromIgnoresPurgedSource()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, purged) = await NewPairAsync(store);
        var kept = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, kept, null, null, Members(Alice, Bob), Ct);
        var a = await AddAsync(store, workspace, "a", purged);
        var b = await AddAsync(store, workspace, "b", kept);
        var dependent = await AddAsync(store, workspace, "from both", null, a, b);
        await store.Deletion.BeginDeleteSessionAsync(workspace, purged, Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, purged);
        await store.Deletion.CancelOtherWorkAsync(lease, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(lease, target, 500, Ct))
        {
        }

        await store.Deletion.RemoveAsync(lease, target, Ct);

        (await store.Conclusions.GetAsync(workspace, a, Ct)).ShouldBeNull();
        (await store.Conclusions.GetAsync(workspace, dependent, Ct)).ShouldNotBeNull();
        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [a], 10, Ct)).ShouldBeEmpty();
        (await store.Conclusions.ListDerivedFromAsync(workspace, Alice, Bob, [b], 10, Ct)).Select(c => c.PublicId).ShouldBe([dependent]);
    }

    private static async Task<(string Workspace, string Session)> NewPairAsync(IMemoryStore store)
    {
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members(Alice, Bob), Ct);
        return (workspace, session);
    }

    private static Task<string> AddAsync(IMemoryStore store, string workspace, string content, string? session, params string[] sources) =>
        AddForAsync(store, workspace, Alice, Bob, content, session, sources);

    /// <summary>Inserts a conclusion: explicit in <paramref name="session"/> without sources, else deductive.</summary>
    private static async Task<string> AddForAsync(
        IMemoryStore store, string workspace, string observer, string observed, string content, string? session, params string[] sources)
    {
        var level = session is null ? ConclusionLevel.Deductive : ConclusionLevel.Explicit;
        var inserted = await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion(observer, observed, session, level, content, null, sources, null)], Ct);
        return inserted.ShouldHaveSingleItem().PublicId;
    }
}
