using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Configuration;
using Nachos.Core.Memory;
using Nachos.Core.Scopes;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>A scope's backfill and removal over one provider, step by step and against what runs beside them.</summary>
public abstract class ScopeWorkContractTests : M3ContractTestBase
{
    private const string Observer = "scope.team";

    [Fact]
    public async Task Backfill_CopiesWhatObservedPeersHoldAboutThemselves_Once()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var other = await NewSessionInAsync(store, workspace);
        await store.Peers.GetOrCreateAsync(workspace, "bob", null, null, Ct);
        await store.Conclusions.InsertAsync(
            workspace,
            [
                Fact("alice", "alice", session, "mine"),
                Fact("alice", "alice", session, "mine"),
                Fact("bob", "bob", session, "bobs"),
                Fact("bob", "alice", session, "seen by bob"),
                Fact("alice", "alice", session, "deduced", ConclusionLevel.Deductive),
                Fact("alice", "alice", other, "elsewhere"),
            ],
            Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        (await RunAsync(store, WorkTaskType.ScopeBackfill)).ShouldBe(ScopeStep.Done);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["bobs", "mine"]);
        var status = (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem();
        (status.State, status.DocsCopied).ShouldBe((ScopeBackfillState.Completed, 2));
    }

    [Fact]
    public async Task Backfill_ResumesAfterALostWorker_AndCopiesEachOnce()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(
            workspace, [Fact("alice", "alice", session, "a"), Fact("alice", "alice", session, "b"), Fact("alice", "alice", session, "c")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();
        (await store.Scopes.BackfillAsync(lease, 1, Ct)).ShouldBe(ScopeStep.More);
        await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);

        (await RunAsync(store, WorkTaskType.ScopeBackfill, batchSize: 1)).ShouldBe(ScopeStep.Done);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["a", "b", "c"]);
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem().DocsCopied.ShouldBe(3);
        await Should.ThrowAsync<LeaseLostException>(() => store.Scopes.BackfillAsync(lease, 1, Ct));
    }

    [Fact]
    public async Task Backfill_WaitsForWhatWasSentBeforeTheJoin_AndSpendsNoAttempt()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await SayAsync(store, workspace, session);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await SayAsync(store, workspace, session);
        var handler = new ScopeBackfillHandler(store, Options.Create(new NachosOptions()));
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();

        var first = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();
        await handler.HandleAsync(first, Ct);
        (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldBeNull();
        await CommitAsync(store, derivation, workspace, Fact("alice", "alice", session, "early"));
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();
        second.Items.ShouldHaveSingleItem().Attempts.ShouldBe(1);
        await handler.HandleAsync(second, Ct);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["early"]);
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem().State.ShouldBe(ScopeBackfillState.Completed);
    }

    [Fact]
    public async Task Removal_TakesWhatCameFromTheSession_AndEverythingDerivedFromIt()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var kept = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, kept], Ct);
        var mine = await store.Conclusions.InsertAsync(workspace, [Fact("alice", "alice", session, "own")], Ct);
        var scoped = await store.Conclusions.InsertAsync(
            workspace, [Fact(Observer, "alice", session, "from left"), Fact(Observer, "alice", kept, "from kept")], Ct);
        var both = await store.Conclusions.InsertAsync(
            workspace,
            [Fact(Observer, "alice", null, "from both", ConclusionLevel.Deductive, scoped[0].PublicId, scoped[1].PublicId)],
            Ct);
        await store.Conclusions.InsertAsync(
            workspace, [Fact(Observer, "alice", null, "from that", ConclusionLevel.Inductive, both[0].PublicId)], Ct);

        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        var (removals, purged) = await ReadRevisionsAsync(store, workspace, "team");
        purged.ShouldBeLessThan(removals);
        (await RunAsync(store, WorkTaskType.ScopeRemoval, batchSize: 1)).ShouldBe(ScopeStep.Done);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["from kept"]);
        (await store.Conclusions.GetAsync(workspace, mine[0].PublicId, Ct)).ShouldNotBeNull();
        (await ReadRevisionsAsync(store, workspace, "team")).ShouldBe((removals, removals));
        // No card refresh for the scope's collection, however long one would have waited.
        clock.Advance(TimeSpan.FromDays(1));
        (await AcquireAsync(store, WorkTaskType.Dream)).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADreamItemOfAScope_EndsAtBeginOrCommit_AndWritesNothing(bool atCommit)
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        var own = (await store.Conclusions.InsertAsync(
            workspace, [Fact("alice", "alice", session, "own"), Fact("alice", "alice", session, "newer")], Ct)).Select(c => c.PublicId).ToList();
        var request = new DreamRequest(workspace, DreamType.Omni, "alice", "alice", false, null, DreamTrigger.Manual);
        await store.Dreams.ScheduleAsync(request, clock.GetUtcNow(), Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        var thresholds = new DreamGateThresholds(1, TimeSpan.Zero, TimeSpan.Zero);
        if (atCommit)
        {
            (await store.Dreams.BeginAsync(lease, thresholds, Ct)).Ended.ShouldBeNull();
        }

        await RetargetOpenDreamItemsAsync(store, Observer);

        if (atCommit)
        {
            var commit = new DreamCommit(
                [new NewConclusion("alice", "alice", null, ConclusionLevel.Deductive, "dreamed", null, [], null)],
                [new DreamTombstone(own[0], own[1], "own")], ["dreamed"], null, DreamPhase.Deduction, [], Complete: true);
            var result = await store.Dreams.CommitAsync(lease, request, commit, Ct);
            (result.Discarded, result.Created, result.Terminal).ShouldBe((true, 0, DreamOutcome.Cancelled));
        }
        else
        {
            var begun = await store.Dreams.BeginAsync(lease, thresholds, Ct);
            (begun.Snapshot, begun.Ended).ShouldBe((null, DreamOutcome.Cancelled));
        }

        (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items
            .Select(conclusion => conclusion.Content).ShouldBe(["own", "newer"], ignoreOrder: true);
        foreach (var observer in new[] { "alice", Observer })
        {
            (await store.PeerCards.GetAsync(workspace, observer, "alice", Ct)).ShouldBeNull();
            (await store.Dreams.ListRunsAsync(workspace, observer, "alice", new PageRequest(), Ct)).Items.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task ASessionBeingDeleted_ShowsNothingInTheScope_AtOnce()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var kept = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, kept], Ct);
        await store.Conclusions.InsertAsync(
            workspace, [Fact(Observer, "alice", session, "leaving"), Fact(Observer, "alice", kept, "staying")], Ct);

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        var view = VisibilityPolicy.ForScope("team").Restrict(null);
        (await store.Conclusions.ListAsync(workspace, view, ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items
            .Select(conclusion => conclusion.Content).ShouldBe(["staying"]);
    }

    [Fact]
    public async Task ARemovalJob_LeavesTheScopeUnsettled_WhileAMemberIsBeingDeleted()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var other = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, other], Ct);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [other], Ct);

        (await RunAsync(store, WorkTaskType.ScopeRemoval)).ShouldBe(ScopeStep.Done);

        var (removal, purged) = await ReadRevisionsAsync(store, workspace, "team");
        purged.ShouldBeLessThan(removal);
    }

    [Fact]
    public async Task ABackfillOfAnEndedMembership_CopiesNothingForTheNewOne()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(workspace, [Fact("alice", "alice", session, "mine")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        var stale = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        (await store.Scopes.BackfillAsync(stale, 100, Ct)).ShouldBe(ScopeStep.Done);

        (await ScopeFactsAsync(store, workspace)).ShouldBeEmpty();
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem()
            .State.ShouldBe(ScopeBackfillState.Pending);
    }

    [Fact]
    public async Task NoDreamIsQueuedOrListedForAScope()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var kept = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, kept], Ct);
        // A collection to start the scan after, then the scope's, so that it would head the next page.
        await store.Peers.GetOrCreateAsync(workspace, "zed", null, null, Ct);
        await store.Conclusions.InsertAsync(workspace, [Fact("zed", "alice", session, "first")], Ct);
        var scoped = await store.Conclusions.InsertAsync(
            workspace, [Fact(Observer, "alice", session, "scoped"), Fact(Observer, "alice", kept, "scoped kept")], Ct);
        var mine = await store.Conclusions.InsertAsync(
            workspace, [Fact("alice", "alice", session, "own"), Fact("alice", "alice", kept, "own kept")], Ct);

        // The scan covers every workspace, so only this one's candidates are asserted.
        var listed = new List<DreamCandidate>();
        for (long? after = 0; after is { } from;)
        {
            var page = await store.Dreams.ListCandidatesAsync(0, from, 100, Ct);
            listed.AddRange(page.Items.Where(candidate => candidate.WorkspaceName == workspace));
            after = page.NextAfter;
        }

        listed.Select(candidate => candidate.ObserverName).ShouldBe(["zed", "alice"]);
        var next = (await store.Dreams.ListCandidatesAsync(0, await CursorAtAsync(store, workspace, "zed"), 1, Ct)).Items;
        var only = next.ShouldHaveSingleItem();
        (only.WorkspaceName, only.ObserverName).ShouldBe((workspace, "alice"));

        var outstanding = await store.WorkQueue.CountOutstandingAsync(workspace, Ct);
        foreach (var (type, trigger) in new[]
                 {
                     (DreamType.Omni, DreamTrigger.Idle), (DreamType.Omni, DreamTrigger.Manual),
                     (DreamType.CardRefresh, DreamTrigger.Manual), (DreamType.CardRefresh, DreamTrigger.Deletion),
                 })
        {
            var request = new DreamRequest(workspace, type, Observer, "alice", false, null, trigger);
            (await store.Dreams.ScheduleAsync(request, clock.GetUtcNow(), Ct)).ShouldBe(DreamScheduleResult.NoOp);
        }

        (await store.WorkQueue.CountOutstandingAsync(workspace, Ct)).ShouldBe(outstanding);

        // A removal from the scope, a user's deletions, and a session's deletion job; each cascade also reaches alice's own.
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        (await RunAsync(store, WorkTaskType.ScopeRemoval)).ShouldBe(ScopeStep.Done);
        await store.Conclusions.TombstoneAsync(workspace, scoped[1].PublicId, Ct);
        await store.Conclusions.TombstoneAsync(workspace, mine[1].PublicId, Ct);
        await store.Conclusions.InsertAsync(workspace, [Fact(Observer, "alice", kept, "scoped again")], Ct);
        await store.Deletion.BeginDeleteSessionAsync(workspace, kept, Ct);
        var deletion = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, kept);
        await store.Deletion.CancelOtherWorkAsync(deletion, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(deletion, target, 100, Ct))
        {
        }

        clock.Advance(TimeSpan.FromDays(1));
        var units = new List<string>();
        while (await AcquireAsync(store, WorkTaskType.Dream) is { } dream)
        {
            units.Add(dream.WorkUnitKey);
        }

        units.ShouldHaveSingleItem().ShouldBe(WorkUnitKeys.Dream(DreamType.CardRefresh, workspace, "alice", "alice"));
    }

    [Fact]
    public async Task AfterARemoval_TheScopeShowsNothingOfTheSession_AndNothingDerivedAndNoCard()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var kept = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, kept], Ct);
        foreach (var (from, content) in new[] { (session, "from left"), (kept, "from kept") })
        {
            await SayAsync(store, workspace, from);
            var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
            await CommitAsync(store, lease, workspace, Fact("alice", "alice", from, content));
        }

        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        while (await RunAsync(store, WorkTaskType.ScopeBackfill) is not null)
        {
        }

        (await RunAsync(store, WorkTaskType.ScopeRemoval)).ShouldBe(ScopeStep.Done);
        clock.Advance(TimeSpan.FromDays(1));
        while (await AcquireAsync(store, WorkTaskType.Dream) is { } dream)
        {
            dream.WorkUnitKey.ShouldNotContain(Observer);
        }

        var view = VisibilityPolicy.ForScope("team");
        var shown = (await store.Conclusions.ListAsync(
            workspace, view.Restrict(null), ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items;
        var only = shown.ShouldHaveSingleItem();
        (only.Content, only.Level).ShouldBe(("from kept", ConclusionLevel.Explicit));
        (await store.PeerCards.GetAsync(workspace, Observer, "alice", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task ARemovalStaysOutstanding_WhileAnotherIsUnfinished()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var other = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, other], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session, other], Ct);

        await RunAsync(store, WorkTaskType.ScopeRemoval);

        var (removals, purged) = await ReadRevisionsAsync(store, workspace, "team");
        purged.ShouldBeLessThan(removals);
        await RunAsync(store, WorkTaskType.ScopeRemoval);
        (await ReadRevisionsAsync(store, workspace, "team")).ShouldBe((removals, removals));
    }

    [Fact]
    public async Task ARemovalDuringABackfill_LeavesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(
            workspace, [Fact("alice", "alice", session, "a"), Fact("alice", "alice", session, "b")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();
        (await store.Scopes.BackfillAsync(lease, 1, Ct)).ShouldBe(ScopeStep.More);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);

        (await store.Scopes.BackfillAsync(lease, 1, Ct)).ShouldBe(ScopeStep.Done);
        (await RunAsync(store, WorkTaskType.ScopeRemoval)).ShouldBe(ScopeStep.Done);

        (await ScopeFactsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionAddedAgainDuringItsRemoval_EndsWithEachFactOnce()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(
            workspace, [Fact("alice", "alice", session, "a"), Fact("alice", "alice", session, "b")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await RunAsync(store, WorkTaskType.ScopeBackfill);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        var removal = (await AcquireAsync(store, WorkTaskType.ScopeRemoval)).ShouldNotBeNull();
        (await store.Scopes.PurgeRemovedAsync(removal, 1, Ct)).ShouldBe(ScopeStep.More);

        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        (await store.Scopes.PurgeRemovedAsync(removal, 1, Ct)).ShouldBe(ScopeStep.Done);
        (await RunAsync(store, WorkTaskType.ScopeBackfill)).ShouldBe(ScopeStep.Done);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["a", "b"]);
        var (removals, purged) = await ReadRevisionsAsync(store, workspace, "team");
        purged.ShouldBe(removals);
    }

    /// <summary>
    /// A derivation is in flight while its session leaves and joins again: whichever of its commit, the removal and the
    /// new backfill is tried first, the scope ends with each fact once.
    /// </summary>
    [Theory]
    [InlineData("commit,removal,backfill")]
    [InlineData("commit,backfill,removal")]
    [InlineData("removal,commit,backfill")]
    [InlineData("removal,backfill,commit")]
    [InlineData("backfill,commit,removal")]
    [InlineData("backfill,removal,commit")]
    public async Task RemovedAndAddedAgainMidBatch_EndsWithEachFactOnce(string order)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(workspace, [Fact("alice", "alice", session, "old")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await RunAsync(store, WorkTaskType.ScopeBackfill);
        await SayAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        foreach (var step in order.Split(','))
        {
            await (step switch
            {
                "commit" => CommitAsync(
                    store, derivation, workspace, Fact("alice", "alice", session, "new"), Fact(Observer, "alice", session, "new")),
                "removal" => RunAsync(store, WorkTaskType.ScopeRemoval),
                _ => RunAsync(store, WorkTaskType.ScopeBackfill),
            });
        }

        await RunAsync(store, WorkTaskType.ScopeBackfill);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["new", "old"]);
        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem().State.ShouldBe(ScopeBackfillState.Completed);
    }

    [Theory]
    [InlineData("commit,removal")]
    [InlineData("removal,commit")]
    public async Task RemovedMidBatch_EndsWithNothing(string order)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(workspace, [Fact("alice", "alice", session, "old")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await RunAsync(store, WorkTaskType.ScopeBackfill);
        await SayAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);

        foreach (var step in order.Split(','))
        {
            await (step == "commit"
                ? CommitAsync(
                    store, derivation, workspace, Fact("alice", "alice", session, "new"), Fact(Observer, "alice", session, "new"))
                : RunAsync(store, WorkTaskType.ScopeRemoval));
        }

        (await ScopeFactsAsync(store, workspace)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingASessionDuringItsScopeWork_LeavesNothingOfIt(bool duringRemoval)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        var kept = await NewSessionInAsync(store, workspace);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session, kept], Ct);
        while (await AcquireAsync(store, WorkTaskType.ScopeBackfill) is { } done)
        {
            (await store.Scopes.BackfillAsync(done, 500, Ct)).ShouldBe(ScopeStep.Done);
        }

        var scoped = await store.Conclusions.InsertAsync(
            workspace, [Fact(Observer, "alice", session, "from deleted"), Fact(Observer, "alice", kept, "from kept")], Ct);
        await store.Conclusions.InsertAsync(
            workspace,
            [Fact(Observer, "alice", null, "from both", ConclusionLevel.Deductive, scoped[0].PublicId, scoped[1].PublicId)],
            Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "team", [session], Ct);
        if (!duringRemoval)
        {
            await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        }

        var type = duringRemoval ? WorkTaskType.ScopeRemoval : WorkTaskType.ScopeBackfill;
        var lease = (await AcquireAsync(store, type)).ShouldNotBeNull();
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var step = duringRemoval
            ? await store.Scopes.PurgeRemovedAsync(lease, 500, Ct)
            : await store.Scopes.BackfillAsync(lease, 500, Ct);
        step.ShouldBe(ScopeStep.Done);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(job, target, 1, Ct))
        {
        }

        await store.Deletion.RemoveAsync(job, target, Ct);

        (await ScopeFactsAsync(store, workspace)).ShouldBe(["from kept"]);
        var (removals, purged) = await ReadRevisionsAsync(store, workspace, "team");
        purged.ShouldBe(removals);
    }

    [Fact]
    public async Task DeletingAMember_IsAnOutstandingRemovalUntilItsPurge()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        var (removals, purged) = await ReadRevisionsAsync(store, workspace, "team");
        purged.ShouldBeLessThan(removals);
    }

    [Fact]
    public async Task ADeadLetteredBackfill_IsReportedFailed()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();

        await store.WorkQueue.FailAsync(lease, "test", TimeSpan.Zero, maxAttempts: 1, Ct);

        (await store.Scopes.ListBackfillsAsync(workspace, "team", Ct)).ShouldHaveSingleItem().State.ShouldBe(ScopeBackfillState.Failed);
    }

    [Fact]
    public async Task BackfillListing_IsCapped_KeepingTheUnfinished()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await SeedAsync(store);
        var sessions = new List<string>();
        for (var index = 0; index <= ScopeRecord.MaxBackfillsListed; index++)
        {
            sessions.Add($"m{index:D4}");
            await store.Sessions.GetOrCreateAsync(workspace, sessions[^1], null, null, null, Ct);
        }

        foreach (var batch in sessions.Chunk(100))
        {
            await store.Scopes.AddSessionsAsync(workspace, "team", batch, Ct);
        }

        // One membership finishes: it is the one left out.
        (await RunAsync(store, WorkTaskType.ScopeBackfill)).ShouldBe(ScopeStep.Done);

        var listed = await store.Scopes.ListBackfillsAsync(workspace, "team", Ct);

        listed.Count.ShouldBe(ScopeRecord.MaxBackfillsListed);
        listed.ShouldAllBe(backfill => backfill.State == ScopeBackfillState.Pending);
        listed.Select(backfill => backfill.SessionName).ShouldBe(listed.Select(b => b.SessionName).Order(StringComparer.Ordinal));
    }

    /// <summary>Makes every open dream item name <paramref name="observer"/> in its stored payload.</summary>
    protected abstract Task RetargetOpenDreamItemsAsync(IMemoryStore store, string observer);

    /// <summary>The scope's count of removals, and the last whose copies are gone: what no read of the store returns yet.</summary>
    protected abstract Task<(long RemovalRevision, long PurgedRevision)> ReadRevisionsAsync(
        IMemoryStore store, string workspace, string scope);

    /// <summary>
    /// A derivation planned before the backfill copied the same fact: whichever writes first, the scope holds it once, and
    /// a commit that finds the copy corroborates it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADerivationAndTheBackfill_GiveTheScopeAFactOnce(bool backfillFirst)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await SeedAsync(store);
        await store.Conclusions.InsertAsync(workspace, [Fact("alice", "alice", session, "a")], Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await SayAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        var planned = Fact(Observer, "alice", session, "a") with
        {
            InternalMetadata = new JsonObject { ["source_message_ids"] = new JsonArray("msg") },
        };

        if (backfillFirst)
        {
            (await RunAsync(store, WorkTaskType.ScopeBackfill)).ShouldBe(ScopeStep.Done);
            await CommitAsync(store, derivation, workspace, planned);
        }
        else
        {
            await CommitAsync(store, derivation, workspace, planned);
            (await RunAsync(store, WorkTaskType.ScopeBackfill)).ShouldBe(ScopeStep.Done);
        }

        var all = (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items;
        var held = all.Where(conclusion => conclusion.ObserverName == Observer).ShouldHaveSingleItem();
        if (backfillFirst)
        {
            held.TimesDerived.ShouldBe(2);
            held.InternalMetadata["source_message_ids"]!.AsArray().Select(id => id!.GetValue<string>()).ShouldBe(["msg"]);
        }
    }

    private static async Task<(string Workspace, string Session)> SeedAsync(IMemoryStore store)
    {
        var (workspace, session) = await NewSessionAsync(store);
        await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        return (workspace, session);
    }

    private static async Task<string> NewSessionInAsync(IMemoryStore store, string workspace)
    {
        var name = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, name, null, null, null, Ct);
        return name;
    }

    private static Task<IReadOnlyList<MessageRecord>> SayAsync(IMemoryStore store, string workspace, string session) =>
        store.Messages.AppendAsync(workspace, session, [Msg("alice", "hello")], null, [DeriveIntent.Derive], Ct);

    private static NewConclusion Fact(
        string observer, string observed, string? session, string content,
        ConclusionLevel level = ConclusionLevel.Explicit, params string[] sources) =>
        new(observer, observed, session, level, content, null, sources, new JsonObject());

    private static Task CommitAsync(IMemoryStore store, WorkLease lease, string workspace, params NewConclusion[] inserts) =>
        store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(workspace, inserts, [], []), Ct);

    // Claims the waiting work of one type, if any, and steps it to its end; work that must wait is released for later.
    private static async Task<ScopeStep?> RunAsync(IMemoryStore store, WorkTaskType type, int batchSize = 500)
    {
        if (await AcquireAsync(store, type) is not { } lease)
        {
            return null;
        }

        ScopeStep step;
        do
        {
            step = type == WorkTaskType.ScopeBackfill
                ? await store.Scopes.BackfillAsync(lease, batchSize, Ct)
                : await store.Scopes.PurgeRemovedAsync(lease, batchSize, Ct);
        }
        while (step == ScopeStep.More);

        if (step == ScopeStep.Waiting)
        {
            await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);
        }

        return step;
    }

    /// <summary>The scan's cursor just past the workspace's candidate of <paramref name="observer"/>.</summary>
    private static async Task<long> CursorAtAsync(IMemoryStore store, string workspace, string observer)
    {
        bool Found(DreamCandidate candidate) => candidate.WorkspaceName == workspace && candidate.ObserverName == observer;
        long after = 0;
        foreach (var size in new[] { 100, 1 })
        {
            while (true)
            {
                var page = await store.Dreams.ListCandidatesAsync(0, after, size, Ct);
                if (page.Items.Any(Found))
                {
                    after = size == 1 ? page.NextAfter.ShouldNotBeNull() : after;
                    break;
                }

                after = page.NextAfter.ShouldNotBeNull();
            }
        }

        return after;
    }

    private static async Task<IReadOnlyList<string>> ScopeFactsAsync(IMemoryStore store, string workspace) =>
        [.. (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items
            .Where(conclusion => conclusion.ObserverName == Observer)
            .Select(conclusion => conclusion.Content)
            .Order(StringComparer.Ordinal)];
}
