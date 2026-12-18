using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Dreaming;
using Nachos.DataLayer.InMemory;
using Shouldly;
using Reason = Nachos.Core.Dreaming.DreamGateResult.NotDueReason;

namespace Nachos.Core.Tests.Dreaming;

public sealed class DreamGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly DreamOptions Options = new() { MinNewExplicit = 50, IdleMinutes = 60, MinIntervalHours = 8 };
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(8);
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>A candidate that passes every gate by a wide margin.</summary>
    private static readonly DreamCandidate Due = new(
        "ws", "alice", "bob", 80, Now - TimeSpan.FromHours(3), Now - TimeSpan.FromDays(2), Now - TimeSpan.FromDays(3), false);

    [Fact]
    public void AllThreeGatesMustHold()
    {
        DreamGate.Evaluate(Due, Options, Now).ShouldBe(DreamGateResult.Due);

        DreamGate.Evaluate(Due with { NewExplicitCount = 49 }, Options, Now).IsDue.ShouldBeFalse("count gate");
        DreamGate.Evaluate(Due with { LastActivityAt = Now - TimeSpan.FromMinutes(59) }, Options, Now).IsDue.ShouldBeFalse("idle gate");
        DreamGate.Evaluate(Due with { LastDreamAt = Now - TimeSpan.FromHours(7) }, Options, Now).IsDue.ShouldBeFalse("interval gate");
        DreamGate.Evaluate(Due with { LastFailedOmniAt = Now - TimeSpan.FromHours(7) }, Options, Now)
            .IsDue.ShouldBeFalse("interval gate after a dead-lettered dream (D34)");
    }

    [Fact]
    public void PendingDerivationBlocksDue()
    {
        DreamGate.Evaluate(Due with { HasPendingDerivation = true }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.PendingDerivation));
    }

    [Fact]
    public void BoundariesAreInclusive()
    {
        var atEveryBoundary = Due with
        {
            NewExplicitCount = 50,
            LastActivityAt = Now - Idle,
            LastDreamAt = Now - Interval,
            LastFailedOmniAt = Now - Interval,
        };
        DreamGate.Evaluate(atEveryBoundary, Options, Now).ShouldBe(DreamGateResult.Due);

        var tick = TimeSpan.FromTicks(1);
        DreamGate.Evaluate(atEveryBoundary with { LastActivityAt = Now - Idle + tick }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.NotIdle));
        DreamGate.Evaluate(atEveryBoundary with { LastDreamAt = Now - Interval + tick }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
        DreamGate.Evaluate(atEveryBoundary with { LastFailedOmniAt = Now - Interval + tick }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
    }

    [Fact]
    public void NullLastDreamAtPassesIntervalGate()
    {
        DreamGate.Evaluate(Due with { LastDreamAt = null, LastFailedOmniAt = null }, Options, Now).ShouldBe(DreamGateResult.Due);

        // Nulls are ignored, not taken as the latest: the other timestamp still decides.
        DreamGate.Evaluate(Due with { LastDreamAt = null, LastFailedOmniAt = Now - TimeSpan.FromHours(1) }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
        DreamGate.Evaluate(Due with { LastDreamAt = Now - TimeSpan.FromHours(1), LastFailedOmniAt = null }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
    }

    [Fact]
    public void NullLastActivityAtWithPositiveCountIsIdle()
    {
        DreamGate.Evaluate(Due with { LastActivityAt = null, NewExplicitCount = 50 }, Options, Now).ShouldBe(DreamGateResult.Due);
    }

    [Fact]
    public void FirstFailingGateIsNamed()
    {
        var allFail = new DreamCandidate("ws", "alice", "bob", 1, Now, Now, Now, true);

        DreamGate.Evaluate(allFail, Options, Now).ShouldBe(DreamGateResult.NotDue(Reason.PendingDerivation));
        DreamGate.Evaluate(allFail with { HasPendingDerivation = false }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.NotIdle));
        DreamGate.Evaluate(allFail with { HasPendingDerivation = false, LastActivityAt = null }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.CountBelowThreshold));
        DreamGate.Evaluate(allFail with { HasPendingDerivation = false, LastActivityAt = null, NewExplicitCount = 50 }, Options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
    }

    [Fact]
    public void ThresholdsMatchTheOptions()
    {
        var options = new DreamOptions { MinNewExplicit = 7, IdleMinutes = 15, MinIntervalHours = 3 };

        options.ToThresholds().ShouldBe(new DreamGateThresholds(7, TimeSpan.FromMinutes(15), TimeSpan.FromHours(3)));
    }

    /// <summary>
    /// The largest valid intervals reach back past the start of the calendar; the gates compare elapsed time, so they still
    /// evaluate, and a collection with any history is simply not due.
    /// </summary>
    [Fact]
    public void LargestIntervalsEvaluateWithoutOverflow()
    {
        var options = new DreamOptions { MinNewExplicit = 50, IdleMinutes = int.MaxValue, MinIntervalHours = 256_204_778 };

        DreamGate.Evaluate(Due, options, Now).ShouldBe(DreamGateResult.NotDue(Reason.NotIdle));
        DreamGate.Evaluate(Due with { LastActivityAt = DateTimeOffset.MinValue }, options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.NotIdle));
        DreamGate.Evaluate(Due with { LastActivityAt = null }, options, Now).ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
        DreamGate.Evaluate(Due with { LastActivityAt = null, LastDreamAt = null, LastFailedOmniAt = DateTimeOffset.MinValue }, options, Now)
            .ShouldBe(DreamGateResult.NotDue(Reason.WithinInterval));
        DreamGate.Evaluate(Due with { LastActivityAt = null, LastDreamAt = null, LastFailedOmniAt = null }, options, Now)
            .ShouldBe(DreamGateResult.Due);
    }

    /// <summary>The store's recheck of an idle dream (D33) takes the largest valid thresholds without overflowing.</summary>
    [Fact]
    public async Task StoreRecheckTakesTheLargestThresholds()
    {
        var clock = new FakeTimeProvider(Now);
        var store = new InMemoryMemoryStore(clock);
        var options = new DreamOptions { MinNewExplicit = 1, IdleMinutes = int.MaxValue, MinIntervalHours = 256_204_778 };
        await store.Workspaces.GetOrCreateAsync("ws", null, null, Ct);
        await store.Sessions.GetOrCreateAsync(
            "ws", "s", null, null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveOthers: true), ["bob"] = new() },
            Ct);
        await store.Messages.AppendAsync("ws", "s", [new NewMessage("bob", "news", 5, null, null)], null, [DeriveIntent.Derive], Ct);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(
            derivation,
            new DerivationChanges("ws", [new NewConclusion("alice", "bob", "s", ConclusionLevel.Explicit, "bob likes tea", null, [], null)], [], []),
            Ct);

        clock.Advance(TimeSpan.FromHours(2));
        var request = new DreamRequest("ws", DreamType.Omni, "alice", "bob", false, null, DreamTrigger.Idle);
        await store.Dreams.ScheduleAsync(request, clock.GetUtcNow(), Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();

        (await store.Dreams.BeginAsync(lease, options.ToThresholds(), Ct)).Ended.ShouldBe(DreamOutcome.Cancelled);
    }

    /// <summary>
    /// D20 over the real store: conclusions a dream creates never raise <see cref="CollectionRecord.NewExplicitCount"/> or move
    /// <see cref="CollectionRecord.LastActivityAt"/>, so dream output alone never makes the pair due again.
    /// </summary>
    [Fact]
    public async Task DreamGeneratedConclusionsNeverCount()
    {
        var clock = new FakeTimeProvider(Now);
        var store = new InMemoryMemoryStore(clock);
        var options = new DreamOptions { MinNewExplicit = 3, IdleMinutes = 60, MinIntervalHours = 8 };
        await store.Workspaces.GetOrCreateAsync("ws", null, null, Ct);
        await store.Sessions.GetOrCreateAsync(
            "ws", "s", null, null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveOthers: true), ["bob"] = new() },
            Ct);
        await store.Messages.AppendAsync("ws", "s", [new NewMessage("bob", "news", 5, null, null)], null, [DeriveIntent.Derive], Ct);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(
            derivation,
            new DerivationChanges("ws", [new NewConclusion("alice", "bob", "s", ConclusionLevel.Explicit, "bob likes tea", null, [], null)], [], []),
            Ct);
        var derivedAt = clock.GetUtcNow();
        var source = (await store.Conclusions.ListAsync("ws", null, ConclusionOrder.CreatedAt, new PageRequest(Size: 10), Ct)).Items
            .ShouldHaveSingleItem().PublicId;

        clock.Advance(TimeSpan.FromHours(2));
        var request = new DreamRequest("ws", DreamType.Omni, "alice", "bob", false, null, DreamTrigger.Manual);
        await store.Dreams.ScheduleAsync(request, clock.GetUtcNow(), Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        (await store.Dreams.BeginAsync(lease, options.ToThresholds(), Ct)).Ended.ShouldBeNull();
        var deductions = Enumerable.Range(0, 5)
            .Select(i => new NewConclusion("alice", "bob", null, ConclusionLevel.Deductive, $"deduction {i}", null, [source], null))
            .ToList();
        (await store.Dreams.CommitAsync(lease, request, new DreamCommit(deductions, [], null, null, DreamPhase.Deduction, [], false), Ct))
            .Created.ShouldBe(5);

        var candidate = (await store.Dreams.ListCandidatesAsync(1, 0, 10, Ct)).Items.ShouldHaveSingleItem();
        candidate.NewExplicitCount.ShouldBe(1);
        candidate.LastActivityAt.ShouldBe(derivedAt);
        DreamGate.Evaluate(candidate, options, clock.GetUtcNow()).ShouldBe(DreamGateResult.NotDue(Reason.CountBelowThreshold));

        await store.Dreams.CommitAsync(lease, request, new DreamCommit([], [], null, null, DreamPhase.Induction, [], true), Ct);
        (await store.Dreams.ListCandidatesAsync(1, 0, 10, Ct)).Items.ShouldBeEmpty();
        var collection = (await store.Conclusions.GetCollectionAsync("ws", "alice", "bob", Ct)).ShouldNotBeNull();
        collection.NewExplicitCount.ShouldBe(0);
        collection.LastActivityAt.ShouldBe(derivedAt);
    }

    private static Task<WorkLease?> AcquireAsync(InMemoryMemoryStore store, WorkTaskType type) =>
        store.WorkQueue.TryAcquireAsync(
            "worker", new Dictionary<WorkTaskType, WorkBatchPolicy> { [type] = WorkBatchPolicy.Immediate }, TimeSpan.FromMinutes(5), Ct);
}
