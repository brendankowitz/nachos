using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// What a read of one scope, or of a list of scopes, shows over one provider: for each reader, the member session's rows
/// and none of another's.
/// </summary>
public abstract class ScopeViewContractTests : M3ContractTestBase
{
    private const string Observer = "scope.team";
    private static readonly PageRequest All = new(Size: PageRequest.MaxSize);
    private static readonly MessageWindow Everything = new MessageWindow.Time(null, null, NewestFirst: false);

    [Fact]
    public async Task OneScope_ShowsWhatItsObserverHoldsOfItsSessions_ToEveryConclusionReader()
    {
        var world = await WorldAsync();
        var view = await ReadAsync(world, ScopeSelection.One("team"));
        var conclusions = new ConclusionService(world.Store);

        view.ObserverName.ShouldBe(Observer);
        (await ContentsAsync(conclusions, world, view.Policy)).ShouldBe(["from both", "inside"]);
        (await conclusions.GetAsync(world.Workspace, view.Policy, world.Inside, Ct)).ShouldNotBeNull();
        (await conclusions.GetAsync(world.Workspace, view.Policy, world.Outside, Ct)).ShouldBeNull();
        (await conclusions.GetAsync(world.Workspace, view.Policy, world.Mine, Ct)).ShouldBeNull();
        (await conclusions.ListDerivedFromAsync(world.Workspace, view.Policy, Observer, "alice", [world.Inside], 10, Ct))
            .Select(c => c.Content).ShouldBe(["from both"]);
        var text = await new RepresentationBuilder(world.Store)
            .BuildAsync(world.Workspace, Observer, "alice", view.Policy, new RepresentationQuery(), Ct);
        text.ShouldContain("inside");
        text.ShouldNotContain("outside");
        text.ShouldNotContain("own");
    }

    [Fact]
    public async Task OneScope_ShowsOnlyItsSessionsMessages()
    {
        var world = await WorldAsync();
        var view = await ReadAsync(world, ScopeSelection.One("team"));

        (await MessagesAsync(world, view.Policy)).ShouldBe(["said inside"]);
        var search = new HybridSearchService(world.Store, Options.Create(new NachosOptions()));
        (await search.SearchAsync(
                new MessageSearchRequest(world.Workspace, view.Policy.MessageScope(Observer), null), "outside", 10, view.Policy, Ct))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task AScopeWithNoSessions_ShowsNothing()
    {
        var world = await WorldAsync();
        await world.Store.Scopes.GetOrCreateAsync(world.Workspace, "empty", null, Ct);

        foreach (var selection in new[] { ScopeSelection.One("empty"), new ScopeSelection(["empty"], IsList: true) })
        {
            var view = await ReadAsync(world, selection);
            (await ContentsAsync(new ConclusionService(world.Store), world, view.Policy)).ShouldBeEmpty();
            (await MessagesAsync(world, view.Policy)).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AList_KeepsTheObserver_AndShowsItsExplicitConclusionsOfTheMemberSessions()
    {
        var world = await WorldAsync();

        var view = await ReadAsync(world, new ScopeSelection(["team"], IsList: true));

        view.ObserverName.ShouldBeNull();
        view.Policy.IncludesPeerCard.ShouldBeFalse();
        var shown = await new ConclusionService(world.Store).ListAsync(world.Workspace, view.Policy, null, All, Ct);
        shown.Items.Select(c => c.Content).ShouldBe(["own"]);
    }

    [Fact]
    public async Task AScopeThatDoesNotExist_IsNotFound()
    {
        var world = await WorldAsync();

        await Should.ThrowAsync<NotFoundException>(() => ReadAsync(world, ScopeSelection.One("absent")));
    }

    [Fact]
    public async Task DuringARemoval_DerivedConclusionsAndTheCardAreHidden_AndTheRemovedSessionIsGone()
    {
        var world = await WorldAsync();
        var (store, workspace) = (world.Store, world.Workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [world.Other], Ct);
        await store.PeerCards.SetAsync(workspace, Observer, "alice", ["Prefers tea"], PeerCardAuthor.Api, Ct);
        var view = await ReadAsync(world, ScopeSelection.One("team"));
        var cards = new PeerContextService(store, new RepresentationBuilder(store));
        (await cards.GetCardAsync(workspace, Observer, "alice", view.Policy, Ct)).ShouldNotBeNull();

        await store.Scopes.RemoveSessionsAsync(workspace, "team", [world.Other], Ct);

        (await ContentsAsync(new ConclusionService(store), world, view.Policy)).ShouldBe(["inside"]);
        (await MessagesAsync(world, view.Policy)).ShouldBe(["said inside"]);
        (await cards.GetCardAsync(workspace, Observer, "alice", view.Policy, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task AReadOfEveryObserver_LeavesScopeCopiesOut_UnlessItNamesTheScopeObserver()
    {
        var world = await WorldAsync();
        var conclusions = new ConclusionService(world.Store);

        var unscoped = await ContentsAsync(conclusions, world, VisibilityPolicy.Unrestricted);
        var named = await conclusions.ListAsync(
            world.Workspace, VisibilityPolicy.Unrestricted,
            new FilterNode.Field(FilterColumns.ObserverId, FilterOp.Eq, System.Text.Json.Nodes.JsonValue.Create(Observer)), All, Ct);

        unscoped.ShouldBe(["own"]);
        named.Items.Select(c => c.Content).Order(StringComparer.Ordinal).ShouldBe(["from both", "inside", "outside"]);
    }

    [Theory]
    [InlineData("every branch names one", true)]
    [InlineData("one branch names none", false)]
    [InlineData("nested", true)]
    [InlineData("empty", false)]
    public async Task AnOr_NamesItsObserversOnlyWhenEveryBranchDoes(string shape, bool named)
    {
        var world = await WorldAsync();
        static FilterNode Field(string column, string value) =>
            new FilterNode.Field(column, FilterOp.Eq, System.Text.Json.Nodes.JsonValue.Create(value));
        var scope = Field(FilterColumns.ObserverId, Observer);
        var own = Field(FilterColumns.ObserverId, "alice");
        var observed = Field(FilterColumns.ObservedId, "alice");
        FilterNode filter = shape switch
        {
            "every branch names one" => new FilterNode.Or([scope, own]),
            "one branch names none" => new FilterNode.Or([own, observed]),
            "nested" => new FilterNode.Or([new FilterNode.And([observed, scope]), new FilterNode.Or([own])]),
            _ => new FilterNode.And([new FilterNode.Or([]), own]),
        };

        var listed = await new ConclusionService(world.Store).ListAsync(
            world.Workspace, VisibilityPolicy.Unrestricted, filter, All, Ct);

        listed.Items.Any(c => c.ObserverName == Observer).ShouldBe(named);
    }

    private sealed record World(
        IMemoryStore Store, string Workspace, string Member, string Other, string Mine, string Inside, string Outside);

    // alice speaks in two sessions; the scope holds one. Its observer holds a conclusion of each, and one derived from both.
    private async Task<World> WorldAsync()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var member = Unique("in");
        var other = Unique("out");
        foreach (var session in new[] { member, other })
        {
            await store.Sessions.GetOrCreateAsync(workspace, session, null, null, Members("alice"), Ct);
        }

        await store.Messages.AppendAsync(workspace, member, [Msg("alice", "said inside")], null, [DeriveIntent.Derive], Ct);
        await store.Messages.AppendAsync(workspace, other, [Msg("alice", "said outside")], null, [DeriveIntent.Derive], Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [member], Ct);
        var held = await store.Conclusions.InsertAsync(
            workspace,
            [Fact("alice", member, "own"), Fact(Observer, member, "inside"), Fact(Observer, other, "outside")],
            Ct);
        await store.Conclusions.InsertAsync(
            workspace,
            [new NewConclusion(Observer, "alice", null, ConclusionLevel.Deductive, "from both", null, [held[1].PublicId, held[2].PublicId], null)],
            Ct);
        return new(store, workspace, member, other, held[0].PublicId, held[1].PublicId, held[2].PublicId);
    }

    private static NewConclusion Fact(string observer, string session, string content) =>
        new(observer, "alice", session, ConclusionLevel.Explicit, content, null, [], null);

    private static Task<ScopedRead> ReadAsync(World world, ScopeSelection selection) =>
        ScopeViewResolver.ResolveAsync(world.Store, world.Workspace, selection, Ct);

    private static async Task<IReadOnlyList<string>> ContentsAsync(ConclusionService conclusions, World world, VisibilityPolicy policy) =>
        [.. (await conclusions.ListAsync(world.Workspace, policy, null, All, Ct)).Items.Select(c => c.Content).Order(StringComparer.Ordinal)];

    private static async Task<IReadOnlyList<string>> MessagesAsync(World world, VisibilityPolicy policy)
    {
        var search = new HybridSearchService(world.Store, Options.Create(new NachosOptions()));
        var found = await search.ListAsync(
            new MessageSearchRequest(world.Workspace, policy.MessageScope(Observer), null), Everything, 10, policy, Ct);
        return [.. found.Select(m => m.Content)];
    }
}
