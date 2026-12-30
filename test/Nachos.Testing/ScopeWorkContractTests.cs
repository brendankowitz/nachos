using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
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
        // The card refresh of the collection that lost conclusions, once it is due.
        clock.Advance(TimeSpan.FromDays(1));
        (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull().Items.ShouldHaveSingleItem();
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

    /// <summary>The scope's count of removals, and the last whose copies are gone: what no read of the store returns yet.</summary>
    protected abstract Task<(long RemovalRevision, long PurgedRevision)> ReadRevisionsAsync(
        IMemoryStore store, string workspace, string scope);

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

    private static async Task<IReadOnlyList<string>> ScopeFactsAsync(IMemoryStore store, string workspace) =>
        [.. (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items
            .Where(conclusion => conclusion.ObserverName == Observer)
            .Select(conclusion => conclusion.Content)
            .Order(StringComparer.Ordinal)];
}
