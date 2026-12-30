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
/// What a dream leaves behind about itself: one run record per work item that changed something, and the marks on the
/// conclusions it created or deleted. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class DreamRunContractTests : DreamRunTestBase
{
    // ---------------------------------------------------------------- one run per work item

    [Fact]
    public async Task BothPhasesOfAnOmniBelongToOneRun()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var resting = await TellAsync(w, "rests on old", ConclusionLevel.Deductive, sources: [old]);
        var lease = await BeginAsync(w, Omni(w));
        var startedAt = w.Clock.GetUtcNow();
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await CommitAsync(w, lease, Step([Inferred("first", replacement)], [Outdated(old, replacement, "old")]));
        (await OnlyRunAsync(w)).ShouldSatisfyAllConditions(
            run => run.CompletedAt.ShouldBeNull(), run => run.Outcome.ShouldBeNull());
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        await CommitAsync(w, lease, Finish() with { Created = [Inferred("second", replacement)], CardEntries = ["IDENTITY: Bo"] });

        var run = await OnlyRunAsync(w);
        (run.WorkspaceName, run.ObserverName, run.ObservedName, run.Type, run.Trigger, run.StartedAt, run.CompletedAt, run.Outcome)
            .ShouldBe((w.Name, Alice, Bob, DreamType.Omni, DreamTrigger.Manual, startedAt, w.Clock.GetUtcNow(), DreamOutcome.Succeeded));
        run.Card.AfterUpdatedAt.ShouldBe(w.Clock.GetUtcNow());
        var detail = await DetailAsync(w, run);
        detail.Run.Id.ShouldBe(run.Id);
        detail.Created.ShouldBe([Creation(await IdOfAsync(w, "first")), Creation(await IdOfAsync(w, "second"))]);
        detail.Deleted.ShouldBe(
        [
            new DreamRunDeletion(old, Alice, Bob, replacement, DreamDeleteCause.Outdated),
            new DreamRunDeletion(resting, Alice, Bob, null, DreamDeleteCause.Unsupported),
        ]);
    }

    [Fact]
    public async Task ARetryAfterALostLeaseContinuesTheSameRun()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        var lease = await BeginAsync(w, Omni(w));
        var startedAt = w.Clock.GetUtcNow();
        await CommitAsync(w, lease, Step([Inferred("before", source)]));
        w.Clock.Advance(Lease + TimeSpan.FromSeconds(1));

        var resumed = (await AcquireAsync(w.Store, WorkTaskType.Dream, "worker-2")).ShouldNotBeNull();
        (await w.Store.Dreams.BeginAsync(resumed, Gates, Ct)).Ended.ShouldBeNull();
        await CommitAsync(w, resumed, Finish() with { Created = [Inferred("after", source)] });

        var run = await OnlyRunAsync(w);
        run.StartedAt.ShouldBe(startedAt);
        (await DetailAsync(w, run)).Created.ShouldBe([Creation(await IdOfAsync(w, "before")), Creation(await IdOfAsync(w, "after"))]);
    }

    [Fact]
    public async Task EachWorkItemHasItsOwnRun()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        await DreamAsync(w, Finish() with { Created = [Inferred("first", source)] });
        var first = await OnlyRunAsync(w);
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await DreamAsync(w, Finish() with { Created = [Inferred("second", source)] });

        var runs = await RunsAsync(w);
        runs.Select(run => run.StartedAt).ShouldBe([Start, Start.AddMinutes(1)]);
        (await DetailAsync(w, runs[0])).Created.ShouldBe([Creation(await IdOfAsync(w, "first"))]);
        (await DetailAsync(w, runs[1])).Created.ShouldBe([Creation(await IdOfAsync(w, "second"))]);
        runs[0].Id.ShouldBe(first.Id);
    }

    /// <summary>The run records the trigger the item ended up with, not the one it was enqueued with.</summary>
    [Fact]
    public async Task APromotedItemsRunIsManual()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        await w.Store.Dreams.ScheduleAsync(Omni(w, DreamTrigger.Idle), Start, Ct);
        (await w.Store.Dreams.ScheduleAsync(Omni(w), Start, Ct)).ShouldBe(DreamScheduleResult.Promoted);
        var lease = (await AcquireAsync(w.Store, WorkTaskType.Dream)).ShouldNotBeNull();
        await w.Store.Dreams.BeginAsync(lease, Gates, Ct);

        await CommitAsync(w, lease, Finish() with { Created = [Inferred("b", source)] });

        (await OnlyRunAsync(w)).Trigger.ShouldBe(DreamTrigger.Manual);
    }

    // ---------------------------------------------------------------- nothing changed, no run

    public static TheoryData<string> Unchanging => new(
        "nothing", "text changed", "unknown target", "replacement gone", "unsupported", "twin", "stale card", "card source gone");

    [Theory]
    [MemberData(nameof(Unchanging))]
    public async Task ACommitThatChangesNothingRecordsNoRun(string because)
    {
        var w = await ArrangeAsync();
        var (a, b) = (await TellAsync(w, "a"), await TellAsync(w, "b"));
        await TellAsync(w, "twin", ConclusionLevel.Deductive, sources: [a]);
        await SetCardAsync(w, "IDENTITY: the user's");
        var before = await LiveAsync(w);
        var commit = because switch
        {
            "nothing" => Finish(),
            "text changed" => Finish() with { Tombstones = [Outdated(a, b, "not a")] },
            "unknown target" => Finish() with { Tombstones = [Outdated("gone", b, "a")] },
            "replacement gone" => Finish() with { Tombstones = [Outdated(a, "gone", "a")] },
            "unsupported" => Finish() with { Created = [Inferred("c", "gone")] },
            "twin" => Finish() with { Created = [Inferred("twin", a)] },
            "stale card" => Finish() with { CardEntries = ["IDENTITY: Bo"], ExpectedCardUpdatedAt = null },
            "card source gone" => Finish() with
            {
                CardEntries = ["IDENTITY: Bo"], ExpectedCardUpdatedAt = (await CardAsync(w)).UpdatedAt, CardSourceIds = ["gone"],
            },
            _ => throw new ArgumentOutOfRangeException(nameof(because)),
        };

        await DreamAsync(w, commit);

        (await RunsAsync(w)).ShouldBeEmpty();
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe(before.Select(c => c.PublicId));
    }

    [Fact]
    public async Task ARefusedOrDiscardedCommitRecordsNoRun()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        var change = Finish() with { Created = [Inferred("b", source)], CardEntries = ["IDENTITY: Bo"] };
        var lost = await BeginAsync(w, Omni(w, session: w.Session));
        w.Clock.Advance(Lease + TimeSpan.FromSeconds(1));
        var resumed = (await AcquireAsync(w.Store, WorkTaskType.Dream, "worker-2")).ShouldNotBeNull();

        await Should.ThrowAsync<LeaseLostException>(() => CommitAsync(w, lost, change));
        (await RunsAsync(w)).ShouldBeEmpty();
        await w.Store.Deletion.BeginDeleteSessionAsync(w.Name, w.Session, Ct);
        (await CommitAsync(w, resumed, change)).Discarded.ShouldBeTrue();

        (await RunsAsync(w)).ShouldBeEmpty();
    }

    /// <summary>A twin that already lives is not the run's: only rows its commits inserted are.</summary>
    [Fact]
    public async Task OnlyInsertedConclusionsAreMarkedCreated()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        await TellAsync(w, "twin", ConclusionLevel.Deductive, sources: [source]);

        await DreamAsync(w, Finish() with { Created = [Inferred("twin", source), Inferred("fresh", source)] });

        (await DetailAsync(w, await OnlyRunAsync(w))).Created.ShouldBe([Creation(await IdOfAsync(w, "fresh"))]);
    }

    // ---------------------------------------------------------------- how a run ends

    [Theory]
    [InlineData(false, DreamOutcome.Succeeded)]
    [InlineData(true, DreamOutcome.PartiallySucceeded)]
    public async Task ACompletingCommitThatChangesNothingEndsTheRun(bool partial, DreamOutcome outcome)
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Step([Inferred("b", source)]));
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await CommitAsync(w, lease, Finish() with { PartialReasons = partial ? [DreamPartialReason.ToolRoundCap] : [] });

        var run = await OnlyRunAsync(w);
        (run.CompletedAt, run.Outcome).ShouldBe((w.Clock.GetUtcNow(), outcome));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledOrDeadLetteredRunHasNoCompletion(bool deadLettered)
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Step([Inferred("b", source)]));

        if (deadLettered)
        {
            await w.Store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        }
        else
        {
            await w.Store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct);
        }

        var run = await OnlyRunAsync(w);
        (run.CompletedAt, run.Outcome).ShouldBe((null, null));
        (await DetailAsync(w, run)).Created.ShouldHaveSingleItem();
    }

    // ---------------------------------------------------------------- deletions

    [Theory]
    [InlineData(DreamDeleteCause.Outdated)]
    [InlineData(DreamDeleteCause.Superseded)]
    [InlineData(null)]
    public async Task ADeletionKeepsTheReasonTheDreamGave(DreamDeleteCause? reason)
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));

        await DreamAsync(w, Finish() with { Tombstones = [new DreamTombstone(old, replacement, "old") { Reason = reason }] });

        (await DetailAsync(w, await OnlyRunAsync(w))).Deleted.ShouldBe([new DreamRunDeletion(old, Alice, Bob, replacement, reason)]);
    }

    [Fact]
    public async Task ACascadeIntoAnotherPairCarriesTheRunAndKeepsThePair()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var direct = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [old]);
        var transitive = await TellAsync(w, "carol's second", ConclusionLevel.Deductive, Carol, sources: [direct]);

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")] });

        (await DetailAsync(w, await OnlyRunAsync(w))).Deleted.ShouldBe(
        [
            new DreamRunDeletion(old, Alice, Bob, replacement, DreamDeleteCause.Outdated),
            new DreamRunDeletion(direct, Carol, Bob, null, DreamDeleteCause.Unsupported),
            new DreamRunDeletion(transitive, Carol, Bob, null, DreamDeleteCause.Unsupported),
        ]);
        (await w.Store.Dreams.ListRunsAsync(w.Name, Carol, Bob, new PageRequest(), Ct)).Items.ShouldBeEmpty();
    }

    /// <summary>A deletion by the API or a session's purge, with its cascade, is nobody's run.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletionNoDreamMadeIsNotMarked(bool purged)
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        await DreamAsync(w, Finish() with { Created = [Inferred("b", source)] });
        var created = await IdOfAsync(w, "b");

        await RemoveAsync(w, source, purged);

        (await LiveAsync(w)).ShouldBeEmpty("the cascade took the dream's conclusion too");
        var detail = await DetailAsync(w, await OnlyRunAsync(w));
        detail.Created.ShouldBe([Creation(created)]);
        detail.Deleted.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADeletionWhoseReplacementIsNoLongerStoredNamesNone()
    {
        var w = await ArrangeAsync();
        var old = await TellAsync(w, "old", session: null);
        var replacement = await TellAsync(w, "new");
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")] });

        await RemoveAsync(w, replacement, purged: true);

        (await DetailAsync(w, await OnlyRunAsync(w))).Deleted
            .ShouldBe([new DreamRunDeletion(old, Alice, Bob, null, DreamDeleteCause.Outdated)]);
    }

    /// <summary>Without a history the mark changes nothing about a tombstone: no read shows it, and it is purged by age.</summary>
    [Fact]
    public async Task AMarkedTombstoneWithoutAHistoryIsHiddenAndPurgedByAge()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")], HistoryRetention = TimeSpan.Zero });
        (await LiveAsync(w)).Select(c => c.Content).ShouldBe(["new"]);
        var day = TimeSpan.FromHours(24);

        w.Clock.Advance(day - TimeSpan.FromSeconds(1));
        await w.Store.Conclusions.PurgeTombstonesAsync(day, Ct);
        (await DetailAsync(w, await OnlyRunAsync(w))).Deleted.ShouldHaveSingleItem();
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        await w.Store.Conclusions.PurgeTombstonesAsync(day, Ct);

        (await DetailAsync(w, await OnlyRunAsync(w))).Deleted.ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- the card

    [Fact]
    public async Task TheCardIsKeptBeforeTheFirstChangeAndAfterTheLatest()
    {
        var w = await ArrangeAsync();
        var (a, b) = (await TellAsync(w, "a"), await TellAsync(w, "b"));
        await DreamAsync(w, Card(null, ("A", a)));
        var read = (await CardAsync(w)).UpdatedAt;
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        var lease = await BeginAsync(w, Omni(w));

        var middle = (await CommitAsync(w, lease, Card(read, ("A", a), ("M", b)) with { Complete = false })).Card.ShouldNotBeNull();
        await CommitAsync(w, lease, Card(middle.UpdatedAt, ("B", b)));

        var card = (await RunsAsync(w))[1].Card;
        Text(card.Before).ShouldBe($"A={a}");
        Text(card.After).ShouldBe($"B={b}");
        card.AfterUpdatedAt.ShouldBe((await CardAsync(w)).UpdatedAt);
    }

    [Fact]
    public async Task TheFirstCardHasNoCardBeforeIt()
    {
        var w = await ArrangeAsync();
        var a = await TellAsync(w, "a");

        await DreamAsync(w, Card(null, ("A", a)));

        var card = (await OnlyRunAsync(w)).Card;
        card.Before.ShouldBeNull();
        Text(card.After).ShouldBe($"A={a}");
    }

    [Fact]
    public async Task ARunThatLeavesTheCardRecordsNone()
    {
        var w = await ArrangeAsync();
        var a = await TellAsync(w, "a");
        await SetCardAsync(w, "IDENTITY: the user's");

        await DreamAsync(w, Finish() with { Created = [Inferred("b", a)] });

        (await OnlyRunAsync(w)).Card.ShouldBe(DreamCardHistory.Unchanged);
    }

    /// <summary>The dream deletes a source and the card's ids follow the replacement: a change, whether or not it writes the card.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACardWhoseSourceTheRunSupersedesIsKept(bool alsoWrites)
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        await DreamAsync(w, Card(null, ("A", old)));
        var read = (await CardAsync(w)).UpdatedAt;
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await DreamAsync(w, (alsoWrites ? Card(read, ("A", null), ("B", replacement)) : Finish()) with
        {
            Tombstones = [Outdated(old, replacement, "old")],
        });

        var card = (await RunsAsync(w))[1].Card;
        Text(card.Before).ShouldBe($"A={old}");
        Text(card.After).ShouldBe(alsoWrites ? $"A={replacement}|B={replacement}" : $"A={replacement}");
        card.AfterUpdatedAt.ShouldBe((await CardAsync(w)).UpdatedAt);
    }

    /// <summary>What the run itself deleted in an earlier commit does not count as gone in a later one.</summary>
    [Fact]
    public async Task ASourceTheRunItselfDeletedDoesNotDropTheCard()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [old]);
        await DreamAsync(w, Card(null, ("A", derived)));
        var read = (await CardAsync(w)).UpdatedAt;
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Step(tombstones: [Outdated(old, replacement, "old")]));

        await CommitAsync(w, lease, Card(read, ("B", replacement)));

        var card = (await RunsAsync(w))[1].Card;
        Text(card.Before).ShouldBe($"A={derived}");
        Text(card.After).ShouldBe($"B={replacement}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACardWithAnEntryWhoseSourceIsGoneIsNotKept(bool purged)
    {
        var w = await ArrangeAsync();
        var gone = await TellAsync(w, "gone");
        var kept = await TellAsync(w, "kept", session: null);
        await DreamAsync(w, Card(null, ("A", gone), ("B", kept)));
        await RemoveAsync(w, gone, purged);
        var read = (await CardAsync(w)).UpdatedAt;
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await DreamAsync(w, Card(read, ("B", kept)));

        await ShouldKeepNoCardAsync(w, (await RunsAsync(w))[1]);
    }

    /// <summary>A refresh that covers a deletion keeps no card even when no entry lost a source, nor does one a deletion joined.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunThatCoversADeletionKeepsNoCard(bool joined)
    {
        var w = await ArrangeAsync();
        var a = await TellAsync(w, "a");
        await SetCardAsync(w, "IDENTITY: the user's");
        var read = (await CardAsync(w)).UpdatedAt;
        if (joined)
        {
            await w.Store.Dreams.ScheduleAsync(Refresh(w, DreamTrigger.Manual), Start, Ct);
        }

        await w.Store.Dreams.ScheduleAsync(Refresh(w, DreamTrigger.Deletion), Start, Ct);
        var lease = (await AcquireAsync(w.Store, WorkTaskType.Dream)).ShouldNotBeNull();
        await w.Store.Dreams.BeginAsync(lease, Gates, Ct);

        await w.Store.Dreams.CommitAsync(lease, Refresh(w, DreamTrigger.Deletion), Card(read, ("A", a)) with { Phase = null }, Ct);

        var run = await OnlyRunAsync(w);
        (run.Type, run.Trigger).ShouldBe((DreamType.CardRefresh, joined ? DreamTrigger.Manual : DreamTrigger.Deletion));
        await ShouldKeepNoCardAsync(w, run);
    }

    /// <summary>A source of the first snapshot deleted between two commits: the entry left the card, and must leave the run.</summary>
    [Fact]
    public async Task AnEntryDeletedBetweenTwoCommitsDropsTheSnapshotsForGood()
    {
        var w = await ArrangeAsync();
        var (a, b) = (await TellAsync(w, "a"), await TellAsync(w, "b"));
        await DreamAsync(w, Card(null, ("A", a)));
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        var lease = await BeginAsync(w, Omni(w));
        var card = await CardAsync(w);
        card = (await CommitAsync(w, lease, Card(card.UpdatedAt, ("B", b)) with { Complete = false })).Card.ShouldNotBeNull();
        Text((await RunsAsync(w))[1].Card.Before).ShouldBe($"A={a}");
        await w.Store.Conclusions.TombstoneAsync(w.Name, a, Ct);

        card = (await CommitAsync(w, lease, Card(card.UpdatedAt, ("B", b), ("C", b)) with { Complete = false })).Card.ShouldNotBeNull();
        await ShouldKeepNoCardAsync(w, (await RunsAsync(w))[1]);
        await CommitAsync(w, lease, Card(card.UpdatedAt, ("D", b)));

        await ShouldKeepNoCardAsync(w, (await RunsAsync(w))[1]);
    }

    /// <summary>The user rewrites the card between two of the run's writes: the first snapshot may hold what they removed.</summary>
    [Fact]
    public async Task ACardSomeoneElseWroteBetweenTwoChangesIsNotKept()
    {
        var w = await ArrangeAsync();
        var a = await TellAsync(w, "a");
        await SetCardAsync(w, "IDENTITY: secret");
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Card((await CardAsync(w)).UpdatedAt, ("A", a)) with { Complete = false });
        await SetCardAsync(w, "IDENTITY: the user's");

        await CommitAsync(w, lease, Card((await CardAsync(w)).UpdatedAt, ("A", a)));

        await ShouldKeepNoCardAsync(w, await OnlyRunAsync(w));
    }

    /// <summary>The store drops the entries that lost evidence when the refresh keeps failing: a card change, and the run's only one.</summary>
    [Fact]
    public async Task ACardClearedOfLostEntriesIsRecordedWithoutItsText()
    {
        var w = await ArrangeAsync();
        var (a, b) = (await TellAsync(w, "a"), await TellAsync(w, "b"));
        await DreamAsync(w, Card(null, ("A", a), ("B", b)));
        await w.Store.Conclusions.TombstoneAsync(w.Name, a, Ct);
        for (var refusals = 0; refusals <= DreamCommit.MaxCardConflictRequeues; refusals++)
        {
            (await RunsAsync(w)).Count.ShouldBe(1, "a refused refresh changed nothing");
            w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
            var lease = (await AcquireAsync(w.Store, WorkTaskType.Dream)).ShouldNotBeNull();
            var request = (await w.Store.Dreams.BeginAsync(lease, Gates, Ct)).Request;
            var refused = Card((await CardAsync(w)).UpdatedAt, ("stale", "gone")) with { Phase = null };
            await w.Store.Dreams.CommitAsync(lease, request, refused, Ct);
        }

        (await CardAsync(w)).Entries.ShouldBe(["B"]);
        var run = (await RunsAsync(w))[1];
        (run.Type, run.Outcome).ShouldBe((DreamType.CardRefresh, DreamOutcome.PartiallySucceeded));
        await ShouldKeepNoCardAsync(w, run);
        var detail = await DetailAsync(w, run);
        (detail.Created.Count, detail.Deleted.Count).ShouldBe((0, 0));
    }

    // ---------------------------------------------------------------- reading runs

    [Fact]
    public async Task RunsAreListedByStartAndPaged()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        foreach (var content in new[] { "one", "two", "three" })
        {
            await DreamAsync(w, Finish() with { Created = [Inferred(content, source)] });
            w.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        var all = await RunsAsync(w);
        all.Select(run => run.StartedAt).ShouldBe([Start, Start.AddMinutes(1), Start.AddMinutes(2)]);
        var page = await w.Store.Dreams.ListRunsAsync(w.Name, Alice, Bob, new PageRequest(Page: 1, Size: 2, Reverse: true), Ct);

        page.Items.Select(run => run.Id).ShouldBe([all[2].Id, all[1].Id]);
        (page.Total, page.PageNumber, page.Size, page.Pages).ShouldBe((3, 1, 2, 2));
    }

    [Fact]
    public async Task RunsNeverLeaveTheirWorkspaceOrPair()
    {
        var w = await ArrangeAsync();
        var other = await ArrangeAsync(w.Store, w.Clock);
        var source = await TellAsync(w, "a");
        await DreamAsync(w, Finish() with { Created = [Inferred("b", source)] });
        var run = await OnlyRunAsync(w);

        (await w.Store.Dreams.GetRunAsync(other.Name, run.Id, Ct)).ShouldBeNull();
        (await RunsAsync(other)).ShouldBeEmpty();
        (await w.Store.Dreams.GetRunAsync(w.Name, "gone", Ct)).ShouldBeNull();
        foreach (var (observer, observed) in new[] { (Bob, Alice), (Carol, Bob), ("nobody", Bob), (Alice, "nobody") })
        {
            var page = await w.Store.Dreams.ListRunsAsync(w.Name, observer, observed, new PageRequest(), Ct);
            (page.Items.Count, page.Total, page.Pages).ShouldBe((0, 0, 0), $"{observer}/{observed}");
        }

        await Should.ThrowAsync<NotFoundException>(() => w.Store.Dreams.ListRunsAsync(Unique("gone"), Alice, Bob, new PageRequest(), Ct));
        await Should.ThrowAsync<NotFoundException>(() => w.Store.Dreams.GetRunAsync(Unique("gone"), run.Id, Ct));
    }
}
