using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// Behavioural contract of <see cref="IDreamStore"/> (spec §10.4; plan D5, D7, D20 to D23, D27, D29, D33 to D35). A
/// provider's test project derives from this class, supplies the store and reads its stored dream items.
/// </summary>
/// <remarks>
/// Peers: alice observes others in the session, bob does not; dreams are of the pair (alice, bob). Explicit conclusions
/// reach the dream counters only through a deriver commit (D20), so the arrangement derives them through the queue.
/// </remarks>
public abstract class DreamStoreContractTests : M3ContractTestBase
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private const string ResourceDeleted = "resource_deleted";
    private const string NewActivity = "cancelled_new_activity";
    private const string NotDue = "cancelled_not_due";

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>Two new explicit conclusions, an hour idle, eight hours between dreams.</summary>
    private static readonly DreamGateThresholds Gates = new(2, Hour, TimeSpan.FromHours(8));

    /// <summary>Every dream item the store holds, read from its storage (D23); production code never reads them this way.</summary>
    protected abstract Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store);

    // ---------------------------------------------------------------- schedule and admission

    [Fact]
    public async Task ScheduleInsertsOneDueItem()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);

        (await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct)).ShouldBe(DreamScheduleResult.Scheduled);

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start));
        var lease = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        lease.WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.Omni, workspace, Alice, Bob));
        var claimed = lease.Items.ShouldHaveSingleItem();
        claimed.TaskType.ShouldBe(WorkTaskType.Dream);
        claimed.TokenCount.ShouldBe(1);
        claimed.SessionName.ShouldBeNull();
    }

    [Fact]
    public async Task ScheduleForMissingWorkspaceThrowsNotFound()
    {
        var (store, _) = await NewStoreAsync();

        await Should.ThrowAsync<NotFoundException>(() => store.Dreams.ScheduleAsync(Omni(Unique("ws")), Start, Ct));
    }

    [Fact]
    public async Task ScheduleForMissingSessionThrowsNotFound()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);

        await Should.ThrowAsync<NotFoundException>(
            () => store.Dreams.ScheduleAsync(Omni(workspace, session: Unique("sess")), Start, Ct));
        (await ItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScheduleForMissingPeerThrowsNotFound()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var stranger = Unique("peer");

        await Should.ThrowAsync<NotFoundException>(() => store.Dreams.ScheduleAsync(
            new DreamRequest(workspace, DreamType.Omni, stranger, Bob, false, null, DreamTrigger.Manual), Start, Ct));
        await Should.ThrowAsync<NotFoundException>(() => store.Dreams.ScheduleAsync(
            new DreamRequest(workspace, DreamType.Omni, Alice, stranger, false, null, DreamTrigger.Manual), Start, Ct));
        (await ItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScheduleForDeletingWorkspaceConflicts()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        await ShouldConflictAsync(() => store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct), "workspace is being deleted");
        await ShouldConflictAsync(
            () => store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct), "workspace is being deleted");
        (await ItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScheduleForDeletingSessionConflicts()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await ShouldConflictAsync(
            () => store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct), "session is being deleted");

        (await ItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScheduleUnderSessionScopeSetsSessionId()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);

        (await store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct)).ShouldBe(DreamScheduleResult.Scheduled);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().SessionName.ShouldBe(session);
        (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull().Items.ShouldHaveSingleItem().SessionName.ShouldBe(session);
    }

    [Fact]
    public async Task ScheduleWithoutSessionLeavesSessionNull()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);

        await store.Dreams.ScheduleAsync(Refresh(workspace, rebuild: true), Start, Ct);

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.SessionName.ShouldBeNull();
        item.Rebuild.ShouldBeTrue();
    }

    [Fact]
    public async Task ConcurrentIdenticalSchedulesInsertOneItem()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct))));

        results.Count(r => r == DreamScheduleResult.Scheduled).ShouldBe(1);
        results.Count(r => r == DreamScheduleResult.NoOp).ShouldBe(7);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().Trigger.ShouldBe(DreamTrigger.Idle);
    }

    // ---------------------------------------------------------------- dedupe and promotion (D5, D29)

    [Fact]
    public async Task IdleIsNoOpWhenAnyOpenItemExists()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);

        (await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct)).ShouldBe(DreamScheduleResult.NoOp);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct)).ShouldBe(DreamScheduleResult.NoOp);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        (await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct)).ShouldBe(DreamScheduleResult.NoOp);

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.Trigger.ShouldBe(DreamTrigger.Manual);
        item.Started.ShouldBeTrue();
    }

    [Fact]
    public async Task ManualPromotesPendingIdleItem()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start.AddMinutes(10), Ct);

        (await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct)).ShouldBe(DreamScheduleResult.Promoted);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start));
    }

    [Fact]
    public async Task ManualOntoLeasedUnstartedItemPromotes()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
        var lease = await LeaseDreamAsync(store);

        (await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct)).ShouldBe(DreamScheduleResult.Promoted);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start));

        // No conclusion exists, so every idle gate fails; the promoted request begins regardless.
        var begun = await store.Dreams.BeginAsync(lease, Gates, Ct);
        begun.Ended.ShouldBeNull();
        begun.Request.ShouldBe(Omni(workspace));
    }

    [Theory]
    [InlineData(DreamType.Omni)]
    [InlineData(DreamType.CardRefresh)]
    public async Task ManualOntoStartedItemIsNoOpForBothTypes(DreamType type)
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(type == DreamType.Omni ? Omni(workspace) : Refresh(workspace), Start, Ct);
        await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));

        var again = type == DreamType.Omni ? Omni(workspace) : Refresh(workspace, rebuild: true);
        (await store.Dreams.ScheduleAsync(again, clock.GetUtcNow(), Ct)).ShouldBe(DreamScheduleResult.NoOp);

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.Started.ShouldBeTrue();
        item.Rebuild.ShouldBeFalse();
        item.AvailableAt.ShouldBe(Start);
    }

    [Fact]
    public async Task PromotedItemSurvivesIdleBegin()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);

        var begun = await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);

        begun.Ended.ShouldBeNull();
        begun.Request.ShouldBe(Omni(workspace));
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.Started.ShouldBeTrue();
        item.State.ShouldBe(DreamItemState.Open);
    }

    [Fact]
    public async Task PromotionKeepsEarlierAvailableAt()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
        clock.Advance(TimeSpan.FromMinutes(10));

        (await store.Dreams.ScheduleAsync(Omni(workspace), clock.GetUtcNow(), Ct)).ShouldBe(DreamScheduleResult.Promoted);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start));
    }

    [Fact]
    public async Task DeletionIsNoOpWhenUnstartedItemExists()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace, rebuild: true), Start, Ct);

        (await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start + DreamDefaults.DeletionRefreshDelay, Ct))
            .ShouldBe(DreamScheduleResult.NoOp);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Pending(DreamType.CardRefresh, workspace, DreamTrigger.Manual, Start, rebuild: true));
    }

    [Fact]
    public async Task DeletionBehindStartedItemInsertsDelayedPending()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);
        var due = Start + DreamDefaults.DeletionRefreshDelay;

        (await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), due, Ct)).ShouldBe(DreamScheduleResult.Scheduled);
        (await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), due, Ct)).ShouldBe(DreamScheduleResult.NoOp);

        var items = await ItemsAsync(store, workspace);
        items.Count.ShouldBe(2);
        items[0].Started.ShouldBeTrue();
        items[1].ShouldBe(Pending(DreamType.CardRefresh, workspace, DreamTrigger.Deletion, due));
    }

    /// <summary>
    /// A manual request onto a started refresh with a delayed deletion successor promotes the successor (D5): manual, widened
    /// to the request's rebuild and made due now; the started item is untouched.
    /// </summary>
    [Fact]
    public async Task ManualOntoStartedWithDeletionSuccessorPromotesSuccessor()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start + DreamDefaults.DeletionRefreshDelay, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        var now = clock.GetUtcNow();

        (await store.Dreams.ScheduleAsync(Refresh(workspace, rebuild: true), now, Ct)).ShouldBe(DreamScheduleResult.Promoted);

        var items = await ItemsAsync(store, workspace);
        items.Count.ShouldBe(2);
        items[0].Started.ShouldBeTrue();
        items[0].Rebuild.ShouldBeFalse();
        items[0].AvailableAt.ShouldBe(Start);
        items[1].ShouldBe(Pending(DreamType.CardRefresh, workspace, DreamTrigger.Manual, now, rebuild: true));
    }

    [Fact]
    public async Task BeginStillReportsADeletionAfterAManualPromotion()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var (plain, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace), clock.GetUtcNow(), Ct);
        await store.Dreams.ScheduleAsync(Refresh(plain), Start, Ct);

        var begun = new[]
        {
            await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct),
            await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct),
        };

        begun.Single(b => b.Request.WorkspaceName == workspace).Request.Trigger.ShouldBe(DreamTrigger.Manual);
        begun.Single(b => b.Request.WorkspaceName == workspace).Snapshot.ShouldNotBeNull().CoversDeletion.ShouldBeTrue();
        begun.Single(b => b.Request.WorkspaceName == plain).Snapshot.ShouldNotBeNull().CoversDeletion.ShouldBeFalse();
    }

    [Fact]
    public async Task DeletionSuccessorIsNeverIdleCancelled()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var first = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(first, Gates, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start + DreamDefaults.DeletionRefreshDelay, Ct);
        await store.Dreams.CommitAsync(first, Refresh(workspace), Finish(), Ct);
        clock.Advance(DreamDefaults.DeletionRefreshDelay);

        var begun = await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Unreachable, Ct);

        begun.Ended.ShouldBeNull();
        begun.Request.ShouldBe(Refresh(workspace, DreamTrigger.Deletion));
        (await ItemsAsync(store, workspace))[1].Started.ShouldBeTrue();
    }

    [Fact]
    public async Task SessionScopePromotionRules()
    {
        var (store, _) = await NewStoreAsync();
        var later = Start.AddMinutes(10);

        // An unscoped manual request clears the scope.
        var (workspace, first, _) = await ArrangeTwoSessionsAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, session: first), later, Ct);
        (await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct)).ShouldBe(DreamScheduleResult.Promoted);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start));

        // A scoped request onto an unscoped item changes nothing at all.
        (workspace, first, _) = await ArrangeTwoSessionsAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), later, Ct);
        (await store.Dreams.ScheduleAsync(Omni(workspace, session: first), Start, Ct)).ShouldBe(DreamScheduleResult.NoOp);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Idle, later));

        // A different session clears the scope.
        (workspace, first, var second) = await ArrangeTwoSessionsAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, session: first), later, Ct);
        (await store.Dreams.ScheduleAsync(Omni(workspace, session: second), Start, Ct)).ShouldBe(DreamScheduleResult.Promoted);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start));

        // The same session keeps it.
        (workspace, first, _) = await ArrangeTwoSessionsAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, session: first), later, Ct);
        (await store.Dreams.ScheduleAsync(Omni(workspace, session: first), Start, Ct)).ShouldBe(DreamScheduleResult.Promoted);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Pending(DreamType.Omni, workspace, DreamTrigger.Manual, Start, first));

        // A scoped rebuild onto an unscoped deletion refresh is a full no-op too.
        (workspace, first, _) = await ArrangeTwoSessionsAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), later, Ct);
        (await store.Dreams.ScheduleAsync(Refresh(workspace, rebuild: true, session: first), Start, Ct))
            .ShouldBe(DreamScheduleResult.NoOp);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Pending(DreamType.CardRefresh, workspace, DreamTrigger.Deletion, later));
    }

    [Fact]
    public async Task DreamLeaseClaimsExactlyOneItem()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var first = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(first, Gates, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start + DreamDefaults.DeletionRefreshDelay, Ct);
        clock.Advance(DreamDefaults.DeletionRefreshDelay);
        await store.WorkQueue.ReleaseAsync(first, TimeSpan.Zero, Ct);

        var lease = await LeaseDreamAsync(store);

        lease.Items.ShouldHaveSingleItem();
        (await ItemsAsync(store, workspace)).Count(item => item.State == DreamItemState.Open && item.AvailableAt <= clock.GetUtcNow())
            .ShouldBe(2);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Request.ShouldBe(Refresh(workspace));
    }

    // ---------------------------------------------------------------- candidates (S1, D20, D33, D34)

    [Fact]
    public async Task ListCandidatesFiltersByCountAndPagesById()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session), Told("c", session));
        var first = clock.GetUtcNow();
        clock.Advance(Hour);
        await DeriveAsync(store, workspace, session, Told("d", session, Bob, Bob));
        clock.Advance(Hour);
        await DeriveAsync(store, workspace, session, Told("e", session, Alice, Alice), Told("f", session, Alice, Alice));
        var third = clock.GetUtcNow();

        var pages = await CandidatePagesAsync(store, minNewExplicit: 2, limit: 1);

        pages.ShouldAllBe(page => page.Items.Count <= 1);
        var all = pages.SelectMany(page => page.Items).ToList();
        all.ShouldAllBe(candidate => candidate.NewExplicitCount >= 2);
        all.Where(candidate => candidate.WorkspaceName == workspace).ToList().ShouldBe(
        [
            new DreamCandidate(workspace, Alice, Bob, 3, first, null, null, false),
            new DreamCandidate(workspace, Alice, Alice, 2, third, null, null, false),
        ]);
        pages.Where(page => page.NextAfter is not null).Select(page => page.NextAfter!.Value).ShouldBeInOrder(SortDirection.Ascending);
    }

    [Fact]
    public async Task PendingDerivationIsScopedToObservedSenderAndObserverSnapshot()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members("carol"), Ct);
        await DeriveAsync(
            store,
            workspace,
            session,
            Told("ab", session),
            Told("bb", session, Bob, Bob),
            Told("aa", session, Alice, Alice),
            Told("ba", session, Bob, Alice),
            Told("cb", session, "carol", Bob));

        // A message from bob is observed by bob (the sender) and alice (observing others), but not by carol.
        await AppendFromBobAsync(store, workspace, session);
        (await PendingByPairAsync(store, workspace)).ShouldBe(Blocking(true), "pending");

        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        (await PendingByPairAsync(store, workspace)).ShouldBe(Blocking(true), "leased");

        await store.WorkQueue.FailAsync(lease, "boom", TimeSpan.FromMinutes(1), 5, Ct);
        (await PendingByPairAsync(store, workspace)).ShouldBe(Blocking(true), "retrying");

        clock.Advance(TimeSpan.FromMinutes(1));
        lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.WorkQueue.FailAsync(lease, "boom", TimeSpan.Zero, 1, Ct);
        (await PendingByPairAsync(store, workspace)).ShouldBe(Blocking(false), "dead-lettered");

        await AppendFromBobAsync(store, workspace, session);
        lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.WorkQueue.CompleteAsync(lease, Ct);
        (await PendingByPairAsync(store, workspace)).ShouldBe(Blocking(false), "succeeded");

        // Keyed in ordinal order: candidate order within one pass is the collections' creation order, which the batch leaves open.
        static SortedDictionary<string, bool> Blocking(bool pending) => new(StringComparer.Ordinal)
        {
            ["alice/bob"] = pending,
            ["bob/bob"] = pending,
            ["alice/alice"] = false,
            ["bob/alice"] = false,
            ["carol/bob"] = false,
        };
    }

    [Fact]
    public async Task UnderivedActivityDoesNotAdvanceLastActivityAt()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session));
        var derivedAt = clock.GetUtcNow();
        clock.Advance(Hour);

        await store.Messages.AppendAsync(workspace, session, [new NewMessage(Bob, "chatter", 5, null, null)], null, [DeriveIntent.Skip], Ct);
        await store.Conclusions.InsertAsync(workspace, [Told("api", session)], Ct);
        await AppendFromBobAsync(store, workspace, session);

        (await CandidatesAsync(store, workspace, 1)).ShouldHaveSingleItem()
            .ShouldBe(new DreamCandidate(workspace, Alice, Bob, 1, derivedAt, null, null, true));
    }

    [Fact]
    public async Task NullTimestampsAreInsertOnly()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await store.Conclusions.InsertAsync(workspace, [Told("api", session)], Ct);
        var created = (await store.Conclusions.GetCollectionAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull();
        created.LastActivityAt.ShouldBeNull();
        created.LastDreamAt.ShouldBeNull();

        clock.Advance(Hour);
        await DeriveAsync(store, workspace, session, Told("a", session));
        await store.Dreams.ScheduleAsync(Omni(workspace), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(lease, Gates, Ct);
        await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(), Ct);
        var dreamedAt = clock.GetUtcNow();
        clock.Advance(Hour);
        await store.Conclusions.InsertAsync(workspace, [Told("api again", session)], Ct);
        await DeriveAsync(store, workspace, session, Told("b", session));

        var collection = (await store.Conclusions.GetCollectionAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull();
        collection.LastActivityAt.ShouldBe(clock.GetUtcNow());
        collection.LastDreamAt.ShouldBe(dreamedAt);
        collection.NewExplicitCount.ShouldBe(1);
    }

    // ---------------------------------------------------------------- queue status (D35)

    [Fact]
    public async Task QueueStatusCountsDelayedDreamItemAsPendingOnBothProviders()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);

        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start + DreamDefaults.DeletionRefreshDelay, Ct);

        (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct)).Totals.ShouldBe(new QueueCounts(1, 0, 0, 0));
    }

    [Fact]
    public async Task DreamItemsAppearOnlyInUnfilteredAndSessionFilteredStatus()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session, other) = await ArrangeTwoSessionsAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);

        (await TotalsAsync(null, null, null)).ShouldBe(new QueueCounts(2, 0, 0, 0));
        (await TotalsAsync(null, null, session)).ShouldBe(new QueueCounts(1, 0, 0, 0));
        (await TotalsAsync(null, null, other)).ShouldBe(QueueCounts.Empty);
        (await TotalsAsync(Alice, null, null)).ShouldBe(QueueCounts.Empty);
        (await TotalsAsync(null, Bob, null)).ShouldBe(QueueCounts.Empty);

        async Task<QueueCounts> TotalsAsync(string? observer, string? sender, string? sessionName) =>
            (await store.WorkQueue.GetStatusAsync(workspace, observer, sender, sessionName, Ct)).Totals;
    }

    // ---------------------------------------------------------------- begin (D21, D22, D33, D34)

    [Fact]
    public async Task BeginCancelsIdleItemWhenActivityAdvanced()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await DeriveAsync(store, workspace, session, Told("c", session));
        clock.Advance(2 * Hour);

        var begun = await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);

        begun.Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Idle, NewActivity) with { AvailableAt = Start + 2 * Hour });
        (await CollectionAsync(store, workspace)).NewExplicitCount.ShouldBe(3);
    }

    [Fact]
    public async Task BeginCancelsIdleItemWhileDerivationPending()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        await AppendFromBobAsync(store, workspace, session);

        var begun = await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);

        begun.Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Idle, NewActivity) with { AvailableAt = Start + 2 * Hour });
    }

    [Fact]
    public async Task BeginCancelsNotDueWhenOnlyCountOrIntervalGateFails()
    {
        var (store, clock) = await NewStoreAsync();

        // Only the count fails.
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session));
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Idle, NotDue) with { AvailableAt = Start + 2 * Hour });

        // The count fails and a derivation is pending: the activity gate names the outcome.
        (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session));
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        await AppendFromBobAsync(store, workspace, session);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Idle, NewActivity) with { AvailableAt = Start + 4 * Hour });
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("count", NotDue)]
    [InlineData("idle", NewActivity)]
    [InlineData("interval", NotDue)]
    [InlineData("pending", NewActivity)]
    public async Task BeginRechecksEveryGateForAnUnstartedIdleItem(string failing, string? error)
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        if (failing == "interval")
        {
            await DreamOnceAsync(store, workspace);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        await DeriveAsync(store, workspace, session, [.. Enumerable.Range(0, failing == "count" ? 1 : 2).Select(i => Told($"f{i}", session))]);
        clock.Advance(failing == "idle" ? TimeSpan.FromMinutes(30) : 2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        if (failing == "pending")
        {
            await AppendFromBobAsync(store, workspace, session);
        }

        var begun = await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);

        var item = (await ItemsAsync(store, workspace))[^1];
        if (error is null)
        {
            begun.Ended.ShouldBeNull();
            begun.Request.ShouldBe(Omni(workspace, DreamTrigger.Idle));
            item.Started.ShouldBeTrue();
            item.State.ShouldBe(DreamItemState.Open);
        }
        else
        {
            begun.Ended.ShouldBe(DreamOutcome.Cancelled);
            item.ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Idle, error) with { AvailableAt = item.AvailableAt });
        }
    }

    [Fact]
    public async Task BeginNeverCancelsManualOrDeletionItem()
    {
        var (store, _) = await NewStoreAsync();
        var (manual, _) = await ArrangeAsync(store);
        var (deletion, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(manual), Start, Ct);
        await store.Dreams.ScheduleAsync(Refresh(deletion, DreamTrigger.Deletion), Start, Ct);

        var first = await store.Dreams.BeginAsync(await LeaseDreamAsync(store, "worker-1"), Unreachable, Ct);
        var second = await store.Dreams.BeginAsync(await LeaseDreamAsync(store, "worker-2"), Unreachable, Ct);

        first.Ended.ShouldBeNull();
        second.Ended.ShouldBeNull();
        new[] { first.Request, second.Request }.ShouldBe([Omni(manual), Refresh(deletion, DreamTrigger.Deletion)], ignoreOrder: true);
        (await ItemsAsync(store, manual)).ShouldHaveSingleItem().Started.ShouldBeTrue();
        (await ItemsAsync(store, deletion)).ShouldHaveSingleItem().Started.ShouldBeTrue();
    }

    [Fact]
    public async Task BeginOfStartedItemSkipsRecheck()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        var first = await store.Dreams.BeginAsync(lease, Gates, Ct);
        first.Ended.ShouldBeNull();
        await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);
        await DeriveAsync(store, workspace, session, Told("c", session));

        var again = await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct);

        again.Ended.ShouldBeNull();
        again.Request.ShouldBe(Omni(workspace, DreamTrigger.Idle));
        again.Snapshot.ShouldNotBeNull().NewExplicitCount.ShouldBe(2);
    }

    [Fact]
    public async Task BeginPersistsSnapshotOnFirstStartOnly()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        await store.Dreams.ScheduleAsync(Omni(workspace), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        Describe((await store.Dreams.BeginAsync(lease, Gates, Ct)).Snapshot).ShouldBe("count=2 lastDream= card=none phases=[] reasons=[]");
        await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);
        await DeriveAsync(store, workspace, session, Told("c", session));
        (await CollectionAsync(store, workspace)).NewExplicitCount.ShouldBe(3);

        lease = await LeaseDreamAsync(store);
        Describe((await store.Dreams.BeginAsync(lease, Gates, Ct)).Snapshot).ShouldBe("count=2 lastDream= card=none phases=[] reasons=[]");
    }

    [Fact]
    public async Task BeginSnapshotCarriesLiveCard()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var before = await SetCardAsync(store, workspace, "likes tea");
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        Describe((await store.Dreams.BeginAsync(lease, Gates, Ct)).Snapshot.ShouldNotBeNull().Card).ShouldBe(Describe(before));
        await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        var after = await SetCardAsync(store, workspace, "likes coffee");

        var snapshot = (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Snapshot.ShouldNotBeNull();

        Describe(snapshot.Card).ShouldBe(Describe(after));
        snapshot.Card!.Entries.ShouldBe(["likes coffee"]);
    }

    [Fact]
    public async Task BeginWithLostLeaseThrows()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);
        var lost = await LeaseDreamAsync(store);
        clock.Advance(Lease + TimeSpan.FromSeconds(1));
        await LeaseDreamAsync(store, "worker-2");

        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.BeginAsync(lost, Gates, Ct));

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().Started.ShouldBeFalse();
    }

    [Fact]
    public async Task CancelWithLostLeaseWritesNothing()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lost = await BegunOmniAsync(store, workspace);
        clock.Advance(Lease + TimeSpan.FromSeconds(1));
        var held = await LeaseDreamAsync(store, "worker-2");
        (await store.Dreams.BeginAsync(held, Gates, Ct)).Ended.ShouldBeNull();

        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.CancelAsync(lost, DreamCancelReason.Disabled, Ct));

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(item => item.State.ShouldBe(DreamItemState.Open), item => item.Error.ShouldBeNull());
        // The new holder's lease is untouched: its own cancel still goes through.
        (await store.Dreams.CancelAsync(held, DreamCancelReason.Disabled, Ct)).ShouldBe(DreamOutcome.Cancelled);
    }

    [Fact]
    public async Task BeginRejectsALeaseWithoutExactlyOneDreamItem()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await AppendFromBobAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();

        await Should.ThrowAsync<ArgumentException>(() => store.Dreams.BeginAsync(derivation, Gates, Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.Dreams.CommitAsync(derivation, Omni(workspace), Finish(), Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.Dreams.CancelAsync(derivation, DreamCancelReason.Disabled, Ct));
    }

    [Fact]
    public async Task BeginOfItemPurgedUnderHeldLeaseThrowsLeaseLost()
    {
        var (store, _, _, lease) = await PurgedUnderHeldLeaseAsync();

        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.BeginAsync(lease, Gates, Ct));
    }

    [Fact]
    public async Task CommitOfItemPurgedUnderHeldLeaseThrowsLeaseLost()
    {
        var (store, workspace, session, lease) = await PurgedUnderHeldLeaseAsync();
        var commit = new DreamCommit([], [], ["IDENTITY: card"], null, DreamPhase.Induction, [], Complete: true);

        await Should.ThrowAsync<LeaseLostException>(
            () => store.Dreams.CommitAsync(lease, Omni(workspace, session: session), commit, Ct));

        (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task CancelOfItemPurgedUnderHeldLeaseThrowsLeaseLost()
    {
        var (store, _, _, lease) = await PurgedUnderHeldLeaseAsync();

        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct));
    }

    [Fact]
    public async Task BeginUnderDeletingResourceEndsDeleted()
    {
        var (store, _) = await NewStoreAsync();

        // The scoped session is being deleted.
        var (workspace, session) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBe(DreamOutcome.Deleted);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Manual, ResourceDeleted) with { SessionName = session });

        // The workspace is being deleted.
        (workspace, session) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        lease = await LeaseDreamAsync(store);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBe(DreamOutcome.Deleted);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.CardRefresh, workspace, DreamTrigger.Manual, ResourceDeleted));
    }

    [Fact]
    public async Task CancelledAndDeletedCompletionsConsumeNoCounts()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Unreachable, Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
        await ShouldBeUnconsumedAsync();

        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        (await store.Dreams.CommitAsync(lease, Omni(workspace, session: session), Finish(DreamPhase.Induction), Ct)).Terminal
            .ShouldBe(DreamOutcome.Deleted);
        await ShouldBeUnconsumedAsync();

        async Task ShouldBeUnconsumedAsync()
        {
            var collection = await CollectionAsync(store, workspace);
            collection.NewExplicitCount.ShouldBe(2);
            collection.LastDreamAt.ShouldBeNull();
        }
    }

    [Fact]
    public async Task CancelAsyncCompletesDisabledWithoutConsumingCounts()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        await store.Dreams.ScheduleAsync(Omni(workspace), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(lease, Gates, Ct);

        (await store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct)).ShouldBe(DreamOutcome.Cancelled);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem()
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Manual, "cancelled_disabled") with { Started = true });
        var collection = await CollectionAsync(store, workspace);
        collection.NewExplicitCount.ShouldBe(2);
        collection.LastDreamAt.ShouldBeNull();
        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct));

        // Deletion admission won first.
        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), clock.GetUtcNow(), Ct);
        lease = await LeaseDreamAsync(store);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        (await store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct)).ShouldBe(DreamOutcome.Deleted);
        (await ItemsAsync(store, workspace))[^1]
            .ShouldBe(Ended(DreamType.Omni, workspace, DreamTrigger.Manual, ResourceDeleted) with { SessionName = session });
    }

    [Fact]
    public async Task DeadLetteredOmniBlocksIdleUntilIntervalWithoutConsumingCount()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        var derivedAt = clock.GetUtcNow();
        clock.Advance(2 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        await store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        var failedAt = clock.GetUtcNow();
        (await CandidatesAsync(store, workspace, 1)).ShouldHaveSingleItem()
            .ShouldBe(new DreamCandidate(workspace, Alice, Bob, 2, derivedAt, null, failedAt, false));

        // Just below the interval: an idle dream is not due, a manual one still begins.
        clock.Advance(Gates.MinInterval - TimeSpan.FromSeconds(1));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace))[^1].Error.ShouldBe(NotDue);
        await store.Dreams.ScheduleAsync(Omni(workspace), clock.GetUtcNow(), Ct);
        lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        await store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct);

        // Exactly at the interval: the idle dream begins.
        clock.Advance(TimeSpan.FromSeconds(1));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBeNull();
        (await CollectionAsync(store, workspace)).NewExplicitCount.ShouldBe(2);
    }

    /// <summary>
    /// The interval gate runs from the later of <c>LastDreamAt</c> and the latest dead-lettered omni (D34): a failure whose
    /// terminal <c>CompletedAt</c> is later than an earlier successful dream restarts the interval, rather than the earlier
    /// success (or whichever is non-null first) deciding it.
    /// </summary>
    [Fact]
    public async Task IntervalRunsFromAFailureLaterThanTheLastDream()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DreamOnceAsync(store, workspace);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        clock.Advance(TimeSpan.FromHours(9));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        clock.Advance(Hour);
        await store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        var failedAt = clock.GetUtcNow();
        (await CandidatesAsync(store, workspace, 1)).ShouldHaveSingleItem()
            .ShouldBe(new DreamCandidate(workspace, Alice, Bob, 2, Start, Start, failedAt, false));

        // Long past the last dream, just below the interval from the failure: not due.
        clock.Advance(Gates.MinInterval - TimeSpan.FromSeconds(1));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace))[^1].Error.ShouldBe(NotDue);

        clock.Advance(TimeSpan.FromSeconds(1));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBeNull();
    }

    /// <summary>Of two dead-lettered omni dreams of the pair, the later one starts the interval (D34: the latest).</summary>
    [Fact]
    public async Task IntervalRunsFromTheLatestOfTwoFailures()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        clock.Advance(2 * Hour);
        var lease = await BegunOmniAsync(store, workspace);
        clock.Advance(Hour);
        await store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        clock.Advance(3 * Hour);
        await store.Dreams.ScheduleAsync(Omni(workspace), clock.GetUtcNow(), Ct);
        lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        clock.Advance(Hour);
        await store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        var latest = clock.GetUtcNow();
        (await CandidatesAsync(store, workspace, 1)).ShouldHaveSingleItem()
            .ShouldBe(new DreamCandidate(workspace, Alice, Bob, 2, Start, null, latest, false));

        // Long past the interval from the first failure, just below it from the latest: not due.
        clock.Advance(Gates.MinInterval - TimeSpan.FromSeconds(1));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
        (await ItemsAsync(store, workspace))[^1].Error.ShouldBe(NotDue);

        clock.Advance(TimeSpan.FromSeconds(1));
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), clock.GetUtcNow(), Ct);
        (await store.Dreams.BeginAsync(await LeaseDreamAsync(store), Gates, Ct)).Ended.ShouldBeNull();
    }

    // ---------------------------------------------------------------- commit (D7, D21, D22, D27)

    [Fact]
    public async Task CommitInsertsConclusionsWithSources()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"], ids["b"])]), Ct);

        result.Created.ShouldBe(1);
        result.Dropped.ShouldBe(0);
        result.Terminal.ShouldBeNull();
        var created = (await LiveAsync(store, workspace)).Single(c => c.Content == "d");
        created.Level.ShouldBe(ConclusionLevel.Deductive);
        created.ObserverName.ShouldBe(Alice);
        created.ObservedName.ShouldBe(Bob);
        created.SessionName.ShouldBeNull();
        created.SourceIds.ShouldBe([ids["a"], ids["b"]], ignoreOrder: true);
    }

    [Fact]
    public async Task CommitIsIdempotentForIdenticalConclusions()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        var deduced = Inferred("d", ConclusionLevel.Deductive, ids["a"], ids["b"]);
        var reordered = Inferred("d", ConclusionLevel.Deductive, ids["b"], ids["a"]);

        (await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction, [deduced, deduced]), Ct)).Created.ShouldBe(1);
        (await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction, [reordered]), Ct)).Created.ShouldBe(0);

        (await LiveAsync(store, workspace)).Count(c => c.Content == "d").ShouldBe(1);
    }

    [Fact]
    public async Task CommitTombstonesWithSupportCascade()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction,
        [
            Inferred("only a", ConclusionLevel.Deductive, ids["a"]),
            Inferred("a and b", ConclusionLevel.Inductive, ids["a"], ids["b"]),
        ]), Ct);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Induction, tombstoned: [new(ids["a"], ids["b"], "a")]), Ct);

        result.Tombstoned.ShouldBe(2);
        result.Applied.ShouldBe([new DreamAppliedTombstone(ids["a"], ids["b"])], "the cascade has no replacement to report");
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["b", "a and b"], ignoreOrder: true);
    }

    [Fact]
    public async Task CardWriteWithStaleExpectedTimestampIsDropped()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var staged = await SetCardAsync(store, workspace, "likes tea");
        var lease = await BegunRefreshAsync(store, workspace);
        clock.Advance(TimeSpan.FromMinutes(1));
        var concurrent = await SetCardAsync(store, workspace, "likes coffee");

        var result = await store.Dreams.CommitAsync(
            lease, Refresh(workspace), CardWrite(["likes green tea"], staged.UpdatedAt, complete: false), Ct);

        result.CardConflict.ShouldBeTrue();
        Describe(result.Card).ShouldBe(Describe(concurrent));
        Describe(await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldBe(Describe(concurrent));
    }

    /// <summary>A card's <c>UpdatedAt</c> is its revision: every write moves it, whatever the clock says.</summary>
    [Fact]
    public async Task EveryCardWriteMovesUpdatedAtForward()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var first = (await SetCardAsync(store, workspace, "one")).UpdatedAt;
        var sameTime = (await SetCardAsync(store, workspace, "two")).UpdatedAt;
        clock.AdjustTime(clock.GetUtcNow() - TimeSpan.FromHours(1));
        var earlier = (await SetCardAsync(store, workspace, "three")).UpdatedAt;
        clock.AdjustTime(Start);
        var lease = await BegunOmniAsync(store, workspace);

        var dreamed = (await store.Dreams.CommitAsync(lease, Omni(workspace), CardWrite(["four"], earlier, complete: false), Ct))
            .Card.ShouldNotBeNull().UpdatedAt;

        first.ShouldBe(Start);
        new[] { first, sameTime, earlier, dreamed }.ShouldBe([first, first.AddTicks(1), first.AddTicks(2), first.AddTicks(3)]);
        (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt.ShouldBe(dreamed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CardWrittenWithoutTheClockAdvancingIsNotOverwrittenByADream(bool clockWentBack)
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var read = await SetCardAsync(store, workspace, "likes tea");
        var lease = await BegunRefreshAsync(store, workspace);
        if (clockWentBack)
        {
            clock.AdjustTime(clock.GetUtcNow() - TimeSpan.FromMinutes(1));
            await SetCardAsync(store, workspace, "likes water");
            clock.AdjustTime(clock.GetUtcNow() + TimeSpan.FromMinutes(1));
        }

        await SetCardAsync(store, workspace, "likes coffee");

        var result = await store.Dreams.CommitAsync(
            lease, Refresh(workspace), CardWrite(["likes green tea"], read.UpdatedAt, complete: false), Ct);

        result.CardConflict.ShouldBeTrue();
        (await CardEntriesAsync(store, workspace)).ShouldBe(["likes coffee"]);
    }

    [Fact]
    public async Task ClearingLostEntriesMovesUpdatedAtForward()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]), ("B", ids["b"]));
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);
        clock.Advance(DreamDefaults.DeletionRefreshDelay);
        await UpToLastAttemptAsync(store, clock, workspace);
        var (lease, request) = await BegunRefreshAsync(store);
        clock.AdjustTime(Start);
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt;

        var result = await store.Dreams.CommitAsync(lease, request, SourceGone(read), Ct);

        result.CardCleared.ShouldBeTrue();
        result.Card.ShouldNotBeNull().UpdatedAt.ShouldBeGreaterThan(read);
    }

    /// <summary>A card is changed only by a write, not through an object a caller passed in or got back.</summary>
    [Fact]
    public async Task EditingACardPassedInOrReturnedChangesNothingStored()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        string[] cited = [ids["a"]];
        var lease = await BegunOmniAsync(store, workspace);
        var committed = (await store.Dreams.CommitAsync(
            lease,
            Omni(workspace),
            CardWrite(["A"], null, complete: true) with
            {
                CardEntrySources = new Dictionary<string, IReadOnlyList<string>> { ["A"] = cited },
                CardSourceIds = [ids["a"]],
            },
            Ct)).Card.ShouldNotBeNull();

        cited[0] = "changed";
        Spoil(committed);
        Spoil((await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull());
        Spoil(await SetCardAsync(store, workspace, "A"));
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var next = await LeaseDreamAsync(store);
        Spoil((await store.Dreams.BeginAsync(next, Gates, Ct)).Snapshot.ShouldNotBeNull().Card.ShouldNotBeNull());

        (await CardEntriesAsync(store, workspace)).ShouldBe(["A"]);
        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["a"]}"]);

        static void Spoil(PeerCardRecord card)
        {
            if (card.Entries is string[] { Length: > 0 } array)
            {
                array[0] = "changed";
            }

            foreach (var list in card.EntrySources.Values.OfType<string[]>())
            {
                list[0] = "changed";
            }

            if (card.EntrySources is Dictionary<string, IReadOnlyList<string>> sources)
            {
                sources.Clear();
            }
        }
    }

    [Fact]
    public async Task CommitReturnsPostCommitCardForInduction()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lease = await BegunOmniAsync(store, workspace);
        clock.Advance(TimeSpan.FromMinutes(1));

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), CardWrite(["likes tea"], null, complete: false), Ct);

        result.CardConflict.ShouldBeFalse();
        var card = result.Card.ShouldNotBeNull();
        card.Entries.ShouldBe(["likes tea"]);
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        card.UpdatedAt.ShouldBe(clock.GetUtcNow());
        Describe(await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldBe(Describe(card));
    }

    [Fact]
    public async Task CardConflictIsAddedToPartialReasons()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lease = await BegunRefreshAsync(store, workspace);
        await SetCardAsync(store, workspace, "written meanwhile");

        var result = await store.Dreams.CommitAsync(lease, Refresh(workspace), CardWrite(["mine"], null, complete: true), Ct);

        result.CardConflict.ShouldBeTrue();
        result.Terminal.ShouldBe(DreamOutcome.PartiallySucceeded);
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.CardConflict]));
    }

    [Fact]
    public async Task DeductionCardConflictPersistsAcrossLeaseLoss()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lease = await BegunOmniAsync(store, workspace);
        await SetCardAsync(store, workspace, "written meanwhile");
        var deduction = CardWrite(["mine"], null, complete: false);
        (await store.Dreams.CommitAsync(lease, Omni(workspace), deduction, Ct)).CardConflict.ShouldBeTrue();
        clock.Advance(Lease + TimeSpan.FromSeconds(1));

        var resumed = await LeaseDreamAsync(store, "worker-2");
        var begun = await store.Dreams.BeginAsync(resumed, Gates, Ct);
        begun.Snapshot.ShouldNotBeNull().PartialReasons.ShouldBe([DreamPartialReason.CardConflict]);
        begun.Snapshot.PhasesDone.ShouldBe([DreamPhase.Deduction]);
        var result = await store.Dreams.CommitAsync(resumed, Omni(workspace), Finish(DreamPhase.Induction), Ct);

        result.Terminal.ShouldBe(DreamOutcome.PartiallySucceeded);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().Error
            .ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.CardConflict]));
    }

    [Fact]
    public async Task InductionCardConflictPersistsInTheFinalError()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lease = await BegunOmniAsync(store, workspace);
        await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction), Ct);
        await SetCardAsync(store, workspace, "written meanwhile");

        var induction = CardWrite(["mine"], null, complete: true) with { PartialReasons = [DreamPartialReason.ToolRoundCap] };
        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), induction, Ct);

        result.Terminal.ShouldBe(DreamOutcome.PartiallySucceeded);
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.Error.ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.CardConflict, DreamPartialReason.ToolRoundCap]));
        item.PhasesDone.ShouldBe([DreamPhase.Deduction, DreamPhase.Induction]);
    }

    [Fact]
    public async Task CommitSubtractsPersistedSnapshotClampedAtZero()
    {
        // The clamp cannot be reached through the public contract (counts only grow while a dream runs); this pins the
        // subtraction of the persisted snapshot rather than the live count.
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));
        var lease = await BegunOmniAsync(store, workspace);
        await DeriveAsync(store, workspace, session, Told("c", session));

        await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction), Ct);

        (await CollectionAsync(store, workspace)).NewExplicitCount.ShouldBe(1);
    }

    [Fact]
    public async Task CommitSetsLastDreamAtOnlyForCompletedOmni()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("a", session), Told("b", session));

        var refresh = await BegunRefreshAsync(store, workspace);
        await store.Dreams.CommitAsync(refresh, Refresh(workspace), Finish(), Ct);
        (await CollectionAsync(store, workspace)).LastDreamAt.ShouldBeNull();
        (await CollectionAsync(store, workspace)).NewExplicitCount.ShouldBe(2);

        var omni = await BegunOmniAsync(store, workspace);
        await store.Dreams.CommitAsync(omni, Omni(workspace), Step(DreamPhase.Deduction), Ct);
        (await CollectionAsync(store, workspace)).LastDreamAt.ShouldBeNull();

        clock.Advance(TimeSpan.FromMinutes(1));
        await store.Dreams.CommitAsync(omni, Omni(workspace), Finish(DreamPhase.Induction), Ct);
        (await CollectionAsync(store, workspace)).LastDreamAt.ShouldBe(clock.GetUtcNow());
    }

    [Fact]
    public async Task CommitNeverTouchesLastActivityOrRaisesCount()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var derivedAt = clock.GetUtcNow();
        clock.Advance(Hour);
        var lease = await BegunOmniAsync(store, workspace);

        await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction,
            [Inferred("d", ConclusionLevel.Deductive, ids["a"]), Inferred("i", ConclusionLevel.Inductive, ids["a"], ids["b"])],
            [new(ids["b"], ids["a"], "b")]), Ct);

        var collection = await CollectionAsync(store, workspace);
        collection.LastActivityAt.ShouldBe(derivedAt);
        collection.NewExplicitCount.ShouldBe(2);
    }

    [Fact]
    public async Task CommitRecordsPhaseDoneInTheSameTransaction()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        var lease = await BegunOmniAsync(store, workspace);

        await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"])]), Ct);

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.State.ShouldBe(DreamItemState.Open);
        item.PhasesDone.ShouldBe([DreamPhase.Deduction]);
        (await LiveAsync(store, workspace)).ShouldContain(c => c.Content == "d");
    }

    [Fact]
    public async Task CommitWithLostLeaseWritesNothing()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lost = await BegunOmniAsync(store, workspace);
        clock.Advance(Lease + TimeSpan.FromSeconds(1));
        await LeaseDreamAsync(store, "worker-2");
        var everything = new DreamCommit(
            [Inferred("d", ConclusionLevel.Deductive, ids["a"])], [new(ids["b"], ids["a"], "b")], ["card"], null, DreamPhase.Deduction,
            [DreamPartialReason.ToolRoundCap], Complete: true);

        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.CommitAsync(lost, Omni(workspace), everything, Ct));

        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["a", "b"], ignoreOrder: true);
        (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldBeNull();
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.State.ShouldBe(DreamItemState.Open);
        item.PhasesDone.ShouldBeEmpty();
        item.PartialReasons.ShouldBeEmpty();
        (await CollectionAsync(store, workspace)).LastDreamAt.ShouldBeNull();
    }

    [Fact]
    public async Task CommitUnderDeletingResourceIsDiscarded()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(lease, Gates, Ct);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace, session: session), new DreamCommit(
            [Inferred("d", ConclusionLevel.Deductive, ids["a"])], [new(ids["a"], "replacement", "a")], ["card"], null, DreamPhase.Deduction, [], Complete: false), Ct);

        result.Discarded.ShouldBeTrue();
        result.Terminal.ShouldBe(DreamOutcome.Deleted);
        result.Created.ShouldBe(0);
        result.Tombstoned.ShouldBe(0);
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["a"]);
        (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldBeNull();
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(ResourceDeleted);
        item.PhasesDone.ShouldBeEmpty();
    }

    [Fact]
    public async Task PartialOutcomeIsStoredAsSucceededWithCanonicalError()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace),
            Finish(DreamPhase.Induction, DreamPartialReason.InductionFailed, DreamPartialReason.DeductionFailed, DreamPartialReason.InductionFailed), Ct);

        result.Terminal.ShouldBe(DreamOutcome.PartiallySucceeded);
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.DeductionFailed, DreamPartialReason.InductionFailed]));
        DreamOutcomes.Classify(JobStatus.Completed, item.Error).ShouldBe(DreamOutcome.PartiallySucceeded);
    }

    [Fact]
    public async Task SuccessfulCompletionClearsPriorError()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);
        await store.WorkQueue.FailAsync(await LeaseDreamAsync(store), "llm down", TimeSpan.Zero, 5, Ct);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().Error.ShouldBe("llm down");
        var lease = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(lease, Gates, Ct);

        (await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction), Ct)).Terminal.ShouldBe(DreamOutcome.Succeeded);

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull();
    }

    [Fact]
    public async Task PendingDreamCountsAsDueWork()
    {
        // Guard: the existing backlog query already counts any due unit of the task types asked for.
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);

        var backlog = await store.WorkQueue.GetBacklogAsync(
            new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate }, Ct);

        backlog.EligibleUnits.ShouldBe(1);
    }

    [Fact]
    public async Task DreamItemsNeverAppearInJobsList()
    {
        // Guard: the jobs list already selects deletion items only.
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);

        (await store.Deletion.ListJobsAsync(workspace, new PageRequest(), Ct)).Items.ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- commit re-resolution (D27)

    [Fact]
    public async Task CommitDropsCreatedRowWhoseSourceWasPurged()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct);

        var result = await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"])]), Ct);

        result.Created.ShouldBe(0);
        result.Dropped.ShouldBe(1);
        (await LiveAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CommitDropsCreatedRowWhoseSourceWasStagedThenTombstoned()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);

        var result = await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"], ids["b"])]), Ct);

        result.Created.ShouldBe(0);
        result.Dropped.ShouldBe(1);
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["b"]);
    }

    [Fact]
    public async Task CommitDropsCreatedRowWhoseSourceIsTombstonedInTheSameCommit()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Step(
            DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"], ids["b"])], [new(ids["a"], ids["b"], "a")]), Ct);

        result.Tombstoned.ShouldBe(1);
        result.Created.ShouldBe(0);
        result.Dropped.ShouldBe(1);
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["b"]);
    }

    [Fact]
    public async Task CommitDropsCreatedRowWithSourceFromAnotherCollection()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        await DeriveAsync(store, workspace, session, Told("self", session, Bob, Bob));
        var foreign = (await LiveAsync(store, workspace)).Single(c => c.Content == "self").PublicId;
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Step(
            DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"], foreign)]), Ct);

        result.Created.ShouldBe(0);
        result.Dropped.ShouldBe(1);
        (await LiveAsync(store, workspace)).ShouldNotContain(c => c.Content == "d");
    }

    /// <summary>
    /// The twin rule compares source sets as they stand: a purged source no longer counts, so a live conclusion that cited
    /// it and a surviving source is a twin of the same conclusion over that survivor alone.
    /// </summary>
    [Fact]
    public async Task CommitTwinDedupeIgnoresPurgedSources()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "x");
        var lease = await BegunOmniAsync(store, workspace);
        (await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"], ids["x"])]), Ct))
            .Created.ShouldBe(1);
        await store.Conclusions.TombstoneAsync(workspace, ids["x"], Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct);

        var result = await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Induction, [Inferred("d", ConclusionLevel.Deductive, ids["a"])]), Ct);

        (result.Created, result.Dropped).ShouldBe((0, 0));
        (await LiveAsync(store, workspace)).Count(c => c.Content == "d").ShouldBe(1);
    }

    /// <summary>
    /// Every partial reason is validated before the commit writes anything: an undefined one fails the commit with no
    /// tombstone, conclusion, counter or progress written, and the lease can still commit.
    /// </summary>
    [Fact]
    public async Task CommitWithAnUndefinedPartialReasonChangesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        var collection = await CollectionAsync(store, workspace);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(store.Dreams.CommitAsync(lease, Omni(workspace), new DreamCommit(
            [Inferred("d", ConclusionLevel.Deductive, ids["a"])], [new(ids["b"], ids["a"], "b")], null, null, DreamPhase.Induction,
            [DreamPartialReason.ToolRoundCap, (DreamPartialReason)99], Complete: true), Ct));

        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["a", "b"], ignoreOrder: true);
        (await CollectionAsync(store, workspace)).ShouldBe(collection);
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        (item.State, item.PhasesDone.Count, item.PartialReasons.Count).ShouldBe((DreamItemState.Open, 0, 0));
        (await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction), Ct)).Terminal.ShouldBe(DreamOutcome.Succeeded);
    }

    [Fact]
    public async Task CommitIgnoresTombstoneIdFromAnotherCollection()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await DeriveAsync(store, workspace, session, Told("self", session, Bob, Bob));
        var foreign = (await LiveAsync(store, workspace)).Single(c => c.Content == "self").PublicId;
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction) with { Tombstones = [new(foreign, "replacement", "self"), new("unknown-id", "replacement", "x")] }, Ct);

        result.Tombstoned.ShouldBe(0);
        result.Dropped.ShouldBe(2);
        (await store.Conclusions.GetAsync(workspace, foreign, Ct)).ShouldNotBeNull();
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().Error
            .ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.InvalidReference]));
    }

    [Fact]
    public async Task InductiveWithOneLiveSourceLeftIsDropped()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Conclusions.TombstoneAsync(workspace, ids["b"], Ct);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Induction,
        [
            Inferred("pattern", ConclusionLevel.Inductive, ids["a"], ids["b"]),
            Inferred("repeated", ConclusionLevel.Inductive, ids["a"], ids["a"]),
            Inferred("deduced", ConclusionLevel.Deductive, ids["a"], ids["a"]),
        ]), Ct);

        result.Created.ShouldBe(1);
        result.Dropped.ShouldBe(2);
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["a", "deduced"], ignoreOrder: true);
    }

    [Fact]
    public async Task DroppedRowAddsInvalidReferenceReason()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Step(
            DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, "missing")]), Ct);
        result.Dropped.ShouldBe(1);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().PartialReasons.ShouldBe([DreamPartialReason.InvalidReference]);
        result = await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction), Ct);

        result.Terminal.ShouldBe(DreamOutcome.PartiallySucceeded);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().Error
            .ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.InvalidReference]));
    }

    [Fact]
    public async Task SurvivingRowsStillCommit()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        var lease = await BegunOmniAsync(store, workspace);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction,
        [
            Inferred("bad", ConclusionLevel.Deductive, "missing"),
            Inferred("good", ConclusionLevel.Deductive, ids["a"]),
        ]), Ct);

        result.Created.ShouldBe(1);
        result.Dropped.ShouldBe(1);
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["a", "good"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(ConclusionLevel.Explicit)]
    [InlineData((ConclusionLevel)4)]
    public async Task CommitRejectsCreatedRowOutsideTheDreamLevels(ConclusionLevel level)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        var lease = await BegunOmniAsync(store, workspace);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction,
        [
            Inferred("good", ConclusionLevel.Deductive, ids["a"]),
            Inferred("bad", level, ids["a"]),
        ]), Ct));

        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["a"]);
        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().PhasesDone.ShouldBeEmpty();
    }

    [Fact]
    public async Task DreamCommitEnqueuesNoCardRefresh()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("d", ConclusionLevel.Deductive, ids["a"])]), Ct);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction) with { Tombstones = [new(ids["a"], ids["b"], "a")] }, Ct);

        result.Tombstoned.ShouldBe(2);
        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.Omni, workspace, Alice, Bob));
        item.State.ShouldBe(DreamItemState.Succeeded);
    }

    [Fact]
    public async Task CommitReturnsTerminalOutcomeOnlyOnCompletion()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);

        var lease = await BegunOmniAsync(store, workspace);
        (await store.Dreams.CommitAsync(lease, Omni(workspace), Step(DreamPhase.Deduction), Ct)).Terminal.ShouldBeNull();
        (await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction), Ct)).Terminal.ShouldBe(DreamOutcome.Succeeded);

        lease = await BegunOmniAsync(store, workspace);
        (await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction, DreamPartialReason.ToolRoundCap), Ct))
            .Terminal.ShouldBe(DreamOutcome.PartiallySucceeded);

        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct);
        lease = await LeaseDreamAsync(store);
        await store.Dreams.BeginAsync(lease, Gates, Ct);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var discarded = await store.Dreams.CommitAsync(lease, Omni(workspace, session: session), Step(DreamPhase.Deduction), Ct);
        discarded.Discarded.ShouldBeTrue();
        discarded.Terminal.ShouldBe(DreamOutcome.Deleted);
    }

    [Fact]
    public async Task CommitAppliesTombstonesCascadeReresolutionAndCountersAsOneUnit()
    {
        // The lock order itself is observable only on SQL (SqlDreamConcurrencyTests records it); here every provider shows
        // that one commit applies tombstones, the cascade, re-resolution against them and the counters together.
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Dreams.CommitAsync(
            lease, Omni(workspace), Step(DreamPhase.Deduction, [Inferred("from a", ConclusionLevel.Deductive, ids["a"])]), Ct);

        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), new DreamCommit(
            [Inferred("from b", ConclusionLevel.Deductive, ids["b"]), Inferred("late", ConclusionLevel.Deductive, ids["a"])],
            [new(ids["a"], ids["b"], "a")], null, null, DreamPhase.Induction, [], Complete: true), Ct);

        (result.Tombstoned, result.Created, result.Dropped).ShouldBe((2, 1, 1));
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["b", "from b"], ignoreOrder: true);
        var collection = await CollectionAsync(store, workspace);
        collection.NewExplicitCount.ShouldBe(0);
        collection.LastDreamAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task DeletionOntoUnstartedScopedItemClearsItsScope()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, first, second) = await ArrangeTwoSessionsAsync(store);
        var ids = await SeedAsync(store, workspace, second, "from second");
        await store.Dreams.ScheduleAsync(Refresh(workspace, session: first), Start, Ct);

        await store.Conclusions.TombstoneAsync(workspace, ids["from second"], Ct);
        await store.Deletion.BeginDeleteSessionAsync(workspace, first, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, first);
        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }

        var item = (await ItemsAsync(store, workspace)).ShouldHaveSingleItem();
        item.SessionName.ShouldBeNull();
        item.State.ShouldBe(DreamItemState.Open);
    }

    [Fact]
    public async Task DeletionRefreshWithCardConflictIsRequeuedUpToTheLimit()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);

        for (var run = 0; run <= DreamCommit.MaxCardConflictRequeues; run++)
        {
            await ConflictingRefreshAsync(store, workspace);

            var open = (await ItemsAsync(store, workspace)).Where(item => item.State == DreamItemState.Open).ToList();
            if (run == DreamCommit.MaxCardConflictRequeues)
            {
                // The conflicting write is the API's and is newer than the run's read, so it stays.
                open.ShouldBeEmpty();
                (await CardEntriesAsync(store, workspace)).ShouldBe(["IDENTITY: written meanwhile"]);
                return;
            }

            var successor = open.ShouldHaveSingleItem();
            successor.ShouldBe(Pending(
                DreamType.CardRefresh, workspace, DreamTrigger.Deletion, clock.GetUtcNow() + DreamDefaults.DeletionRefreshDelay));
            clock.Advance(DreamDefaults.DeletionRefreshDelay);
        }
    }

    /// <summary>A card written through the API has no sources, so the last refusal drops nothing of it.</summary>
    [Fact]
    public async Task ExhaustedDeletionRefreshKeepsACardTheApiWrote()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await UpToLastAttemptAsync(store, clock, workspace);
        var (lease, request) = await BegunRefreshAsync(store);
        var read = (await SetCardAsync(store, workspace, "IDENTITY: the user's")).UpdatedAt;

        var result = await store.Dreams.CommitAsync(
            lease, request, CardWrite(["IDENTITY: stale"], read.AddTicks(-1), complete: true), Ct);

        result.CardCleared.ShouldBeFalse();
        (await CardEntriesAsync(store, workspace)).ShouldBe(["IDENTITY: the user's"]);
        (await OpenDreamsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ExhaustedDeletionRefreshDropsOnlyTheEntriesThatLostEvidence()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]), ("B", ids["b"]));
        await SetCardAsync(store, workspace, "A", "B", "IDENTITY: the user's");
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);
        clock.Advance(DreamDefaults.DeletionRefreshDelay);
        await UpToLastAttemptAsync(store, clock, workspace);
        var (lease, request) = await BegunRefreshAsync(store);
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt;

        var result = await store.Dreams.CommitAsync(lease, request, SourceGone(read), Ct);

        result.CardCleared.ShouldBeTrue();
        result.Card.ShouldNotBeNull().Entries.ShouldBe(["B", "IDENTITY: the user's"]);
        (await CardEntriesAsync(store, workspace)).ShouldBe(["B", "IDENTITY: the user's"]);
        (await SourcesAsync(store, workspace)).ShouldBe([$"B={ids["b"]}"]);
        (await OpenDreamsAsync(store, workspace)).ShouldHaveSingleItem().ShouldBe(Pending(
            DreamType.CardRefresh, workspace, DreamTrigger.Deletion, clock.GetUtcNow() + DreamDefaults.DeletionRefreshDelay));
        (await RefreshErrorAsync(store, workspace)).ShouldBe(
            DreamOutcomes.PartialError([DreamPartialReason.InvalidReference, DreamPartialReason.CardCleared]));

        // The fresh refresh gives up too: nothing is left to drop, so nothing more is queued.
        var runs = 0;
        while ((await OpenDreamsAsync(store, workspace)).Count > 0)
        {
            (++runs).ShouldBeLessThanOrEqualTo(DreamCommit.MaxCardConflictRequeues + 1);
            clock.Advance(DreamDefaults.DeletionRefreshDelay);
            var (next, nextRequest) = await BegunRefreshAsync(store);
            var card = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull();
            (await store.Dreams.CommitAsync(next, nextRequest, SourceGone(card.UpdatedAt), Ct)).CardCleared.ShouldBeFalse();
        }

        runs.ShouldBe(DreamCommit.MaxCardConflictRequeues + 1);
        (await CardEntriesAsync(store, workspace)).ShouldBe(["B", "IDENTITY: the user's"]);
    }

    [Fact]
    public async Task PutKeepsTheSourcesOfTheEntriesItLeavesUnchanged()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]), ("B", ids["b"]));

        await SetCardAsync(store, workspace, "A", "B reworded", "C");

        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["a"]}"]);
    }

    /// <summary>An entry keeps its sources exactly, so nothing a later dream says can make a deletion free it.</summary>
    [Fact]
    public async Task ADreamCannotChangeTheSourcesOfAnUnchangedEntry()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "hostile");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]));
        await SetCardAsync(store, workspace, "A", "the user's");

        await DreamWritesCardAsync(store, workspace, ("A", ids["hostile"]), ("the user's", ids["hostile"]), ("new", ids["hostile"]));
        await DreamWritesCardAsync(store, workspace, ("A", null), ("the user's", null), ("new", null));

        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["a"]}", $"new={ids["hostile"]}"]);
        await store.Conclusions.TombstoneAsync(workspace, ids["hostile"], Ct);
        (await LostAtBeginAsync(store, workspace)).ShouldBe(["new"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginNamesTheEntriesWithADeletedSource(bool purged)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, Members(Alice, Bob), Ct);
        var kept = (await SeedAsync(store, workspace, session, "kept"))["kept"];
        var gone = (await SeedAsync(store, workspace, other, "gone"))["gone"];
        await DreamWritesCardAsync(store, workspace, ("kept", kept), ("gone", gone), ("both", kept));
        await SetCardAsync(store, workspace, "kept", "gone", "both", "the user's");
        await DreamWritesCardAsync(store, workspace, ("kept", null), ("gone", null), ("both", null), ("the user's", null), ("two", $"{kept} {gone}"));

        await RemoveAsync(store, workspace, other, gone, purged);

        (await LostAtBeginAsync(store, workspace)).ShouldBe(["gone", "two"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASupersededSourceMovesToItsReplacement(bool alsoWritesTheCard)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "old", "new", "unrelated");
        await DreamWritesCardAsync(store, workspace, ("A", ids["old"]));
        // Another observer's card of the same peer, with no sources: a replacement in this pair's collection is not its own.
        await store.PeerCards.SetAsync(workspace, Bob, Bob, ["B"], PeerCardAuthor.Api, Ct);
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt;
        var omni = await BegunOmniAsync(store, workspace);
        var supersede = Step(DreamPhase.Induction, tombstoned: [new DreamTombstone(ids["old"], ids["new"], "old")], complete: true);

        var result = await store.Dreams.CommitAsync(
            omni,
            Omni(workspace),
            alsoWritesTheCard ? supersede with { CardEntries = ["A"], ExpectedCardUpdatedAt = read } : supersede,
            Ct);

        result.Tombstoned.ShouldBe(1);
        result.CardConflict.ShouldBeFalse();
        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["new"]}"]);
        (await store.PeerCards.GetAsync(workspace, Bob, Bob, Ct)).ShouldNotBeNull().EntrySources.ShouldBeEmpty();
        await store.Conclusions.TombstoneAsync(workspace, ids["unrelated"], Ct);
        (await LostAtBeginAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyARefreshThatCoversADeletionReSupportsAnEntry()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "old", "new");
        await DreamWritesCardAsync(store, workspace, ("A", ids["old"]));
        await store.Conclusions.TombstoneAsync(workspace, ids["old"], Ct);
        // The refresh the deletion queued runs and writes no card; the runs after it cover no deletion.
        (await LostAtBeginAsync(store, workspace)).ShouldBe(["A"]);
        await DreamWritesCardAsync(store, workspace, ("A", ids["new"]));
        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["old"]}"]);

        var card = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull();
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        var begin = await store.Dreams.BeginAsync(lease, Gates, Ct);
        await store.Dreams.CommitAsync(lease, begin.Request, SourcedWrite(card.UpdatedAt, ("A", ids["new"])) with { Complete = true }, Ct);
        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["old"]}"]);
    }

    [Fact]
    public async Task AnOmniWritesTheCardWhileACarriedSourceIsDeleted()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]));
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);

        await DreamWritesCardAsync(store, workspace, ("A", null), ("B", ids["b"]));

        (await CardEntriesAsync(store, workspace)).ShouldBe(["A", "B"]);
        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["a"]}", $"B={ids["b"]}"]);
    }

    /// <summary>
    /// A carried-over source is not rechecked at commit, or one deleted conclusion would refuse every card write. The
    /// deletion queued its own refresh behind the started one, and that refresh finds the entry.
    /// </summary>
    [Fact]
    public async Task ASourceDeletedDuringADeletionRefreshIsHandledByTheRefreshItQueued()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]));
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt;
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);
        var (lease, request) = await BegunRefreshAsync(store);
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);
        clock.Advance(TimeSpan.FromSeconds(1));

        var result = await store.Dreams.CommitAsync(lease, request, CardWrite(["A"], read, complete: true), Ct);

        result.CardConflict.ShouldBeFalse();
        (await SourcesAsync(store, workspace)).ShouldBe([$"A={ids["a"]}"]);
        (await OpenDreamsAsync(store, workspace)).ShouldHaveSingleItem();
        clock.Advance(DreamDefaults.DeletionRefreshDelay);
        var next = await LeaseDreamAsync(store);
        var begin = await store.Dreams.BeginAsync(next, Gates, Ct);
        begin.Snapshot.ShouldNotBeNull().CoversDeletion.ShouldBeTrue();
        begin.Snapshot.CardEntriesLostEvidence.ShouldBe(["A"]);
    }

    /// <summary>A source cited in this run that is gone by the commit refuses the write, as for any card.</summary>
    [Fact]
    public async Task ANewlyCitedSourceDeletedDuringADeletionRefreshEnqueuesItAgain()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b");
        await DreamWritesCardAsync(store, workspace, ("A", ids["a"]));
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt;
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var (lease, request) = await BegunRefreshAsync(store);
        await store.Conclusions.TombstoneAsync(workspace, ids["b"], Ct);
        clock.Advance(TimeSpan.FromSeconds(1));

        var result = await store.Dreams.CommitAsync(lease, request, SourcedWrite(read, ("A", ids["b"])), Ct);

        result.Card.ShouldNotBeNull().UpdatedAt.ShouldBe(read, "the card was not written");
        (await OpenDreamsAsync(store, workspace)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task ADeletionRefreshGivesAnEntryThatLostEvidenceItsNewSources()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "a", "b", "c");
        await DreamWritesCardAsync(store, workspace, ("lost", ids["a"]), ("live", ids["b"]));
        await store.Conclusions.TombstoneAsync(workspace, ids["a"], Ct);
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().UpdatedAt;
        // The deletion enqueued a delayed refresh; a manual request makes it due now.
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var (lease, request) = await BegunRefreshAsync(store);

        await store.Dreams.CommitAsync(
            lease, request, SourcedWrite(read, ("lost", ids["c"]), ("live", ids["c"])), Ct);

        (await SourcesAsync(store, workspace)).ShouldBe([$"live={ids["b"]}", $"lost={ids["c"]}"]);
    }

    /// <summary>A card write whose entries cite the given ids (space separated; null cites none).</summary>
    private static DreamCommit SourcedWrite(DateTimeOffset? expected, params (string Text, string? Ids)[] entries)
    {
        var sources = entries.Where(entry => entry.Ids is not null)
            .ToDictionary(entry => entry.Text, entry => (IReadOnlyList<string>)entry.Ids!.Split(' '), StringComparer.Ordinal);
        return CardWrite([.. entries.Select(entry => entry.Text)], expected, complete: true) with
        {
            CardEntrySources = sources,
            CardSourceIds = [.. sources.Values.SelectMany(ids => ids).Distinct(StringComparer.Ordinal)],
        };
    }

    private static async Task DreamWritesCardAsync(IMemoryStore store, string workspace, params (string Text, string? Ids)[] entries)
    {
        var read = (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct))?.UpdatedAt;
        var lease = await BegunOmniAsync(store, workspace);
        var result = await store.Dreams.CommitAsync(lease, Omni(workspace), SourcedWrite(read, entries), Ct);
        (result.CardConflict, result.Dropped).ShouldBe((false, 0));
    }

    /// <summary>The stored sources, as <c>entry=id id</c>, in ordinal order.</summary>
    private static async Task<IReadOnlyList<string>> SourcesAsync(IMemoryStore store, string workspace) =>
        [.. (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().EntrySources
            .Select(pair => $"{pair.Key}={string.Join(' ', pair.Value)}").Order(StringComparer.Ordinal)];

    private static async Task<IReadOnlyList<string>> LostAtBeginAsync(IMemoryStore store, string workspace)
    {
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        var begin = await store.Dreams.BeginAsync(lease, Gates, Ct);
        await store.Dreams.CommitAsync(lease, begin.Request, Finish(), Ct);
        return begin.Snapshot.ShouldNotBeNull().CardEntriesLostEvidence;
    }

    [Fact]
    public async Task DeletionRefreshWhoseCardSourceWasSupersededMeanwhileIsRequeued()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "source", "replacement");
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);
        var refresh = await LeaseDreamAsync(store);
        var request = (await store.Dreams.BeginAsync(refresh, Gates, Ct)).Request;

        // An omni dream of the pair supersedes the card's source while the refresh runs; its commit queues no refresh.
        var omni = await BegunOmniAsync(store, workspace);
        await store.Dreams.CommitAsync(
            omni, Omni(workspace), Finish(DreamPhase.Induction) with { Tombstones = [new(ids["source"], ids["replacement"], "source")] }, Ct);
        await store.Dreams.CommitAsync(
            refresh, request, CardWrite(["IDENTITY: new"], null, complete: true) with { CardSourceIds = [ids["source"]] }, Ct);

        (await ItemsAsync(store, workspace)).Where(item => item.State == DreamItemState.Open)
            .ShouldHaveSingleItem()
            .ShouldBe(Pending(
                DreamType.CardRefresh, workspace, DreamTrigger.Deletion, clock.GetUtcNow() + DreamDefaults.DeletionRefreshDelay));
    }

    [Fact]
    public async Task ADeletionJoiningARequeuedRefreshStartsAFreshRequeueCount()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);
        for (var run = 0; run < DreamCommit.MaxCardConflictRequeues; run++)
        {
            await ConflictingRefreshAsync(store, workspace);
            clock.Advance(DreamDefaults.DeletionRefreshDelay);
        }

        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), clock.GetUtcNow(), Ct);
        await ConflictingRefreshAsync(store, workspace);

        (await ItemsAsync(store, workspace)).Where(item => item.State == DreamItemState.Open).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ManualRefreshThatAbsorbedADeletionIsRequeuedOnCardConflict()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);

        await ConflictingRefreshAsync(store, workspace);

        (await ItemsAsync(store, workspace)).Where(item => item.State == DreamItemState.Open)
            .ShouldHaveSingleItem().Trigger.ShouldBe(DreamTrigger.Deletion);
    }

    [Fact]
    public async Task ManualRefreshWithoutADeletionIsNotRequeuedOnCardConflict()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);

        await ConflictingRefreshAsync(store, workspace);

        (await ItemsAsync(store, workspace)).ShouldHaveSingleItem().State.ShouldNotBe(DreamItemState.Open);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitSkipsATombstoneWhoseReplacementIsGone(bool purged)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, first, second) = await ArrangeTwoSessionsAsync(store);
        var target = (await SeedAsync(store, workspace, first, "old"))["old"];
        var replacement = (await SeedAsync(store, workspace, second, "new"))["new"];
        var lease = await BegunOmniAsync(store, workspace);
        await RemoveAsync(store, workspace, second, replacement, purged);

        var result = await store.Dreams.CommitAsync(
            lease, Omni(workspace), Finish(DreamPhase.Induction) with { Tombstones = [new(target, replacement, "old")] }, Ct);

        (result.Tombstoned, result.Dropped).ShouldBe((0, 1));
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["old"]);
        (await OmniErrorAsync(store, workspace)).ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.InvalidReference]));
    }

    [Fact]
    public async Task CommitAppliesTheValidTombstonesBesideAnInvalidOne()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "old 1", "old 2", "new 1", "new 2");
        var lease = await BegunOmniAsync(store, workspace);
        await store.Conclusions.TombstoneAsync(workspace, ids["new 1"], Ct);

        var result = await store.Dreams.CommitAsync(
            lease,
            Omni(workspace),
            CardWrite(["IDENTITY: kept"], null, complete: true) with
            {
                Tombstones = [new(ids["old 1"], ids["new 1"], "old 1"), new(ids["old 2"], ids["new 2"], "old 2")],
                CardSourceIds = [ids["new 2"]],
            },
            Ct);

        (result.Tombstoned, result.Dropped).ShouldBe((1, 1));
        result.Card.ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: kept"]);
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["old 1", "new 2"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitLeavesTheCardWhenASourceIsGone(bool purged)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, first, second) = await ArrangeTwoSessionsAsync(store);
        var kept = (await SeedAsync(store, workspace, first, "kept"))["kept"];
        var gone = (await SeedAsync(store, workspace, second, "gone"))["gone"];
        var card = await SetCardAsync(store, workspace, "IDENTITY: before");
        var lease = await BegunOmniAsync(store, workspace);
        await RemoveAsync(store, workspace, second, gone, purged);

        var result = await store.Dreams.CommitAsync(
            lease,
            Omni(workspace),
            CardWrite(["IDENTITY: kept", "IDENTITY: gone"], card.UpdatedAt, complete: true) with { CardSourceIds = [kept, gone] },
            Ct);

        result.CardConflict.ShouldBeFalse();
        result.Card.ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: before"]);
        (await OmniErrorAsync(store, workspace)).ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.InvalidReference]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CardRefreshAroundTheCommitDoesNotBringBackADeletedSource(bool refreshCompletesFirst)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var source = (await SeedAsync(store, workspace, session, "source"))["source"];
        var omni = await BegunOmniAsync(store, workspace);
        await store.Conclusions.TombstoneAsync(workspace, source, Ct);
        // The deletion enqueued a delayed refresh; a manual request makes it due now.
        await store.Dreams.ScheduleAsync(Refresh(workspace), Start, Ct);
        var refresh = await LeaseDreamAsync(store);
        var request = (await store.Dreams.BeginAsync(refresh, Gates, Ct)).Request;
        var write = CardWrite(["IDENTITY: source"], null, complete: true) with { CardSourceIds = [source] };

        if (refreshCompletesFirst)
        {
            await store.Dreams.CommitAsync(refresh, request, Finish(), Ct);
            await store.Dreams.CommitAsync(omni, Omni(workspace), write, Ct);
        }
        else
        {
            await store.Dreams.CommitAsync(omni, Omni(workspace), write, Ct);
            await store.Dreams.CommitAsync(refresh, request, Finish(), Ct);
        }

        (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task CommitKeepsATargetEnrichedSinceItsDeletionWasStaged()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        var ids = await SeedAsync(store, workspace, session, "old", "new");
        var lease = await BegunOmniAsync(store, workspace);
        await AppendFromBobAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(
            derivation, new DerivationChanges(workspace, [], [], [new ConclusionReplacement(ids["old"], "old, in detail", null)]), Ct);

        var result = await store.Dreams.CommitAsync(
            lease, Omni(workspace), Finish(DreamPhase.Induction) with { Tombstones = [new(ids["old"], ids["new"], "old")] }, Ct);

        (result.Tombstoned, result.Dropped).ShouldBe((0, 1));
        (await LiveAsync(store, workspace)).Select(c => c.Content).ShouldBe(["old, in detail", "new"], ignoreOrder: true);
        (await OmniErrorAsync(store, workspace)).ShouldBe(DreamOutcomes.PartialError([DreamPartialReason.InvalidReference]));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A session-scoped dream leased by worker-1, whose item the session's deletion job has since purged while the lease
    /// is still held: the lease row outlives the item it claimed.
    /// </summary>
    private async Task<(IMemoryStore Store, string Workspace, string Session, WorkLease Lease)> PurgedUnderHeldLeaseAsync()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, session: session), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }

        (await ItemsAsync(store, workspace)).ShouldBeEmpty();
        return (store, workspace, session, lease);
    }

    private async Task<IReadOnlyList<DreamItemSnapshot>> ItemsAsync(IMemoryStore store, string workspace) =>
        [.. (await ReadDreamItemsAsync(store)).Where(item => item.WorkUnitKey.Contains($":{workspace}:", StringComparison.Ordinal))];

    /// <summary>A workspace with alice (observing others) and bob as members of one session.</summary>
    private static async Task<(string Workspace, string Session)> ArrangeAsync(IMemoryStore store)
    {
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(
            workspace,
            session,
            null,
            null,
            new Dictionary<string, SessionPeerConfig> { [Alice] = new(ObserveOthers: true), [Bob] = new() },
            Ct);
        return (workspace, session);
    }

    private static DreamRequest Omni(string workspace, DreamTrigger trigger = DreamTrigger.Manual, string? session = null) =>
        new(workspace, DreamType.Omni, Alice, Bob, false, session, trigger);

    private static DreamRequest Refresh(
        string workspace, DreamTrigger trigger = DreamTrigger.Manual, bool rebuild = false, string? session = null) =>
        new(workspace, DreamType.CardRefresh, Alice, Bob, rebuild, session, trigger);

    /// <summary>An unstarted open item of the pair (alice, bob) as the store should hold it.</summary>
    private static DreamItemSnapshot Pending(
        DreamType type, string workspace, DreamTrigger trigger, DateTimeOffset availableAt, string? session = null, bool rebuild = false) =>
        new(WorkUnitKeys.Dream(type, workspace, Alice, Bob), trigger, rebuild, false, DreamItemState.Open, null, availableAt, session, [], []);

    /// <summary>Like <see cref="ArrangeAsync"/>, with a second session of the same members.</summary>
    private static async Task<(string Workspace, string First, string Second)> ArrangeTwoSessionsAsync(IMemoryStore store)
    {
        var (workspace, first) = await ArrangeAsync(store);
        var second = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, second, null, null, Members(Alice, Bob), Ct);
        return (workspace, first, second);
    }

    /// <summary>Thresholds no idle dream can meet.</summary>
    private static DreamGateThresholds Unreachable => new(int.MaxValue, TimeSpan.FromDays(3650), TimeSpan.FromDays(3650));

    private static async Task<WorkLease> LeaseDreamAsync(IMemoryStore store, string owner = "worker-1") =>
        (await AcquireAsync(store, WorkTaskType.Dream, owner)).ShouldNotBeNull();

    /// <summary>A completing commit that changes nothing but may add reasons.</summary>
    private static DreamCommit Finish(DreamPhase? phase = null, params DreamPartialReason[] reasons) =>
        new([], [], null, null, phase, reasons, Complete: true);

    /// <summary>An intermediate commit of one phase.</summary>
    private static DreamCommit Step(
        DreamPhase phase,
        IReadOnlyList<NewConclusion>? created = null,
        IReadOnlyList<DreamTombstone>? tombstoned = null,
        bool complete = false) =>
        new(created ?? [], tombstoned ?? [], null, null, phase, [], complete);

    /// <summary>An explicit conclusion as a deriver states it.</summary>
    private static NewConclusion Told(string content, string? session, string observer = Alice, string observed = Bob) =>
        new(observer, observed, session, ConclusionLevel.Explicit, content, null, [], null);

    /// <summary>A conclusion with sources, as a dream creates it.</summary>
    private static NewConclusion Inferred(string content, ConclusionLevel level, params string[] sources) =>
        new(Alice, Bob, null, level, content, null, sources, null);

    private static Task<IReadOnlyList<MessageRecord>> AppendFromBobAsync(IMemoryStore store, string workspace, string session) =>
        store.Messages.AppendAsync(workspace, session, [new NewMessage(Bob, "news", 5, null, null)], null, [DeriveIntent.Derive], Ct);

    /// <summary>Commits <paramref name="inserts"/> as a deriver would: a message from bob, its leased derivation, its commit.</summary>
    private static async Task DeriveAsync(IMemoryStore store, string workspace, string session, params NewConclusion[] inserts)
    {
        await AppendFromBobAsync(store, workspace, session);
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(workspace, inserts, [], []), Ct);
    }

    /// <summary>Every page of candidates of every workspace (the store may be shared with other tests).</summary>
    private static async Task<IReadOnlyList<DreamCandidatePage>> CandidatePagesAsync(IMemoryStore store, int minNewExplicit, int limit)
    {
        var pages = new List<DreamCandidatePage>();
        long after = 0;
        while (true)
        {
            var page = await store.Dreams.ListCandidatesAsync(minNewExplicit, after, limit, Ct);
            pages.Add(page);
            if (page.NextAfter is not { } next)
            {
                return pages;
            }

            next.ShouldBeGreaterThan(after);
            after = next;
        }
    }

    private static async Task<IReadOnlyList<DreamCandidate>> CandidatesAsync(IMemoryStore store, string workspace, int minNewExplicit) =>
        [.. (await CandidatePagesAsync(store, minNewExplicit, 50)).SelectMany(page => page.Items).Where(c => c.WorkspaceName == workspace)];

    private static async Task<SortedDictionary<string, bool>> PendingByPairAsync(IMemoryStore store, string workspace) =>
        new((await CandidatesAsync(store, workspace, 1)).ToDictionary(c => $"{c.ObserverName}/{c.ObservedName}", c => c.HasPendingDerivation), StringComparer.Ordinal);

    /// <summary>A completed, unstarted item of the pair (alice, bob) available at <see cref="M3ContractTestBase.Start"/>.</summary>
    private static DreamItemSnapshot Ended(DreamType type, string workspace, DreamTrigger trigger, string? error) =>
        Pending(type, workspace, trigger, Start) with { State = DreamItemState.Succeeded, Error = error };

    private static async Task<CollectionRecord> CollectionAsync(IMemoryStore store, string workspace) =>
        (await store.Conclusions.GetCollectionAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull();

    private static async Task<IReadOnlyList<string>> CardEntriesAsync(IMemoryStore store, string workspace) =>
        (await store.PeerCards.GetAsync(workspace, Alice, Bob, Ct)).ShouldNotBeNull().Entries;

    private async Task<IReadOnlyList<DreamItemSnapshot>> OpenDreamsAsync(IMemoryStore store, string workspace) =>
        [.. (await ItemsAsync(store, workspace)).Where(item => item.State == DreamItemState.Open)];

    /// <summary>The error of the completed card refresh that gave up: the one completed item whose error says so.</summary>
    private async Task<string?> RefreshErrorAsync(IMemoryStore store, string workspace) =>
        (await ItemsAsync(store, workspace))
            .Single(item => item.State != DreamItemState.Open && item.Error is { } error
                && (error.Contains("card_cleared", StringComparison.Ordinal) || error.Contains("card_kept", StringComparison.Ordinal)))
            .Error;

    private static Task<PeerCardRecord> SetCardAsync(IMemoryStore store, string workspace, params string[] entries) =>
        store.PeerCards.SetAsync(workspace, Alice, Bob, entries, PeerCardAuthor.Api, Ct);

    /// <summary>A manual omni dream that completes at once, leaving <c>LastDreamAt</c> at the current time.</summary>
    private static async Task DreamOnceAsync(IMemoryStore store, string workspace)
    {
        await store.Dreams.ScheduleAsync(Omni(workspace), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        (await store.Dreams.CommitAsync(lease, Omni(workspace), Finish(DreamPhase.Induction), Ct)).Terminal.ShouldBe(DreamOutcome.Succeeded);
    }

    /// <summary>A snapshot as text, so two snapshots compare by value (lists and the card included).</summary>
    private static string Describe(DreamSnapshot? snapshot) =>
        snapshot is null
            ? "null"
            : $"count={snapshot.NewExplicitCount} lastDream={snapshot.LastDreamAt:O} card={Describe(snapshot.Card)} " +
              $"phases=[{string.Join(',', snapshot.PhasesDone)}] reasons=[{string.Join(',', snapshot.PartialReasons)}]";

    private static string Describe(PeerCardRecord? card) =>
        card is null ? "none" : $"{card.ObserverName}/{card.ObservedName} [{string.Join('|', card.Entries)}] {card.UpdatedAt:O} {card.UpdatedBy}";

    /// <summary>Derives one explicit conclusion of (alice, bob) per content, returning their ids by content.</summary>
    private static async Task<Dictionary<string, string>> SeedAsync(IMemoryStore store, string workspace, string session, params string[] contents)
    {
        await DeriveAsync(store, workspace, session, [.. contents.Select(content => Told(content, session))]);
        return (await LiveAsync(store, workspace)).Where(c => contents.Contains(c.Content)).ToDictionary(c => c.Content, c => c.PublicId);
    }

    private static async Task<IReadOnlyList<ConclusionRecord>> LiveAsync(IMemoryStore store, string workspace) =>
        (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct)).Items;

    /// <summary>Schedules and begins a manual omni dream of (alice, bob).</summary>
    private static async Task<WorkLease> BegunOmniAsync(IMemoryStore store, string workspace) =>
        await BeginAsync(store, Omni(workspace));

    /// <summary>Schedules and begins a manual card refresh of (alice, bob).</summary>
    private static async Task<WorkLease> BegunRefreshAsync(IMemoryStore store, string workspace) =>
        await BeginAsync(store, Refresh(workspace));

    private static async Task<WorkLease> BeginAsync(IMemoryStore store, DreamRequest request)
    {
        (await store.Dreams.ScheduleAsync(request, Start, Ct)).ShouldBe(DreamScheduleResult.Scheduled);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        return lease;
    }

    /// <summary>Runs the due card refresh with a card written under it, so that its own write conflicts.</summary>
    private static async Task ConflictingRefreshAsync(IMemoryStore store, string workspace)
    {
        var lease = await LeaseDreamAsync(store);
        var request = (await store.Dreams.BeginAsync(lease, Gates, Ct)).Request;
        var read = (await SetCardAsync(store, workspace, "IDENTITY: written meanwhile")).UpdatedAt;
        var result = await store.Dreams.CommitAsync(
            lease, request, new DreamCommit([], [], ["IDENTITY: stale"], read.AddTicks(-1), null, [], Complete: true), Ct);
        result.CardConflict.ShouldBeTrue();
    }

    /// <summary>Schedules a deletion refresh and refuses its card write until one attempt is left.</summary>
    private static async Task UpToLastAttemptAsync(IMemoryStore store, FakeTimeProvider clock, string workspace)
    {
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion), Start, Ct);
        for (var run = 0; run < DreamCommit.MaxCardConflictRequeues; run++)
        {
            var (lease, request) = await BegunRefreshAsync(store);
            var result = await store.Dreams.CommitAsync(lease, request, SourceGone(expected: null), Ct);
            result.CardCleared.ShouldBeFalse();
            clock.Advance(DreamDefaults.DeletionRefreshDelay);
        }
    }

    private static async Task<(WorkLease Lease, DreamRequest Request)> BegunRefreshAsync(IMemoryStore store)
    {
        var lease = await LeaseDreamAsync(store);
        return (lease, (await store.Dreams.BeginAsync(lease, Gates, Ct)).Request);
    }

    /// <summary>A card write that is refused because the conclusion it cites does not exist.</summary>
    private static DreamCommit SourceGone(DateTimeOffset? expected) =>
        CardWrite(["IDENTITY: stale"], expected, complete: true) with { CardSourceIds = ["gone"] };

    /// <summary>Tombstones the conclusion, or deletes its whole session, which removes it from storage.</summary>
    private static async Task RemoveAsync(IMemoryStore store, string workspace, string session, string id, bool purged)
    {
        if (!purged)
        {
            await store.Conclusions.TombstoneAsync(workspace, id, Ct);
            return;
        }

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }
    }

    private async Task<string?> OmniErrorAsync(IMemoryStore store, string workspace) =>
        (await ItemsAsync(store, workspace))
            .Single(item => item.WorkUnitKey == WorkUnitKeys.Dream(DreamType.Omni, workspace, Alice, Bob)).Error;

    /// <summary>A commit writing the card, expecting <paramref name="expected"/> (<see langword="null"/>: no card yet).</summary>
    private static DreamCommit CardWrite(IReadOnlyList<string> entries, DateTimeOffset? expected, bool complete) =>
        new([], [], entries, expected, complete ? DreamPhase.Induction : DreamPhase.Deduction, [], complete);

}
