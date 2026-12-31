using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Configuration;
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
/// How long what a dream deleted stays restorable, what a user's deletion does to it, and what a deletion's card refresh leaves
/// on the card however it ends. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class DreamHistoryContractTests : DreamRunTestBase
{
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    // Holds nothing to release; static so the class need not be disposable.
    private static readonly DeterministicEmbeddingGenerator Embeddings = new();

    /// <summary>The workspace's conclusions as stored, tombstones included; production code never reads them this way.</summary>
    protected abstract Task<IReadOnlyList<StoredRow>> ReadStoredAsync(IMemoryStore store, string workspace);

    /// <summary>Every dream item the store holds.</summary>
    protected abstract Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store);

    // ---------------------------------------------------------------- the restore window

    [Fact]
    public async Task WhatADreamDeletesIsRestorableForTheRetentionAndLosesItsEmbedding()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var dependent = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [old]);
        await EmbedAsync(w);
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")] });

        var now = w.Clock.GetUtcNow();
        (await RowAsync(w, old)).ShouldBe(new StoredRow(old, now, now + Retention, HasEmbedding: false, Marked: true));
        (await RowAsync(w, dependent)).ShouldBe(new StoredRow(dependent, now, now + Retention, HasEmbedding: false, Marked: true));
        (await RowAsync(w, replacement)).ShouldBe(new StoredRow(replacement, null, null, HasEmbedding: true, Marked: false));
    }

    [Fact]
    public async Task ARestorableRowIsPurgedWhenItsWindowEnds()
    {
        var w = await ArrangeAsync();
        var (old, _) = await SupersedeAsync(w);

        w.Clock.Advance(Retention - TimeSpan.FromSeconds(1));
        (await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct)).ShouldBe(0);
        (await RowAsync(w, old)).RestorableUntil.ShouldNotBeNull();
        w.Clock.Advance(TimeSpan.FromSeconds(1));

        (await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct)).ShouldBe(1);
        (await StoredIdsAsync(w)).ShouldNotContain(old);
    }

    /// <summary>A window shorter than the tombstone retention does not shorten that.</summary>
    [Fact]
    public async Task AShortWindowDoesNotPurgeBeforeTheTombstoneRetention()
    {
        var w = await ArrangeAsync();
        var (old, _) = await SupersedeAsync(w, TimeSpan.FromHours(1));

        w.Clock.Advance(Day - TimeSpan.FromSeconds(1));
        (await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct)).ShouldBe(0);
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        (await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct)).ShouldBe(1);
        (await StoredIdsAsync(w)).ShouldNotContain(old);
    }

    [Fact]
    public async Task WithoutARetentionNothingIsRestorableAndTheRunKeepsNoCard()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        await EmbedAsync(w);

        await DreamAsync(w, Card(null, ("A", replacement)) with
        {
            Tombstones = [Outdated(old, replacement, "old")], HistoryRetention = TimeSpan.Zero,
        });

        (await RowAsync(w, old)).ShouldBe(new StoredRow(old, w.Clock.GetUtcNow(), null, HasEmbedding: false, Marked: true));
        await ShouldKeepNoCardAsync(w, await OnlyRunAsync(w));
        w.Clock.Advance(Day);
        (await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct)).ShouldBe(1);
    }

    /// <summary>The purge of a row takes its links to its own sources with it, so what derives from it cannot stay restorable.</summary>
    [Fact]
    public async Task PurgingARestorableRowRevokesWhatDerivesFromIt()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [old, replacement]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")] });
        w.Clock.Advance(TimeSpan.FromDays(29));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(derived, replacement, "derived")] });
        (await RowAsync(w, derived)).RestorableUntil.ShouldNotBeNull();
        w.Clock.Advance(TimeSpan.FromDays(1));

        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);

        (await StoredIdsAsync(w)).ShouldNotContain(old);
        (await RestorableAsync(w)).ShouldBeEmpty();
    }

    /// <summary>A window that has ended counts as ended before any purge has run: what derives from such a row is not kept.</summary>
    [Fact]
    public async Task ADreamDoesNotKeepWhatDerivesFromARowWhoseWindowHasEnded()
    {
        var w = await ArrangeAsync();
        var (old, kept) = (await TellAsync(w, "old"), await TellAsync(w, "kept"));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [old, kept]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "old")], HistoryRetention = TimeSpan.FromHours(1) });
        w.Clock.Advance(TimeSpan.FromHours(1));

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(derived, kept, "derived")] });

        (await RowAsync(w, old)).RestorableUntil.ShouldBe(w.Clock.GetUtcNow(), "no purge has run");
        var row = await RowAsync(w, derived);
        (row.DeletedAt is not null, row.RestorableUntil).ShouldBe((true, null));
    }

    /// <summary>A dream may delete for good what an earlier, kept deletion derives from: the keeping of that one ends with it.</summary>
    [Fact]
    public async Task ADreamThatDeletesForGoodEndsTheKeepingOfWhatDerivesFromIt()
    {
        var w = await ArrangeAsync();
        var (source, kept) = (await TellAsync(w, "source"), await TellAsync(w, "kept"));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [source, kept]);
        var carols = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [derived]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(derived, kept, "derived")] });
        (await RestorableAsync(w)).ShouldBe([derived, carols], ignoreOrder: true);

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(source, kept, "source")], HistoryRetention = TimeSpan.Zero });

        (await RestorableAsync(w)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- a user's deletion revokes

    /// <summary>By any source, transitively, through live and deleted rows, into another pair.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUserDeletionRevokesEverythingDerivedFromItsRow(bool purged)
    {
        var w = await ArrangeAsync();
        var gone = await TellAsync(w, "gone");
        var kept = await TellAsync(w, "kept", session: null);
        var direct = await TellAsync(w, "direct", ConclusionLevel.Deductive, sources: [gone, kept]);
        var live = await TellAsync(w, "live", ConclusionLevel.Deductive, sources: [gone, kept]);
        var throughLive = await TellAsync(w, "through live", ConclusionLevel.Deductive, sources: [live, kept]);
        var carols = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [direct]);
        var unrelated = await TellAsync(w, "unrelated", session: null);
        await DreamAsync(w, Finish() with
        {
            Tombstones = [Outdated(direct, kept, "direct"), Outdated(throughLive, kept, "through live"), Outdated(unrelated, kept, "unrelated")],
        });
        (await RestorableAsync(w)).ShouldBe([direct, throughLive, carols, unrelated], ignoreOrder: true);

        await RemoveAsync(w, gone, purged);

        (await RestorableAsync(w)).ShouldBe([unrelated]);
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([kept, live], ignoreOrder: true);
        w.Clock.Advance(Day);
        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);
        (await StoredIdsAsync(w)).ShouldBe([kept, live, unrelated], ignoreOrder: true);
    }

    // ---------------------------------------------------------------- a scope's copies

    /// <summary>
    /// A derivation that finds its fact in the scope corroborates that row, so what derives from it is still reached from it
    /// when the session leaves the scope.
    /// </summary>
    [Fact]
    public async Task ACorroboratedScopeCopyKeepsItsPlace_AndItsRemovalRevokesWhatDerivesFromIt()
    {
        var w = await ArrangeScopeAsync();
        var copy = await TellAsync(w, "fact", observer: ScopeObserver);
        var kept = await TellAsync(w, "kept", session: null);
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [copy, kept]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(derived, kept, "derived")] });

        await DeriveForScopeAsync(w, "fact");

        var held = (await LiveAsync(w)).Where(c => c.ObserverName == ScopeObserver).ShouldHaveSingleItem();
        (held.PublicId, held.TimesDerived).ShouldBe((copy, 2));
        (await RowAsync(w, copy)).Marked.ShouldBeFalse();
        (await RestorableAsync(w)).ShouldBe([derived]);

        await LeaveScopeAsync(w);

        (await RestorableAsync(w)).ShouldBeEmpty();
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([kept]);
    }

    /// <summary>
    /// A row that a dream's cascade left restorable in the scope is not a fact the scope holds: the derivation inserts its own,
    /// without a dream's mark. The removal of that one ends the keeping of the other, which has its text.
    /// </summary>
    [Fact]
    public async Task ADerivationDoesNotCorroborateARestorableScopeRow_AndARemovalRevokesTheSameText()
    {
        var w = await ArrangeScopeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var fallen = await TellAsync(w, "fact", observer: ScopeObserver, sources: [old]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")] });
        var before = await RowAsync(w, fallen);
        (before.RestorableUntil is not null, before.Marked).ShouldBe((true, true));

        await DeriveForScopeAsync(w, "fact");

        var inserted = (await LiveAsync(w)).Where(c => c.ObserverName == ScopeObserver).ShouldHaveSingleItem();
        inserted.PublicId.ShouldNotBe(fallen);
        inserted.TimesDerived.ShouldBe(1);
        var row = await RowAsync(w, inserted.PublicId);
        (row.RestorableUntil, row.Marked).ShouldBe((null, false));
        (await RowAsync(w, fallen)).ShouldBe(before);

        await LeaveScopeAsync(w);

        (await RestorableAsync(w)).ShouldBe([old]);
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([replacement]);
    }

    private const string ScopeObserver = "scope.team";

    /// <summary>The world, with its session in the scope that <see cref="ScopeObserver"/> observes for.</summary>
    private async Task<World> ArrangeScopeAsync()
    {
        var w = await ArrangeAsync();
        await w.Store.Scopes.GetOrCreateAsync(w.Name, "team", null, Ct);
        await w.Store.Scopes.AddSessionsAsync(w.Name, "team", [w.Session], Ct);
        return w;
    }

    /// <summary>Commits a derivation of the session that plans to insert the fact for the scope.</summary>
    private static async Task DeriveForScopeAsync(World w, string content)
    {
        await w.Store.Messages.AppendAsync(w.Name, w.Session, [Msg(Bob, "hello")], null, [DeriveIntent.Derive], Ct);
        var lease = (await AcquireAsync(w.Store, WorkTaskType.Representation)).ShouldNotBeNull();
        var fact = new NewConclusion(ScopeObserver, Bob, w.Session, ConclusionLevel.Explicit, content, null, [], null);
        await w.Store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(w.Name, [fact], [], []), Ct);
    }

    private static async Task LeaveScopeAsync(World w)
    {
        await w.Store.Scopes.RemoveSessionsAsync(w.Name, "team", [w.Session], Ct);
        var lease = (await AcquireAsync(w.Store, WorkTaskType.ScopeRemoval)).ShouldNotBeNull();
        (await w.Store.Scopes.PurgeRemovedAsync(lease, 500, Ct)).ShouldBe(ScopeStep.Done);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingAReplacementRevokesTheOldMemoryOnlyWhenDerivedFromIt(bool derived)
    {
        var w = await ArrangeAsync();
        var (kept, replacement) = (await TellAsync(w, "kept"), await TellAsync(w, "new"));
        var old = await TellAsync(w, "old", ConclusionLevel.Deductive, sources: derived ? [replacement, kept] : [kept]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")] });

        await w.Store.Conclusions.TombstoneAsync(w.Name, replacement, Ct);

        (await RestorableAsync(w)).ShouldBe(derived ? [] : [old]);
    }

    /// <summary>A row a dream already deleted can be deleted by the user: that ends its window without moving its deletion time.</summary>
    [Fact]
    public async Task DeletingARestorableRowRevokesItOnce()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        var dependent = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [old]);
        await DreamAsync(w, Card(null, ("A", replacement)) with { Tombstones = [Outdated(old, replacement, "old")] });
        var deletedAt = w.Clock.GetUtcNow();
        w.Clock.Advance(TimeSpan.FromHours(1));

        await w.Store.Conclusions.TombstoneAsync(w.Name, old, Ct);

        (await RestorableAsync(w)).ShouldBeEmpty();
        (await RowAsync(w, old)).DeletedAt.ShouldBe(deletedAt);
        (await RowAsync(w, dependent)).DeletedAt.ShouldBe(deletedAt);
        await ShouldKeepNoCardAsync(w, await OnlyRunAsync(w));
        (await OpenAsync(w)).Select(item => (item.WorkUnitKey, item.Trigger)).ShouldBe(
            [(RefreshKey(w, Alice), DreamTrigger.Deletion), (RefreshKey(w, Carol), DreamTrigger.Deletion)], ignoreOrder: true);

        // Again, it is a tombstone like any other: a no-op, which leaves the run's later card alone.
        await DrainAsync(w);
        await DreamAsync(w, Card((await CardAsync(w)).UpdatedAt, ("B", replacement)));
        await w.Store.Conclusions.TombstoneAsync(w.Name, old, Ct);
        (await OpenAsync(w)).ShouldBeEmpty();
        (await RunsAsync(w))[^1].Card.After.ShouldNotBeNull();
    }

    /// <summary>The user deletes a source first and the dream the derived row later: nothing of it may become restorable.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADreamCannotMakeRestorableWhatDerivesFromADeletedRow(bool purged, bool throughLive)
    {
        var w = await ArrangeAsync();
        var gone = await TellAsync(w, "gone");
        var kept = await TellAsync(w, "kept", session: null);
        var middle = await TellAsync(w, "middle", ConclusionLevel.Deductive, sources: [gone, kept]);
        var leaf = throughLive ? await TellAsync(w, "leaf", ConclusionLevel.Deductive, sources: [middle, kept]) : middle;
        var unrelated = await TellAsync(w, "unrelated", session: null);
        await RemoveAsync(w, gone, purged);

        await DreamAsync(w, Finish() with
        {
            Tombstones = [Outdated(leaf, kept, throughLive ? "leaf" : "middle"), Outdated(unrelated, kept, "unrelated")],
        });

        (await RestorableAsync(w)).ShouldBe([unrelated]);
        (await RowAsync(w, leaf)).DeletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task DeletingAWorkspaceLeavesNothingRestorable()
    {
        var w = await ArrangeAsync();
        var other = await ArrangeAsync(w.Store, w.Clock);
        await SupersedeAsync(w);
        await SupersedeAsync(other);

        await w.Store.Deletion.BeginDeleteSessionAsync(w.Name, w.Session, Ct);
        await w.Store.Deletion.BeginDeleteWorkspaceAsync(w.Name, Ct);
        var target = DeletionTarget.Workspace(w.Name);
        WorkLease? job;
        while ((job = await AcquireAsync(w.Store, WorkTaskType.Deletion)) is not null)
        {
            if (job.WorkUnitKey != target.WorkUnitKey)
            {
                await w.Store.WorkQueue.CompleteAsync(job, Ct);
                continue;
            }

            while (await w.Store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
            {
            }

            await w.Store.Deletion.RemoveAsync(job, target, Ct);
        }

        (await ReadStoredAsync(w.Store, w.Name)).ShouldBeEmpty();
        (await RestorableAsync(other)).Count.ShouldBe(1);
    }

    // ---------------------------------------------------------------- the same text elsewhere in the pair

    /// <summary>
    /// The text a user deletes may also be stored as a conclusion a dream deleted earlier. Every such copy in the pair, whatever
    /// its level, stops being restorable, with all that derives from it; other words, other pairs and live copies are left alone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUserDeletionRevokesTheSameTextOfItsPairAndWhatDerivesFromIt(bool purged)
    {
        const string Text = "likes tea";
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept", session: null);
        var old = await TellAsync(w, Text, session: null);
        var inferred = await TellAsync(w, Text, ConclusionLevel.Deductive, sources: [kept]);
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [old, kept]);
        var carols = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [derived]);
        string[] otherWords = [await TellAsync(w, "enjoys tea", session: null), await TellAsync(w, "Likes tea", session: null), await TellAsync(w, "likes tea ", session: null)];
        var (carolKept, carolSame) = (await TellAsync(w, "kept", null, observer: Carol), await TellAsync(w, Text, null, observer: Carol));
        await DreamAsync(w, Card(null, ("A", kept)) with
        {
            Tombstones =
            [
                Outdated(old, kept, Text), Outdated(inferred, kept, Text), Outdated(derived, kept, "derived"),
                Outdated(otherWords[0], kept, "enjoys tea"), Outdated(otherWords[1], kept, "Likes tea"), Outdated(otherWords[2], kept, "likes tea "),
            ],
        });
        await CommitCarolsAsync(w, await BeginAsync(w, CarolsOmni(w)), Finish() with { Tombstones = [Outdated(carolSame, carolKept, Text)] });
        var told = await TellAsync(w, Text);
        var liveCopy = await TellAsync(w, Text, session: null);
        var onLiveCopy = await TellAsync(w, "on the live copy", ConclusionLevel.Deductive, sources: [liveCopy]);
        (await RestorableAsync(w)).ShouldBe([old, inferred, derived, carols, .. otherWords, carolSame], ignoreOrder: true);

        await RemoveAsync(w, told, purged);

        (await RestorableAsync(w)).ShouldBe([.. otherWords, carolSame], ignoreOrder: true);
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([kept, carolKept, liveCopy, onLiveCopy], ignoreOrder: true);
        await ShouldKeepNoCardAsync(w, await OnlyRunAsync(w));
        (await OpenAsync(w)).Select(item => item.WorkUnitKey).ShouldBe([RefreshKey(w, Alice), RefreshKey(w, Carol)], ignoreOrder: true);
    }

    /// <summary>
    /// Only what the user removes is compared by text: a conclusion that falls with it because it lost its last source is not, so
    /// one a dream deleted with that text, resting on sources of its own, stays restorable.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTextOfAConclusionThatFallsWithADeletedSourceIsNotCompared(bool purged)
    {
        const string Text = "likes tea";
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "source");
        var kept = await TellAsync(w, "kept", session: null);
        var old = await TellAsync(w, Text, ConclusionLevel.Deductive, sources: [kept]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, Text)] });
        var falls = await TellAsync(w, Text, ConclusionLevel.Deductive, sources: [source]);
        var before = await RowAsync(w, old);
        before.RestorableUntil.ShouldNotBeNull();

        await RemoveAsync(w, source, purged);

        (await RowAsync(w, falls)).DeletedAt.ShouldNotBeNull();
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([kept]);
        (await RowAsync(w, old)).ShouldBe(before);
    }

    /// <summary>The first phase of a run deletes one copy of a text, the user deletes the other, and the second phase commits.</summary>
    [Fact]
    public async Task ADeletionBetweenTwoPhasesRevokesTheSameTextTheFirstDeleted()
    {
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept", session: null);
        var (old, told) = (await TellAsync(w, "Y-TEXT", session: null), await TellAsync(w, "Y-TEXT"));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [old, kept]);
        await DreamAsync(w, Card(null, ("Y-TEXT", old)));
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Step(tombstones: [Outdated(old, kept, "Y-TEXT")]));
        (await RestorableAsync(w)).ShouldBe([old]);

        await w.Store.Conclusions.TombstoneAsync(w.Name, told, Ct);
        await CommitAsync(w, lease, Card((await CardAsync(w)).UpdatedAt, ("KEPT", kept)) with { Tombstones = [Outdated(derived, kept, "derived")] });

        (await RowAsync(w, derived)).DeletedAt.ShouldNotBeNull();
        (await RestorableAsync(w)).ShouldBeEmpty();
        await ShouldKeepNoCopyAsync(w);
    }

    /// <summary>The copy the user names may itself be a tombstone with no window; a repeated deletion finds nothing left to end.</summary>
    [Fact]
    public async Task DeletingATombstoneRevokesTheSameTextOnce()
    {
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept");
        var (dead, old) = (await TellAsync(w, "same"), await TellAsync(w, "same"));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(dead, kept, "same")], HistoryRetention = TimeSpan.Zero });
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "same")] });
        (await RestorableAsync(w)).ShouldBe([old]);

        await w.Store.Conclusions.TombstoneAsync(w.Name, dead, Ct);

        (await RestorableAsync(w)).ShouldBeEmpty();
        (await OpenAsync(w)).ShouldHaveSingleItem();
        await DrainAsync(w);
        await w.Store.Conclusions.TombstoneAsync(w.Name, dead, Ct);
        (await OpenAsync(w)).ShouldBeEmpty();
    }

    /// <summary>The end of a window is no user's deletion: another copy of the text keeps its own.</summary>
    [Fact]
    public async Task ThePurgeOfAnEndedWindowLeavesTheSameTextRestorable()
    {
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept");
        var (first, second) = (await TellAsync(w, "same"), await TellAsync(w, "same"));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(first, kept, "same")] });
        w.Clock.Advance(TimeSpan.FromDays(1));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(second, kept, "same")] });
        w.Clock.Advance(Retention - TimeSpan.FromDays(1));

        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);

        (await StoredIdsAsync(w)).ShouldBe([kept, second], ignoreOrder: true);
        (await RestorableAsync(w)).ShouldBe([second]);
    }

    // ---------------------------------------------------------------- card copies

    [Theory]
    [InlineData("conclusion")]
    [InlineData("session")]
    [InlineData("api card write")]
    public async Task AUserChangeRemovesTheCardCopiesOfEveryRunOfThePair(string change)
    {
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept", session: null);
        var unrelated = await TellAsync(w, "unrelated");
        await DreamAsync(w, Card(null, ("A", kept)));
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        var first = (await CardAsync(w)).UpdatedAt;
        await DreamAsync(w, Card(first, ("B", kept)));
        var second = (await CardAsync(w)).UpdatedAt;
        (await RunsAsync(w)).ShouldAllBe(run => run.Card.After != null);

        if (change == "api card write")
        {
            await SetCardAsync(w, "IDENTITY: the user's");
        }
        else
        {
            await RemoveAsync(w, unrelated, purged: change == "session");
        }

        (await RunsAsync(w)).Select(run => run.Card)
            .ShouldBe([new DreamCardHistory(null, null, first), new DreamCardHistory(null, null, second)]);
    }

    /// <summary>A deletion in one pair whose cascade or revocation reaches another also removes that one's copies.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletionReachingAnotherPairRemovesItsCardCopies(bool onlyRevokes)
    {
        var w = await ArrangeAsync();
        var carols = await TellAsync(w, "carol's source", observer: Carol);
        var kept = await TellAsync(w, "kept");
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [carols]);
        await DreamAsync(w, Card(null, ("A", kept)) with { Tombstones = onlyRevokes ? [Outdated(derived, kept, "derived")] : [] });
        (await OnlyRunAsync(w)).Card.After.ShouldNotBeNull();

        await w.Store.Conclusions.TombstoneAsync(w.Name, carols, Ct);

        await ShouldKeepNoCardAsync(w, await OnlyRunAsync(w));
        (await RestorableAsync(w)).ShouldBeEmpty();
    }

    /// <summary>
    /// After the deletion, and before its refresh ends, a dream can still copy a card with an entry that names no source, which
    /// may be the deleted fact. The refresh removes that copy however it ends.
    /// </summary>
    [Theory]
    [InlineData("committed")]
    [InlineData("refused")]
    [InlineData("cancelled")]
    [InlineData("dead-lettered")]
    public async Task ACardCopiedAfterADeletionGoesWhenItsRefreshEnds(string ending)
    {
        var w = await ArrangeAsync();
        var (gone, kept) = (await TellAsync(w, "gone"), await TellAsync(w, "kept"));
        await w.Store.Conclusions.TombstoneAsync(w.Name, gone, Ct);
        await DreamAsync(w, Card(null, ("A", kept), ("GONE", null)));
        (await OnlyRunAsync(w)).Card.After.ShouldNotBeNull();
        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);

        await EndRefreshAsync(w, ending);

        (await OnlyRunAsync(w)).Card.ShouldBe(new DreamCardHistory(null, null, Start));
        (await CardAsync(w)).Entries.ShouldBe(["A", "GONE"], "an entry without recorded sources is kept");
    }

    /// <summary>
    /// A dream replaces a conclusion that cannot be restored, because the user deleted one of its sources: the run keeps no copy
    /// of the card that shows it, since the user's later deletion of the replaced one has nothing left to end.
    /// </summary>
    [Fact]
    public async Task ARunKeepsNoCopyOfAnEntryWhoseConclusionItDeletedForGood()
    {
        var w = await ArrangeAsync();
        var (derived, other, kept) = await EntryOnDerivedAsync(w);

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(derived, kept, "derived")] });

        (await RowAsync(w, derived)).RestorableUntil.ShouldBeNull();
        (await CardAsync(w)).EntrySources["Y-TEXT"].ShouldBe([kept], "the entry follows the replacement");
        var card = (await RunsAsync(w))[^1].Card;
        (card.Before, card.After, card.AfterUpdatedAt is null).ShouldBe((null, null, false));
        await w.Store.Conclusions.TombstoneAsync(w.Name, derived, Ct);
        await ShouldKeepNoCopyAsync(w);
        (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([other, kept], ignoreOrder: true);
    }

    /// <summary>
    /// A conclusion that fell with its last source, not restorable, still has its entry on the card. The user's deletion of it
    /// must take the entry away as one of a live conclusion does, and a repeated one does nothing more.
    /// </summary>
    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public async Task DeletingATombstoneTheCardStillRestsOnRefreshesTheCard(int retentionDays)
    {
        var w = await ArrangeAsync();
        var (derived, other, kept) = await EntryOnDerivedAsync(w);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(other, kept, "other")], HistoryRetention = TimeSpan.FromDays(retentionDays) });
        var fallen = await RowAsync(w, derived);
        (fallen.DeletedAt is not null, fallen.RestorableUntil).ShouldBe((true, null));
        await DrainAsync(w);
        w.Clock.Advance(TimeSpan.FromHours(1));

        await w.Store.Conclusions.TombstoneAsync(w.Name, derived, Ct);
        await w.Store.Conclusions.TombstoneAsync(w.Name, derived, Ct);

        (await RowAsync(w, derived)).ShouldBe(fallen);
        await ShouldKeepNoCopyAsync(w);
        var refresh = (await OpenAsync(w)).ShouldHaveSingleItem();
        (refresh.WorkUnitKey, refresh.Trigger).ShouldBe((RefreshKey(w, Alice), DreamTrigger.Deletion));

        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
        (await EndRefreshAsync(w, "committed")).ShouldBeTrue();
        (await CardAsync(w)).Entries.ShouldBeEmpty();
        await DrainAsync(w);
        await w.Store.Conclusions.TombstoneAsync(w.Name, derived, Ct);
        (await OpenAsync(w)).ShouldBeEmpty();
    }

    /// <summary>
    /// The card has moved on, but copies of earlier dreams still show the entry. They go with the conclusion it rests on, which
    /// falls and is not restorable, so the user's own deletion of it finds nothing left to do.
    /// </summary>
    [Fact]
    public async Task ADreamThatDeletesForGoodRemovesTheCopiesOfThePair()
    {
        var w = await ArrangeAsync();
        var (derived, other, kept) = await EntryOnDerivedAsync(w);
        await DreamAsync(w, Card((await CardAsync(w)).UpdatedAt, ("KEPT", kept)));
        (await RunsAsync(w)).ShouldContain(run => run.Card.Before != null);

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(other, kept, "other")] });

        (await RowAsync(w, derived)).RestorableUntil.ShouldBeNull();
        await ShouldKeepNoCopyAsync(w);
        await w.Store.Conclusions.TombstoneAsync(w.Name, derived, Ct);
        (await OpenAsync(w)).ShouldBeEmpty();
    }

    /// <summary>What a dream deletes for good can fall in another pair, whose copies go then.</summary>
    [Fact]
    public async Task ADreamThatDeletesForGoodRemovesTheCopiesOfEachPairItReaches()
    {
        var w = await ArrangeAsync();
        var (old, kept) = (await TellAsync(w, "old"), await TellAsync(w, "kept"));
        var carols = await TellAsync(w, "carol's", ConclusionLevel.Deductive, Carol, sources: [old]);
        await CommitCarolsAsync(w, await BeginAsync(w, CarolsOmni(w)), Card(null, ("Y-TEXT", carols)));
        (await CarolsRunAsync(w)).Card.After.ShouldNotBeNull();

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "old")], HistoryRetention = TimeSpan.Zero });

        (await RowAsync(w, carols)).DeletedAt.ShouldNotBeNull();
        (await CarolsRunAsync(w)).Card.ShouldBe(new DreamCardHistory(null, null, Start));
    }

    /// <summary>
    /// The retention can be raised after a conclusion was deleted under a shorter one, so runs outlive it. The copies that cite it
    /// go when it is purged, because no later deletion could find them by it; a copy that does not cite it stays.
    /// </summary>
    [Fact]
    public async Task PurgingARowRemovesTheCopiesThatCiteIt()
    {
        var w = await ArrangeAsync();
        var (old, kept) = (await TellAsync(w, "old"), await TellAsync(w, "kept", session: null));
        await DreamAsync(w, Card(null, ("Y-TEXT", old)));
        await DreamAsync(w, Card((await CardAsync(w)).UpdatedAt, ("KEPT", kept)));
        await DreamAsync(w, Card((await CardAsync(w)).UpdatedAt, ("LATER", kept)));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "old")], HistoryRetention = TimeSpan.FromDays(7) });
        w.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);
        (await KeepsACopyAsync()).ShouldBe([true, true, true], "the conclusion is still kept");
        w.Clock.Advance(TimeSpan.FromSeconds(1));

        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);

        (await StoredIdsAsync(w)).ShouldNotContain(old);
        await ShouldKeepNoCopyAsync(w);
        (await KeepsACopyAsync()).ShouldBe([false, false, true]);

        // Of the runs that changed the card, which the last one did not.
        async Task<IEnumerable<bool>> KeepsACopyAsync() =>
            (await RunsAsync(w)).Where(run => run.Card.AfterUpdatedAt is not null).Select(run => run.Card.After is not null);
    }

    /// <summary>The same for a conclusion that stops being restorable because one it derives from is purged.</summary>
    [Fact]
    public async Task PurgingARowRemovesTheCopiesThatCiteWhatDerivesFromIt()
    {
        var w = await ArrangeAsync();
        var (old, kept) = (await TellAsync(w, "old"), await TellAsync(w, "kept", session: null));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [old, kept]);
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "old")], HistoryRetention = TimeSpan.FromDays(7) });
        await DreamAsync(w, Card(null, ("Y-TEXT", derived)));
        await DreamAsync(w, Card((await CardAsync(w)).UpdatedAt, ("KEPT", kept)) with { Tombstones = [Outdated(derived, kept, "derived")] });
        (await RestorableAsync(w)).ShouldBe([old, derived], ignoreOrder: true);
        (await RunsAsync(w)).ShouldContain(run => run.Card.After != null);
        w.Clock.Advance(TimeSpan.FromDays(7));

        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);

        (await RestorableAsync(w)).ShouldBeEmpty();
        await ShouldKeepNoCopyAsync(w);
    }

    /// <summary>
    /// The first phase of a dream makes a conclusion fall, the user deletes it while it is restorable, and the second phase
    /// writes the card: the run did delete it, but may no longer keep the entry that rests on it.
    /// </summary>
    [Fact]
    public async Task ADeletionBetweenTwoPhasesKeepsItsTextOutOfTheRun()
    {
        var w = await ArrangeAsync();
        var (source, kept) = (await TellAsync(w, "source"), await TellAsync(w, "kept", session: null));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [source]);
        await DreamAsync(w, Card(null, ("Y-TEXT", derived)));
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Step(tombstones: [Outdated(source, kept, "source")]));
        (await RestorableAsync(w)).ShouldBe([source, derived], ignoreOrder: true);

        await w.Store.Conclusions.TombstoneAsync(w.Name, derived, Ct);
        await CommitAsync(w, lease, Card((await CardAsync(w)).UpdatedAt, ("KEPT", kept)));

        (await CardAsync(w)).Entries.ShouldBe(["KEPT"]);
        await ShouldKeepNoCopyAsync(w);
    }

    /// <summary>
    /// Another dream writes the card between two of the run's changes, and may have dropped an entry the run's first copy holds:
    /// the run keeps no copy from then on.
    /// </summary>
    [Fact]
    public async Task ARunKeepsNoCopyOnceAnotherDreamWroteTheCardInBetween()
    {
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept");
        await DreamAsync(w, Card(null, ("Y-TEXT", kept)));
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Card((await CardAsync(w)).UpdatedAt, ("Y-TEXT", kept), ("A", kept)) with { Phase = DreamPhase.Deduction, Complete = false });
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        await w.Store.Dreams.CommitAsync(
            await BeginAsync(w, Refresh(w, DreamTrigger.Manual)),
            Refresh(w, DreamTrigger.Manual),
            Card((await CardAsync(w)).UpdatedAt, ("A", kept)) with { Phase = null },
            Ct);
        var before = (await RunsAsync(w)).Single(run => run.CompletedAt is null);
        before.Card.Before.ShouldNotBeNull().Entries.ShouldContain("Y-TEXT", "until the run changes the card again");
        w.Clock.Advance(TimeSpan.FromMinutes(1));

        await CommitAsync(w, lease, Card((await CardAsync(w)).UpdatedAt, ("A", kept), ("B", kept)));

        (await RunsAsync(w)).Single(run => run.Id == before.Id).Card
            .ShouldBe(new DreamCardHistory(null, null, (await CardAsync(w)).UpdatedAt));
    }

    // ---------------------------------------------------------------- a deletion's refresh, however it ends

    [Theory]
    [InlineData("committed")]
    [InlineData("out of budget")]
    [InlineData("left the entry")]
    [InlineData("cancelled")]
    [InlineData("dead-lettered")]
    public async Task ACoveringRefreshThatEndsWithALostEntryDropsOnlyThat(string ending)
    {
        var w = await ArrangeAsync();
        var (gone, kept) = (await TellAsync(w, "gone"), await TellAsync(w, "kept"));
        await DreamAsync(w, Card(null, ("A", gone), ("B", kept)));
        await SetCardAsync(w, "A", "B", "IDENTITY: the user's");
        await w.Store.Conclusions.TombstoneAsync(w.Name, gone, Ct);
        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);

        (await EndRefreshAsync(w, ending)).ShouldBeTrue("the caller logs it");

        var card = await CardAsync(w);
        card.Entries.ShouldBe(["B", "IDENTITY: the user's"]);
        card.EntrySources.Keys.ShouldBe(["B"]);
        var fresh = (await OpenAsync(w)).ShouldHaveSingleItem();
        (fresh.WorkUnitKey, fresh.Trigger, fresh.AvailableAt)
            .ShouldBe((RefreshKey(w, Alice), DreamTrigger.Deletion, w.Clock.GetUtcNow() + DreamDefaults.DeletionRefreshDelay));

        // The fresh refresh ends the same way: nothing is lost any more, so nothing more is dropped or queued.
        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
        (await EndRefreshAsync(w, ending)).ShouldBeFalse();
        (await CardAsync(w)).Entries.ShouldBe(["B", "IDENTITY: the user's"]);
        (await OpenAsync(w)).ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyDeadLetteredRefreshesThatCoverADeletionAreSettledAndOnlyOnce()
    {
        var w = await ArrangeAsync();
        var (gone, kept) = (await TellAsync(w, "gone"), await TellAsync(w, "kept"));
        await w.Store.Dreams.ScheduleAsync(Refresh(w, DreamTrigger.Manual), Start, Ct);
        await FailAsync(w);
        await DreamAsync(w, Card(null, ("A", gone), ("B", kept)));
        (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldBeEmpty("no deletion joined it");

        await w.Store.Conclusions.TombstoneAsync(w.Name, gone, Ct);
        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
        (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldBeEmpty("it is still open");
        await FailAsync(w);
        var item = (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldHaveSingleItem();

        (await w.Store.Dreams.SettleDeadLetteredDeletionRefreshAsync(item, Ct))
            .ShouldBe(new DreamCardClearing(item, w.Name, Alice, Bob, EntriesDropped: 1));

        (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldBeEmpty();
        (await w.Store.Dreams.SettleDeadLetteredDeletionRefreshAsync(item, Ct)).ShouldBeNull();
        (await w.Store.Dreams.SettleDeadLetteredDeletionRefreshAsync(long.MaxValue, Ct)).ShouldBeNull();
        (await OpenAsync(w)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ADeadLetterOfAWorkspaceBeingDeletedIsLeftToItsPurge()
    {
        var w = await ArrangeAsync();
        await w.Store.Conclusions.TombstoneAsync(w.Name, await TellAsync(w, "gone"), Ct);
        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
        await FailAsync(w);
        var item = (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldHaveSingleItem();
        await w.Store.Deletion.BeginDeleteSessionAsync(w.Name, w.Session, Ct);
        await w.Store.Deletion.BeginDeleteWorkspaceAsync(w.Name, Ct);

        (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldBeEmpty();
        (await w.Store.Dreams.SettleDeadLetteredDeletionRefreshAsync(item, Ct)).ShouldBeNull();
    }

    // ---------------------------------------------------------------- at the same time

    /// <summary>
    /// A dream deletes a memory while the user deletes, in another pair, what it derives from. Whichever commits first, nothing
    /// stays restorable and no card copy stays.
    /// </summary>
    [Fact]
    public async Task ADreamAndAUserDeletionAtTheSameTimeLeaveNothingRestorable()
    {
        for (var round = 0; round < 25; round++)
        {
            var w = await ArrangeAsync();
            var source = await TellAsync(w, "source", observer: Carol);
            var kept = await TellAsync(w, "kept", session: null);
            var middle = await TellAsync(w, "middle", ConclusionLevel.Deductive, Carol, sources: [source]);
            var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [middle, kept]);
            var lease = await BeginAsync(w, Omni(w));
            var commit = Card(null, ("A", kept)) with { Tombstones = [Outdated(derived, kept, "derived")] };

            await TogetherAsync(
                () => RetriedAsync(w, () => CommitAsync(w, lease, commit)),
                () => RetriedAsync(w, () => w.Store.Conclusions.TombstoneAsync(w.Name, source, Ct)));

            (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([kept], $"round {round}");
            (await RestorableAsync(w)).ShouldBeEmpty($"round {round}");
        }
    }

    /// <summary>
    /// A dream of another pair deletes what derives from a kept conclusion while the user deletes the same text as that one.
    /// Whichever commits first, neither stays restorable.
    /// </summary>
    [Fact]
    public async Task ADreamAndADeletionOfTheSameTextAtTheSameTimeLeaveNothingRestorable()
    {
        for (var round = 0; round < 25; round++)
        {
            var w = await ArrangeAsync();
            var (kept, carolKept) = (await TellAsync(w, "kept"), await TellAsync(w, "kept", observer: Carol));
            var (old, told) = (await TellAsync(w, "same"), await TellAsync(w, "same"));
            var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, Carol, sources: [old, carolKept]);
            await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "same")] });
            var lease = await BeginAsync(w, CarolsOmni(w));

            await TogetherAsync(
                () => RetriedAsync(w, () => CommitCarolsAsync(w, lease, Finish() with { Tombstones = [Outdated(derived, carolKept, "derived")] })),
                () => RetriedAsync(w, () => w.Store.Conclusions.TombstoneAsync(w.Name, told, Ct)));

            (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([kept, carolKept], ignoreOrder: true, $"round {round}");
            (await RestorableAsync(w)).ShouldBeEmpty($"round {round}");
        }
    }

    /// <summary>
    /// Everything that takes several pairs' locks at once, over two pairs whose conclusions derive from each other's: a dream in
    /// each, a deletion in each, a card write and the purge. All end, and what the users deleted is not restorable.
    /// </summary>
    [Fact]
    public async Task DreamsDeletionsAndPurgesOfLinkedPairsAllFinish()
    {
        for (var round = 0; round < 25; round++)
        {
            var w = await ArrangeAsync();
            var (alices, carols) = (await TellAsync(w, "a"), await TellAsync(w, "c", observer: Carol));
            var (aliceKept, carolKept) = (await TellAsync(w, "ka", session: null), await TellAsync(w, "kc", null, observer: Carol));
            var onCarols = await TellAsync(w, "on c", ConclusionLevel.Deductive, sources: [carols, aliceKept]);
            var onAlices = await TellAsync(w, "on a", ConclusionLevel.Deductive, Carol, sources: [alices, carolKept]);
            var unrelated = await TellAsync(w, "unrelated", session: null);
            var expired = await TellAsync(w, "expired", ConclusionLevel.Deductive, sources: [aliceKept]);
            await DreamAsync(w, Finish() with { Tombstones = [Outdated(expired, aliceKept, "expired")], HistoryRetention = TimeSpan.FromTicks(1) });
            w.Clock.Advance(TimeSpan.FromMinutes(1));
            var aliceDream = await BeginAsync(w, Omni(w));
            var carolDream = await BeginAsync(w, CarolsOmni(w));

            await TogetherAsync(
                () => RetriedAsync(w, () => CommitAsync(w, aliceDream, Finish() with
                {
                    Tombstones = [Outdated(onCarols, aliceKept, "on c"), Outdated(unrelated, aliceKept, "unrelated")],
                })),
                () => RetriedAsync(w, () => CommitCarolsAsync(
                    w, carolDream, Finish() with { Tombstones = [Outdated(onAlices, carolKept, "on a")] })),
                () => RetriedAsync(w, () => w.Store.Conclusions.TombstoneAsync(w.Name, alices, Ct)),
                () => RetriedAsync(w, () => w.Store.Conclusions.TombstoneAsync(w.Name, carols, Ct)),
                () => RetriedAsync(w, () => SetCardAsync(w, "IDENTITY: the user's")),
                () => RetriedAsync(w, () => w.Store.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct)));
            // A purge leaves a pair whose locks it does not get to the next one.
            await w.Store.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct);

            (await LiveAsync(w)).Select(c => c.PublicId).ShouldBe([aliceKept, carolKept], ignoreOrder: true, $"round {round}");
            (await RestorableAsync(w)).ShouldBe([unrelated], $"round {round}");
        }
    }

    // ---------------------------------------------------------------- a restorable row is invisible

    public static TheoryData<string> Reads => new(
        "get", "list", "count", "find exact", "find nearest", "query", "derived from", "pending embeddings",
        "pending count", "representation", "get_recent_conclusions", "search_conclusions");

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task ARestorableRowIsNotRead(string read)
    {
        var w = await ArrangeAsync();
        var kept = await TellAsync(w, "kept tea");
        await EmbedAsync(w);
        var old = await TellAsync(w, "old tea", ConclusionLevel.Deductive, sources: [kept]);
        if (!read.StartsWith("pending", StringComparison.Ordinal))
        {
            await EmbedAsync(w);
        }

        (await SeesAsync(w, read, old, kept)).ShouldBeTrue("the read shows the row while it is live");

        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, kept, "old tea")] });

        (await RestorableAsync(w)).ShouldBe([old]);
        (await SeesAsync(w, read, old, kept)).ShouldBeFalse();
    }

    // ---------------------------------------------------------------- pruning runs

    [Fact]
    public async Task ARunIsPrunedWithItsMarksOnceItIsOldEnough()
    {
        var w = await ArrangeAsync();
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        await DreamAsync(w, Finish() with { Created = [Inferred("derived", replacement)], Tombstones = [Outdated(old, replacement, "old")] });
        w.Clock.Advance(TimeSpan.FromDays(1));
        await DreamAsync(w, Finish() with { Created = [Inferred("later", replacement)] });
        var runs = await RunsAsync(w);

        w.Clock.Advance(Retention - TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
        (await w.Store.Dreams.PruneRunsAsync(Retention, Ct)).ShouldBe(0);
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        (await w.Store.Dreams.PruneRunsAsync(Retention, Ct)).ShouldBe(0, "its deletion is still stored as restorable");
        await w.Store.Conclusions.PurgeTombstonesAsync(Day, Ct);
        (await w.Store.Dreams.PruneRunsAsync(Retention, Ct)).ShouldBe(1);

        (await OnlyRunAsync(w)).Id.ShouldBe(runs[1].Id);
        (await RowAsync(w, await IdOfAsync(w, "derived"))).Marked.ShouldBeFalse();
        (await RowAsync(w, await IdOfAsync(w, "later"))).Marked.ShouldBeTrue();
        (await LiveAsync(w)).Select(c => c.Content).ShouldBe(["new", "derived", "later"], ignoreOrder: true);
    }

    /// <summary>A tombstone that outlives its run (a longer tombstone retention) loses the marks that named it.</summary>
    [Fact]
    public async Task ATombstoneLosesTheMarksOfAPrunedRun()
    {
        var w = await ArrangeAsync();
        var (old, _) = await SupersedeAsync(w, TimeSpan.Zero);

        (await w.Store.Dreams.PruneRunsAsync(TimeSpan.Zero, Ct)).ShouldBe(1);

        (await RowAsync(w, old)).ShouldBe(new StoredRow(old, Start, null, HasEmbedding: false, Marked: false));
    }

    [Fact]
    public async Task ARunThatNeverCompletedIsPrunedByItsStartOnceItsItemIsClosed()
    {
        var w = await ArrangeAsync();
        var source = await TellAsync(w, "a");
        var lease = await BeginAsync(w, Omni(w));
        await CommitAsync(w, lease, Step([Inferred("b", source)]));
        w.Clock.Advance(Retention);

        (await w.Store.Dreams.PruneRunsAsync(Retention, Ct)).ShouldBe(0, "its item is open, so a commit may still continue it");
        await FailAsync(w);
        (await w.Store.Dreams.PruneRunsAsync(Retention, Ct)).ShouldBe(1);

        (await RunsAsync(w)).ShouldBeEmpty();
        (await RowAsync(w, await IdOfAsync(w, "b"))).Marked.ShouldBeFalse();
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Whether <paramref name="read"/> shows <paramref name="old"/>, whose content is "old tea" and whose source is <paramref name="kept"/>.</summary>
    private static async Task<bool> SeesAsync(World w, string read, string old, string kept)
    {
        const string Content = "old tea";
        var store = w.Store;
        var vector = (await Embeddings.GenerateAsync([Content]))[0].Vector;
        return read switch
        {
            "get" => await store.Conclusions.GetAsync(w.Name, old, Ct) is not null,
            "list" => (await LiveAsync(w)).Any(c => c.PublicId == old),
            "count" => (await store.Conclusions.ListAsync(w.Name, null, ConclusionOrder.CreatedAt, new PageRequest(Page: 1, Size: 1), Ct)).Total > 1,
            "find exact" =>
                await store.Conclusions.FindExactAsync(w.Name, Alice, Bob, ConclusionLevel.Deductive, Content, null, Ct) is not null,
            "find nearest" =>
                await store.Conclusions.FindNearestAsync(w.Name, Alice, Bob, ConclusionLevel.Deductive, vector, 2, null, Ct) is not null,
            "query" => (await store.Conclusions.QueryAsync(w.Name, vector, 10, null, null, Ct)).Any(m => m.Conclusion.PublicId == old),
            "derived from" => (await store.Conclusions.ListDerivedFromAsync(w.Name, Alice, Bob, [kept], 10, Ct)).Count > 0,
            "pending embeddings" => (await store.Embeddings.ListPendingAsync(1_000, Ct)).Any(p => p.SourceId == old),
            "pending count" => await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, Ct) > 0,
            "representation" => (await new RepresentationBuilder(store, Embeddings).BuildAsync(
                    w.Name, Alice, Bob, VisibilityPolicy.Unrestricted,
                    new RepresentationQuery(IncludeMostFrequent: true, SearchQuery: Content), Ct))
                .Contains(Content, StringComparison.Ordinal),
            _ => await ToolSeesAsync(w, read, old),
        };
    }

    private static async Task<bool> ToolSeesAsync(World w, string name, string id)
    {
        var tools = new DreamToolset(
            new ConclusionService(w.Store, null, Embeddings),
            new HybridSearchService(w.Store, Options.Create(new NachosOptions()), Embeddings),
            new TiktokenTokenCounter(),
            Embeddings).For(
            DreamAgentLoop.DeductionAgent,
            new DreamAgentContext(Omni(w), null, VisibilityPolicy.Unrestricted),
            new InputBudget(1_000_000),
            []);
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (name == DreamToolNames.SearchConclusions)
        {
            arguments["query"] = "old tea";
        }

        var answer = await tools.Single(tool => tool.Name == name).InvokeAsync(new AIFunctionArguments(arguments));
        return answer.ShouldBeOfType<string>().Contains(id, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ends the pair's due covering refresh as <paramref name="ending"/> says, a dead-lettered one with the reconciler's
    /// clean-up. Returns whether entries were removed from the card.
    /// </summary>
    private static async Task<bool> EndRefreshAsync(World w, string ending)
    {
        if (ending == "dead-lettered")
        {
            await FailAsync(w);
            var item = (await w.Store.Dreams.ListDeadLetteredDeletionRefreshesAsync(10, Ct)).ShouldHaveSingleItem();
            return await w.Store.Dreams.SettleDeadLetteredDeletionRefreshAsync(item, Ct) is not null;
        }

        var lease = (await AcquireAsync(w.Store, WorkTaskType.Dream)).ShouldNotBeNull();
        var begin = await w.Store.Dreams.BeginAsync(lease, Gates, Ct);
        begin.Request.Type.ShouldBe(DreamType.CardRefresh);
        if (ending == "cancelled")
        {
            var cancelled = await w.Store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, Ct);
            cancelled.Outcome.ShouldBe(DreamOutcome.Cancelled);
            return cancelled.CardCleared;
        }

        var card = await CardAsync(w);
        var nothing = Finish() with { Phase = null };
        var commit = ending switch
        {
            "committed" => nothing,
            "out of budget" => nothing with { PartialReasons = [DreamPartialReason.InputBudget] },
            "left the entry" => nothing with { CardEntries = card.Entries, ExpectedCardUpdatedAt = card.UpdatedAt },
            "refused" => nothing with { CardEntries = ["C"], ExpectedCardUpdatedAt = card.UpdatedAt.AddTicks(-1) },
            _ => throw new ArgumentOutOfRangeException(nameof(ending), ending, null),
        };
        return (await w.Store.Dreams.CommitAsync(lease, begin.Request, commit, Ct)).CardCleared;
    }

    /// <summary>Dead-letters the next due dream.</summary>
    private static async Task FailAsync(World w)
    {
        var lease = (await AcquireAsync(w.Store, WorkTaskType.Dream)).ShouldNotBeNull();
        await w.Store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
    }

    /// <summary>Completes every dream due by now or queued by a deletion, without effect.</summary>
    private static async Task DrainAsync(World w)
    {
        w.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
        while (await AcquireAsync(w.Store, WorkTaskType.Dream) is { } lease)
        {
            await w.Store.WorkQueue.CompleteAsync(lease, Ct);
        }
    }

    private static Task TogetherAsync(params Func<Task>[] writes)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var all = writes.Select(write => Task.Run(async () =>
        {
            await start.Task;
            await write();
        })).ToArray();
        start.SetResult();
        return Task.WhenAll(all).WaitAsync(TimeSpan.FromMinutes(2));
    }

    /// <summary>Repeats a write the store reports as transiently failed, as the queue and an API client do.</summary>
    private static async Task RetriedAsync(World w, Func<Task> write)
    {
        const int Attempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await write();
                return;
            }
            catch (Exception failure) when (attempt < Attempts && w.Store.IsTransientFailure(failure))
            {
                await Task.Delay(Random.Shared.Next(20));
            }
        }
    }

    /// <summary>
    /// A card entry "Y-TEXT" resting on a conclusion derived from two, one of which the user then deleted, so that it is live but
    /// can no longer become restorable. The refresh of that deletion is done, and the entry stays.
    /// </summary>
    private static async Task<(string Derived, string OtherSource, string Kept)> EntryOnDerivedAsync(World w)
    {
        var gone = await TellAsync(w, "gone");
        var (other, kept) = (await TellAsync(w, "other", session: null), await TellAsync(w, "kept", session: null));
        var derived = await TellAsync(w, "derived", ConclusionLevel.Deductive, sources: [gone, other]);
        await w.Store.Conclusions.TombstoneAsync(w.Name, gone, Ct);
        await DrainAsync(w);
        await DreamAsync(w, Card(null, ("Y-TEXT", derived)));
        return (derived, other, kept);
    }

    /// <summary>No run of the pair holds a copy that shows "Y-TEXT".</summary>
    private static async Task ShouldKeepNoCopyAsync(World w) =>
        (await RunsAsync(w)).SelectMany(run => new[] { run.Card.Before, run.Card.After }).OfType<DreamCardSnapshot>()
            .SelectMany(copy => copy.Entries).ShouldNotContain("Y-TEXT");

    private static DreamRequest CarolsOmni(World w) => new(w.Name, DreamType.Omni, Carol, Bob, false, null, DreamTrigger.Manual);

    private static Task<DreamCommitResult> CommitCarolsAsync(World w, WorkLease lease, DreamCommit commit) =>
        w.Store.Dreams.CommitAsync(lease, CarolsOmni(w), commit, Ct);

    private static async Task<DreamRunRecord> CarolsRunAsync(World w) =>
        (await w.Store.Dreams.ListRunsAsync(w.Name, Carol, Bob, new PageRequest(), Ct)).Items.ShouldHaveSingleItem();

    private static string RefreshKey(World w, string observer) => WorkUnitKeys.Dream(DreamType.CardRefresh, w.Name, observer, Bob);

    /// <summary>One dream that replaces "old" by "new".</summary>
    private static async Task<(string Old, string Replacement)> SupersedeAsync(World w, TimeSpan? retention = null)
    {
        var (old, replacement) = (await TellAsync(w, "old"), await TellAsync(w, "new"));
        await DreamAsync(w, Finish() with { Tombstones = [Outdated(old, replacement, "old")], HistoryRetention = retention ?? Retention });
        return (old, replacement);
    }

    /// <summary>Embeds everything pending.</summary>
    private static async Task EmbedAsync(World w)
    {
        foreach (var pending in await w.Store.Embeddings.ListPendingAsync(1_000, Ct))
        {
            await w.Store.Embeddings.SaveAsync(pending, (await Embeddings.GenerateAsync([pending.Content]))[0].Vector, "test-model", Ct);
        }
    }

    private async Task<StoredRow> RowAsync(World w, string id) => (await ReadStoredAsync(w.Store, w.Name)).Single(row => row.Id == id);

    private async Task<IEnumerable<string>> StoredIdsAsync(World w) => (await ReadStoredAsync(w.Store, w.Name)).Select(row => row.Id);

    private async Task<IReadOnlyList<string>> RestorableAsync(World w) =>
        [.. (await ReadStoredAsync(w.Store, w.Name)).Where(row => row.RestorableUntil is not null).Select(row => row.Id)];

    /// <summary>The pair's or another's open refreshes; no omni dream is ever left open here.</summary>
    private async Task<IReadOnlyList<DreamItemSnapshot>> OpenAsync(World w) =>
        [.. (await ReadDreamItemsAsync(w.Store)).Where(item => item.State == DreamItemState.Open && item.WorkUnitKey.Contains(w.Name, StringComparison.Ordinal))];

    /// <summary>One conclusion as stored.</summary>
    /// <param name="Marked">Whether it names a dream run or what a run did to it.</param>
    public sealed record StoredRow(string Id, DateTimeOffset? DeletedAt, DateTimeOffset? RestorableUntil, bool HasEmbedding, bool Marked);
}
