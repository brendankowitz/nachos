using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary><see cref="IScopeStore"/> over one provider: scopes, their memberships, the work they queue and deletion.</summary>
public abstract class ScopeStoreContractTests : M3ContractTestBase
{
    [Fact]
    public async Task GetOrCreate_CreatesTheScopeAndItsInternalObserver_Once()
    {
        var (store, clock) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);

        var (created, isNew) = await store.Scopes.GetOrCreateAsync(workspace, "team", new() { ["a"] = 1 }, Ct);
        var (again, isNewAgain) = await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        isNew.ShouldBeTrue();
        isNewAgain.ShouldBeFalse();
        (created.Name, created.SessionCount, created.CreatedAt).ShouldBe(("team", 0L, clock.GetUtcNow()));
        again.Metadata.ToJsonString().ShouldBe("""{"a":1}""");
        (await store.Peers.GetAsync(workspace, "scope.team", Ct)).ShouldNotBeNull().IsInternal.ShouldBeTrue();
        (await store.Peers.ListAsync(workspace, PeerKind.Regular, null, new PageRequest(), Ct)).Total.ShouldBe(0);
    }

    [Fact]
    public async Task GetOrCreate_ReplacesMetadataOnlyWhenGiven()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", new() { ["a"] = 1 }, Ct);

        var (replaced, _) = await store.Scopes.GetOrCreateAsync(workspace, "team", new() { ["b"] = 2 }, Ct);

        replaced.Metadata.ToJsonString().ShouldBe("""{"b":2}""");
        (await store.Scopes.GetAsync(workspace, "team", Ct)).ShouldNotBeNull().Metadata.ToJsonString().ShouldBe("""{"b":2}""");
    }

    [Fact]
    public async Task GetOrCreate_InParallel_CreatesOne()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);

        var results = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct))));

        results.Count(result => result.Created).ShouldBe(1);
        (await store.Scopes.ListAsync(workspace, null, new PageRequest(), Ct)).Total.ShouldBe(1);
    }

    [Fact]
    public async Task Names_AreCaseSensitive_AndBounded_AndAnAbsentScopeIsNull()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var longest = new string('n', ScopeRecord.MaxNameLength);

        await store.Scopes.GetOrCreateAsync(workspace, longest, null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        (await store.Scopes.GetAsync(workspace, "Team", Ct)).ShouldBeNull();
        (await store.Scopes.GetAsync(workspace, longest, Ct)).ShouldNotBeNull();
        await Should.ThrowAsync<NachosValidationException>(() => store.Scopes.GetOrCreateAsync(workspace, longest + "n", null, Ct));
        await Should.ThrowAsync<NotFoundException>(() => store.Scopes.GetAsync(Unique("ws"), "team", Ct));
    }

    [Fact]
    public async Task GetOrCreate_OverARegularPeerOfTheObserversName_IsAConflict()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        await store.Peers.GetOrCreateAsync(workspace, "scope.team", null, null, Ct);

        await Should.ThrowAsync<ConflictException>(() => store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct));

        (await store.Scopes.GetAsync(workspace, "team", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task List_IsInCreationOrder_Paged_AndFiltered()
    {
        var (store, clock) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        foreach (var name in (string[])["c", "a", "b"])
        {
            await store.Scopes.GetOrCreateAsync(workspace, name, new() { ["name"] = name }, Ct);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var page = await store.Scopes.ListAsync(workspace, null, new PageRequest(Page: 1, Size: 2), Ct);
        var reversed = await store.Scopes.ListAsync(workspace, null, new PageRequest(Reverse: true), Ct);
        var filtered = await store.Scopes.ListAsync(
            workspace, FilterParser.Parse("""{"metadata":{"name":"a"}}""", ResourceKind.Peer), new PageRequest(), Ct);

        (page.Total, string.Join(',', page.Items.Select(scope => scope.Name))).ShouldBe((3L, "c,a"));
        string.Join(',', reversed.Items.Select(scope => scope.Name)).ShouldBe("b,a,c");
        filtered.Items.ShouldHaveSingleItem().Name.ShouldBe("a");
    }

    [Fact]
    public async Task Add_MakesMembers_AndQueuesOneBackfillForEachNewOne()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, first) = await NewSessionAsync(store);
        var second = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        await store.Scopes.AddSessionsAsync(workspace, "team", [first], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [second, first, second], Ct);

        (await MembersAsync(store, workspace)).ShouldBe([first, second], ignoreOrder: true);
        (await store.Scopes.GetAsync(workspace, "team", Ct))!.SessionCount.ShouldBe(2);
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldBe(
            new[] { first, second }.Order(StringComparer.Ordinal)
                .Select(name => new ScopeBackfillStatus(name, ScopeBackfillState.Pending, clock.GetUtcNow(), 0)));
        var queued = await QueuedAsync(store, WorkTaskType.ScopeBackfill);
        queued.Select(item => item.Session).ShouldBe([first, second], ignoreOrder: true);
        queued.ShouldAllBe(item => item.Scope == "team" && item.Generation == 1);
    }

    // What the client's retry of either call relies on.
    [Fact]
    public async Task RepeatingAnAddOrARemoval_QueuesNothingMore()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var session = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        (await QueuedAsync(store, WorkTaskType.ScopeBackfill)).Count.ShouldBe(1);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        (await QueuedAsync(store, WorkTaskType.ScopeRemoval)).Count.ShouldBe(1);
        (await MembersAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Members_AreListedByHowLongTheyHaveBeenOne()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, older) = await NewSessionAsync(store);
        clock.Advance(TimeSpan.FromSeconds(1));
        var newer = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [newer], Ct);
        clock.Advance(TimeSpan.FromSeconds(1));
        await store.Scopes.AddSessionsAsync(workspace, "team", [older], Ct);

        (await MembersAsync(store, workspace)).ShouldBe([newer, older]);
        var reversed = await store.Scopes.ListSessionsAsync(workspace, "team", new PageRequest(Reverse: true), Ct);
        reversed.Items.Select(session => session.Name).ShouldBe([older, newer]);

        // A session that joins again is the newest member.
        clock.Advance(TimeSpan.FromSeconds(1));
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [newer], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [newer], Ct);

        (await MembersAsync(store, workspace)).ShouldBe([older, newer]);
    }

    [Fact]
    public async Task FilterSessions_ListsAScopesSessionsOrThoseInNone_InCreationOrder()
    {
        var (store, clock) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var first = await AddSessionAsync(store, workspace);
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = await AddSessionAsync(store, workspace);
        clock.Advance(TimeSpan.FromSeconds(1));
        var third = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [third], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [first, second], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [second], Ct);

        var members = await store.Scopes.FilterSessionsAsync(workspace, "team", null, new PageRequest(), Ct);
        var none = await store.Scopes.FilterSessionsAsync(workspace, null, null, new PageRequest(), Ct);
        var reversed = await store.Scopes.FilterSessionsAsync(workspace, "team", null, new PageRequest(1, 1, Reverse: true), Ct);
        var filtered = await store.Scopes.FilterSessionsAsync(
            workspace, "team", FilterParser.Parse(new JsonObject { ["id"] = first }, ResourceKind.Session), new PageRequest(), Ct);

        members.Items.Select(session => session.Name).ShouldBe([first, third]);
        none.Items.Select(session => session.Name).ShouldBe([second]);
        (reversed.Items.Single().Name, reversed.Total).ShouldBe((third, 2L));
        filtered.Items.Select(session => session.Name).ShouldBe([first]);
        await Should.ThrowAsync<NotFoundException>(
            () => store.Scopes.FilterSessionsAsync(workspace, "absent", null, new PageRequest(), Ct));
    }

    [Fact]
    public async Task ScopeNames_AreTheCurrentMemberships_Ordinally()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var member = await AddSessionAsync(store, workspace);
        var outside = await AddSessionAsync(store, workspace);
        foreach (var scope in new[] { "b", "a", "B", "left" })
        {
            await store.Scopes.GetOrCreateAsync(workspace, scope, null, Ct);
            await store.Scopes.AddSessionsAsync(workspace, scope, [member], Ct);
        }

        await store.Scopes.RemoveSessionsAsync(workspace, "left", [member], Ct);

        var names = await store.Scopes.ListScopeNamesAsync(workspace, [member, member, outside, "absent"], Ct);

        names.Keys.ShouldBe([member]);
        names[member].ShouldBe(["B", "a", "b"]);
    }

    [Fact]
    public async Task MembersThatJoinedTogether_KeepOneOrderAcrossPages()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, first) = await NewSessionAsync(store);
        var second = await AddSessionAsync(store, workspace);
        var third = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [third, first, second], Ct);

        foreach (var reverse in new[] { false, true })
        {
            var listed = new List<string>();
            for (var page = 1; page <= 3; page++)
            {
                var one = await store.Scopes.ListSessionsAsync(workspace, "team", new PageRequest(page, 1, reverse), Ct);
                listed.Add(one.Items.ShouldHaveSingleItem().Name);
            }

            listed.ShouldBe(reverse ? [third, second, first] : [first, second, third]);
        }
    }

    [Fact]
    public async Task Add_WithAnUnknownSession_ChangesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        await Should.ThrowAsync<NotFoundException>(() => store.Scopes.AddSessionsAsync(workspace, "team", [session, "absent"], Ct));
        await Should.ThrowAsync<NotFoundException>(() => store.Scopes.AddSessionsAsync(workspace, "absent", [session], Ct));

        (await MembersAsync(store, workspace)).ShouldBeEmpty();
        (await QueuedAsync(store, WorkTaskType.ScopeBackfill)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Remove_EndsTheMembership_AndANewJoinIsTheNextGeneration()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session, other], Ct);

        (await MembersAsync(store, workspace)).ShouldBeEmpty();
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldBeEmpty();
        await Should.ThrowAsync<NotFoundException>(() => store.Scopes.RemoveSessionsAsync(workspace, "team", ["absent"], Ct));
        (await QueuedAsync(store, WorkTaskType.ScopeRemoval)).ShouldHaveSingleItem().ShouldBe(("team", session, 1));

        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        (await MembersAsync(store, workspace)).ShouldBe([session]);
        (await QueuedAsync(store, WorkTaskType.ScopeBackfill)).Select(item => item.Generation).ShouldBe([1, 2], ignoreOrder: true);
    }

    [Fact]
    public async Task AJoin_RecordsTheSessionsNextSeq_AndEachChangeCounts()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var other = await AddSessionAsync(store, workspace);
        await store.Messages.AppendAsync(workspace, session, [Msg("alice", "one"), Msg("alice", "two")], null, null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        await store.Scopes.AddSessionsAsync(workspace, "team", [session, other], Ct);
        (await ReadMembershipAsync(store, workspace, "team", session)).ShouldBe((3L, 1L, 0L));
        (await ReadMembershipAsync(store, workspace, "team", other)).ShouldBe((1L, 1L, 0L));

        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        (await ReadMembershipAsync(store, workspace, "team", session)).ShouldBe((3L, 1L, 0L));

        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        (await ReadMembershipAsync(store, workspace, "team", session)).ShouldBe((3L, 2L, 1L));

        await store.Messages.AppendAsync(workspace, session, [Msg("alice", "three")], null, null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        (await ReadMembershipAsync(store, workspace, "team", session)).ShouldBe((4L, 3L, 1L));
    }

    [Fact]
    public async Task AScopeWorkItem_BelongsToItsSession()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);

        foreach (var type in (WorkTaskType[])[WorkTaskType.ScopeBackfill, WorkTaskType.ScopeRemoval])
        {
            (await AcquireAsync(store, type)).ShouldNotBeNull().Items.ShouldHaveSingleItem().SessionName.ShouldBe(session);
        }
    }

    /// <summary>
    /// The membership's join <c>Seq</c>, and the scope's counts of membership changes and of removals: what no read of the
    /// store returns yet.
    /// </summary>
    protected abstract Task<(long JoinSeq, long Revision, long RemovalRevision)> ReadMembershipAsync(
        IMemoryStore store, string workspace, string scope, string session);

    /// <summary>
    /// A worker claims only the task types it has handlers for. One without a scope handler, this build's or an earlier
    /// one, never leases a scope item, so it cannot spend its attempts or dead-letter it.
    /// </summary>
    [Fact]
    public async Task AWorkerWithoutAScopeHandler_LeavesScopeItemsPending()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        var everyOtherType = Enum.GetValues<WorkTaskType>()
            .Except([WorkTaskType.ScopeBackfill, WorkTaskType.ScopeRemoval])
            .ToDictionary(type => type, _ => WorkBatchPolicy.Immediate);

        clock.Advance(TimeSpan.FromDays(30));
        (await store.WorkQueue.TryAcquireAsync("worker-1", everyOtherType, Lease, Ct)).ShouldBeNull();
        (await store.WorkQueue.GetBacklogAsync(everyOtherType, Ct)).EligibleUnits.ShouldBe(0);

        var status = await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct);
        status.Totals.ShouldBe(new QueueCounts(Pending: 2, InProgress: 0, Completed: 0, DeadLettered: 0));
        foreach (var type in (WorkTaskType[])[WorkTaskType.ScopeBackfill, WorkTaskType.ScopeRemoval])
        {
            (await AcquireAsync(store, type)).ShouldNotBeNull().Items.ShouldHaveSingleItem().Attempts.ShouldBe(1);
        }
    }

    [Fact]
    public async Task DeletingASession_EndsItsMembershipAtOnce_AndItsPurgeRemovesIt()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var kept = await AddSessionAsync(store, workspace);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, kept], Ct);

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        (await MembersAsync(store, workspace)).ShouldBe([kept]);
        (await store.Scopes.GetAsync(workspace, "team", Ct))!.SessionCount.ShouldBe(1);
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem().SessionName.ShouldBe(kept);
        var filtered = await store.Scopes.FilterSessionsAsync(workspace, "team", null, new PageRequest(1, 10, false), Ct);
        filtered.Items.ShouldHaveSingleItem().Name.ShouldBe(kept);
        (await store.Scopes.ListScopeNamesAsync(workspace, [session, kept], Ct)).Keys.ShouldBe([kept]);
        // A plain list still shows the session, with no scope, so it is one of those in none.
        var unscoped = await store.Scopes.FilterSessionsAsync(workspace, null, null, new PageRequest(1, 10, false), Ct);
        unscoped.Items.Select(s => s.Name).ShouldBe([session]);
        await Should.ThrowAsync<ConflictException>(() => store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct));
        await Should.ThrowAsync<ConflictException>(() => store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct));

        var lease = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        await RunDeletionAsync(store, lease, DeletionTarget.Session(workspace, session));

        (await MembersAsync(store, workspace)).ShouldBe([kept]);
        (await store.Sessions.GetAsync(workspace, session, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task DeletingAWorkspace_PurgesItsScopes()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        // The session is being deleted and not yet purged, so its membership row is the workspace purge's to remove.
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        await Should.ThrowAsync<ConflictException>(() => store.Scopes.GetOrCreateAsync(workspace, "other", null, Ct));
        // The session's job is claimed first and left unrun.
        (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var lease = (await AcquireAsync(store, WorkTaskType.Deletion, "worker-2")).ShouldNotBeNull();
        lease.WorkUnitKey.ShouldBe(WorkUnitKeys.Deletion(workspace, DeletionTargetKind.Workspace, workspace));
        await RunDeletionAsync(store, lease, DeletionTarget.Workspace(workspace));

        await Should.ThrowAsync<NotFoundException>(() => store.Scopes.GetAsync(workspace, "team", Ct));
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        (await store.Scopes.GetAsync(workspace, "team", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Append_NamesTheObserverOfEachScopeThatHoldsTheSession()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        foreach (var scope in new[] { "b", "a", "left", "other" })
        {
            await store.Scopes.GetOrCreateAsync(workspace, scope, null, Ct);
        }

        foreach (var scope in new[] { "b", "a", "left" })
        {
            await store.Scopes.AddSessionsAsync(workspace, scope, [session], Ct);
        }

        await store.Scopes.RemoveSessionsAsync(workspace, "left", [session], Ct);

        await AppendAsync(store, workspace, session, "alice");

        (await SnapshotsAsync(store)).ShouldHaveSingleItem().ShouldBe(["alice", "scope.a", "scope.b"]);
    }

    [Fact]
    public async Task Append_ByASenderWhoIsNotObserved_QueuesNothingForAScope()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(
            workspace, session, new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveMe: false) }, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        await AppendAsync(store, workspace, session, "alice");

        (await SnapshotsAsync(store)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAppendBeforeTheAdd_DoesNotNameTheScope_AndOneAfterItDoes()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);

        await AppendAsync(store, workspace, session, "alice");
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await AppendAsync(store, workspace, session, "alice");

        var snapshots = await SnapshotsAsync(store);
        snapshots.Count.ShouldBe(2);
        snapshots[0].ShouldBe(["alice"]);
        snapshots[1].ShouldBe(["alice", "scope.team"]);
    }

    [Fact]
    public async Task AppendsRacingAnAdd_NameTheScopeFromOneSeqOn()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        for (var round = 0; round < 5; round++)
        {
            var session = await AddSessionAsync(store, workspace);
            await AppendAsync(store, workspace, session, "alice");

            var appends = Enumerable.Range(0, 6).Select(_ => (Task)Task.Run(() => AppendAsync(store, workspace, session, "alice"))).ToList();
            appends.Add(Task.Run(() => store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct)));
            await Task.WhenAll(appends);
            await AppendAsync(store, workspace, session, "alice");

            var named = (await SnapshotsAsync(store)).Select(observers => observers.Contains("scope.team")).ToList();
            named.Count.ShouldBe(8);
            named[0].ShouldBeFalse();
            named[^1].ShouldBeTrue();
            named.ShouldBe(named.Order());
        }
    }

    [Fact]
    public async Task ASessionIsInAtMostTheCapOfScopes_AndARefusedAddChangesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, full) = await NewSessionAsync(store);
        var free = await AddSessionAsync(store, workspace);
        var scopes = Enumerable.Range(0, ScopeRecord.MaxScopesPerSession + 1).Select(i => $"s{i:D3}").ToList();
        foreach (var scope in scopes)
        {
            await store.Scopes.GetOrCreateAsync(workspace, scope, null, Ct);
        }

        foreach (var scope in scopes[..^1])
        {
            await store.Scopes.AddSessionsAsync(workspace, scope, [full], Ct);
        }

        await Should.ThrowAsync<NachosValidationException>(
            () => store.Scopes.AddSessionsAsync(workspace, scopes[^1], [free, full], Ct));
        (await store.Scopes.GetAsync(workspace, scopes[^1], Ct))!.SessionCount.ShouldBe(0);

        // A current member stays one, and a membership that ends makes room.
        await store.Scopes.AddSessionsAsync(workspace, scopes[0], [full], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, scopes[0], [full], Ct);
        await store.Scopes.AddSessionsAsync(workspace, scopes[^1], [free, full], Ct);
        (await store.Scopes.GetAsync(workspace, scopes[^1], Ct))!.SessionCount.ShouldBe(2);
    }

    [Fact]
    public async Task OfTwoParallelAddsForASessionsLastPlace_OneWins()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var scopes = Enumerable.Range(0, ScopeRecord.MaxScopesPerSession + 1).Select(i => $"s{i:D3}").ToList();
        foreach (var scope in scopes)
        {
            await store.Scopes.GetOrCreateAsync(workspace, scope, null, Ct);
        }

        foreach (var scope in scopes[..^2])
        {
            await store.Scopes.AddSessionsAsync(workspace, scope, [session], Ct);
        }

        var adds = scopes[^2..]
            .Select(scope => Task.Run(() => store.Scopes.AddSessionsAsync(workspace, scope, [session], Ct), Ct))
            .ToList();
        await Should.ThrowAsync<NachosValidationException>(() => Task.WhenAll(adds));

        adds.Count(add => add.IsCompletedSuccessfully).ShouldBe(1);
        var held = await store.Scopes.ListScopeNamesAsync(workspace, [session], Ct);
        held[session].Count.ShouldBe(ScopeRecord.MaxScopesPerSession);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_WritesToAScopeOnlyWhileItHoldsTheSession(bool joinsAgain)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await AppendAsync(store, workspace, session, "alice");
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();

        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        if (joinsAgain)
        {
            await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        }

        await store.Conclusions.CommitDerivationAsync(
            lease,
            new DerivationChanges(
                workspace,
                [Fact("alice", session, "own"), Fact("scope.team", session, "scoped")],
                [],
                []),
            Ct);

        (await ContentsAsync(store, workspace)).ShouldBe(joinsAgain ? ["own", "scoped"] : ["own"], ignoreOrder: true);
        (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct)).Totals.InProgress.ShouldBe(0);
    }

    [Fact]
    public async Task Commit_AfterARemoval_LeavesTheScopesConclusionsAsTheyWere()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await AppendAsync(store, workspace, session, "alice");
        var existing = await store.Conclusions.InsertAsync(
            workspace, [Fact("scope.team", session, "first"), Fact("scope.team", session, "second")], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);

        await store.Conclusions.CommitDerivationAsync(
            lease,
            new DerivationChanges(
                workspace,
                [],
                [existing[0].PublicId],
                [new ConclusionReplacement(existing[1].PublicId, "rewritten", null)],
                new Dictionary<string, IReadOnlyList<string>> { [existing[0].PublicId] = ["m1"] }),
            Ct);

        var after = (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Items;
        after.Select(c => (c.Content, c.TimesDerived)).ShouldBe([("first", 1), ("second", 1)], ignoreOrder: true);
        after.ShouldAllBe(c => !c.InternalMetadata.ContainsKey("source_message_ids"));
        (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct)).Totals.InProgress.ShouldBe(0);
    }

    private static NewConclusion Fact(string observer, string session, string content) =>
        new(observer, "alice", session, ConclusionLevel.Explicit, content, null, [], new JsonObject());

    private static async Task<IReadOnlyList<string>> ContentsAsync(IMemoryStore store, string workspace) =>
        [.. (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Items.Select(c => c.Content)];

    private static Task<IReadOnlyList<MessageRecord>> AppendAsync(IMemoryStore store, string workspace, string session, string peer) =>
        store.Messages.AppendAsync(workspace, session, [Msg(peer, "hello")], null, [DeriveIntent.Derive], Ct);

    // The observers each queued message was given, in message order; the items stay leased.
    private static async Task<List<IReadOnlyList<string>>> SnapshotsAsync(IMemoryStore store)
    {
        var items = new List<WorkItemRecord>();
        while (await AcquireAsync(store, WorkTaskType.Representation) is { } lease)
        {
            items.AddRange(lease.Items);
            await store.WorkQueue.CompleteAsync(lease, Ct);
        }

        return [.. items.OrderBy(item => item.Id).Select(item => RepresentationPayload.Read(item.Payload).Observers)];
    }

    private static async Task<string> AddSessionAsync(IMemoryStore store, string workspace)
    {
        var name = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, name, null, null, null, Ct);
        return name;
    }

    private static async Task<IReadOnlyList<string>> MembersAsync(IMemoryStore store, string workspace) =>
        [.. (await store.Scopes.ListSessionsAsync(workspace, "team", new PageRequest(), Ct)).Items.Select(session => session.Name)];

    // Claims every queued item of one type, leaving none behind for the next call to see again.
    private static async Task<List<(string Scope, string Session, int Generation)>> QueuedAsync(IMemoryStore store, WorkTaskType type)
    {
        var queued = new List<(string, string, int)>();
        while (await AcquireAsync(store, type) is { } lease)
        {
            queued.AddRange(lease.Items.Select(item => (
                item.Payload[ScopePayload.ScopeKey]!.GetValue<string>(),
                item.Payload[ScopePayload.SessionKey]!.GetValue<string>(),
                item.Payload[ScopePayload.GenerationKey]!.GetValue<int>())));
            await store.WorkQueue.CompleteAsync(lease, Ct);
        }

        return queued;
    }

    private static async Task RunDeletionAsync(IMemoryStore store, WorkLease lease, DeletionTarget target)
    {
        await store.Deletion.CancelOtherWorkAsync(lease, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(lease, target, 2, Ct))
        {
        }

        await store.Deletion.RemoveAsync(lease, target, Ct);
    }
}
