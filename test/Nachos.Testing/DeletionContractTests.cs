using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// Deletion acceptance and the write barrier of <see cref="IDeletionStore"/> (spec §13.1), and job listing. The deletion
/// job's purge is <see cref="DeletionPurgeContractTests"/>. A provider's test project derives from this class and
/// supplies the store.
/// </summary>
public abstract class DeletionContractTests : M3ContractTestBase
{
    private const string SessionDeleting = "session is being deleted";
    private const string WorkspaceDeleting = "workspace is being deleted";

    /// <summary>Gates a manual dream ignores.</summary>
    private static readonly DreamGateThresholds Gates = new(2, TimeSpan.FromHours(1), TimeSpan.FromHours(8));

    private static NewConclusion Conclusion(string? session) =>
        new("alice", "bob", session, ConclusionLevel.Explicit, "bob likes tea", null, [], null);

    /// <summary>Every stored dream item (E4), read past the store's public surface.</summary>
    protected abstract Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store);

    [Fact]
    public async Task DeleteSession_Repeat_ReturnsSameJob()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);

        var first = await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var second = await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        first.AlreadyDeleting.ShouldBeFalse();
        second.ShouldBe(first with { AlreadyDeleting = true });
        (await store.Sessions.GetAsync(workspace, session, Ct)).ShouldNotBeNull().State.ShouldBe(LifecycleState.Deleting);
        var lease = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        lease.WorkUnitKey.ShouldBe(WorkUnitKeys.Deletion(workspace, DeletionTargetKind.Session, session));
        var item = lease.Items.ShouldHaveSingleItem();
        item.Id.ShouldBe(first.JobId);
        item.SessionName.ShouldBe(session);
        DeletionPayload.Read(item).ShouldBe(DeletionTarget.Session(workspace, session));
        await Should.ThrowAsync<NotFoundException>(() => store.Deletion.BeginDeleteSessionAsync(workspace, Unique("missing"), Ct));
    }

    [Fact]
    public async Task DeleteWorkspace_ActiveSessions_Conflicts()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);

        await ShouldConflictAsync(() => store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct), "workspace has active sessions");
        (await store.Workspaces.GetAsync(workspace, Ct)).ShouldNotBeNull().State.ShouldBe(LifecycleState.Active);

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var accepted = await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        var repeated = await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        accepted.AlreadyDeleting.ShouldBeFalse();
        repeated.ShouldBe(accepted with { AlreadyDeleting = true });
        (await store.Workspaces.GetAsync(workspace, Ct)).ShouldNotBeNull().State.ShouldBe(LifecycleState.Deleting);
        await ShouldConflictAsync(() => store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct), WorkspaceDeleting);
        await Should.ThrowAsync<NotFoundException>(() => store.Deletion.BeginDeleteWorkspaceAsync(Unique("ws"), Ct));
    }

    /// <summary>Every write the barrier covers (spec §13.1), plus conclusion create, under a deleting session.</summary>
    [Theory]
    [InlineData("append")]
    [InlineData("append with derive")]
    [InlineData("session get-or-create")]
    [InlineData("session update")]
    [InlineData("add peers")]
    [InlineData("set peers")]
    [InlineData("remove peers")]
    [InlineData("set peer config")]
    [InlineData("message metadata update")]
    [InlineData("conclusion create")]
    public async Task WritesUnderDeleting_Throw(string write)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", "bob"), Ct);
        var message = (await store.Messages.AppendAsync(workspace, session, [Msg("bob", "hello")], null, Ct)).Single();
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await ShouldConflictAsync(Write(store, write, workspace, session, message.PublicId), SessionDeleting);

        (await store.Messages.ListAsync(workspace, session, null, new PageRequest(), Ct)).Total.ShouldBe(1);
        (await store.Sessions.ListPeersAsync(workspace, session, new PageRequest(), Ct)).Total.ShouldBe(2);
        (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Total.ShouldBe(0);
    }

    /// <summary>Every write under a deleting workspace, including get-or-create of a new session or peer.</summary>
    [Theory]
    [InlineData("append")]
    [InlineData("session get-or-create")]
    [InlineData("new session get-or-create")]
    [InlineData("peer get-or-create")]
    [InlineData("peer update")]
    [InlineData("workspace get-or-create")]
    [InlineData("workspace update")]
    [InlineData("conclusion create")]
    [InlineData("peer card set")]
    [InlineData("grant add")]
    public async Task WritesUnderDeletingWorkspace_Throw(string write)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", "bob"), Ct);
        var message = (await store.Messages.AppendAsync(workspace, session, [Msg("bob", "hello")], null, Ct)).Single();
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        await ShouldConflictAsync(Write(store, write, workspace, session, message.PublicId), WorkspaceDeleting);

        (await store.Sessions.ListAsync(workspace, null, new PageRequest(), Ct)).Total.ShouldBe(1);
        (await store.Peers.ListAsync(workspace, PeerKind.All, null, new PageRequest(), Ct)).Total.ShouldBe(2);
    }

    private static Func<Task> Write(IMemoryStore store, string write, string workspace, string session, string messageId) => write switch
    {
        "append" => () => store.Messages.AppendAsync(workspace, session, new MessageAppend([Msg("bob", "late")]), Ct),
        "append with derive" => () => store.Messages.AppendAsync(workspace, session, [Msg("bob", "late")], null, [DeriveIntent.Derive], Ct),
        "session get-or-create" => () => store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct),
        "new session get-or-create" => () => store.Sessions.GetOrCreateAsync(workspace, Unique("sess"), null, null, null, Ct),
        "session update" => () => store.Sessions.UpdateAsync(workspace, session, new JsonObject { ["k"] = 1 }, null, Ct),
        "add peers" => () => store.Sessions.AddPeersAsync(workspace, session, Members("carol"), Ct),
        "set peers" => () => store.Sessions.SetPeersAsync(workspace, session, Members("carol"), Ct),
        "remove peers" => () => store.Sessions.RemovePeersAsync(workspace, session, ["alice"], Ct),
        "set peer config" => () => store.Sessions.SetPeerConfigAsync(workspace, session, "alice", new SessionPeerConfig(false, false), Ct),
        "message metadata update" => () => store.Messages.UpdateMetadataAsync(workspace, session, messageId, new JsonObject { ["k"] = 1 }, Ct),
        "conclusion create" => () => store.Conclusions.InsertAsync(workspace, [Conclusion(session)], Ct),
        "peer get-or-create" => () => store.Peers.GetOrCreateAsync(workspace, "carol", null, null, Ct),
        "peer update" => () => store.Peers.UpdateAsync(workspace, "alice", new JsonObject { ["k"] = 1 }, null, Ct),
        "workspace get-or-create" => () => store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct),
        "workspace update" => () => store.Workspaces.UpdateAsync(workspace, new JsonObject { ["k"] = 1 }, null, Ct),
        "peer card set" => () => store.PeerCards.SetAsync(workspace, "alice", "bob", ["likes tea"], PeerCardAuthor.Api, Ct),
        "grant add" => () => store.Grants.AddAsync(new GrantRecord(Unique("object"), workspace, GrantRoles.Workspace), Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(write), write, "Unknown write."),
    };

    [Fact]
    public async Task SearchAndEmbeddingBacklog_ExcludeResourcesBeingDeleted()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, deleting) = await NewSessionAsync(store);
        var kept = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, kept, null, null, null, Ct);
        var embedded = new Dictionary<(string, int), float[]>();
        foreach (var session in new[] { deleting, kept })
        {
            var message = (await store.Messages.AppendAsync(
                workspace, session, new MessageAppend([Msg("bob", $"apple in {session}")], Chunks: [["apple", "pending"]]), Ct)).Single();
            embedded[(message.PublicId, 0)] = Vector(0);
        }

        await EmbedChunksAsync(store, embedded);
        var request = new MessageSearchRequest(workspace, new MessageSearchScope.Workspace(), null);
        var perspective = request with { Scope = new MessageSearchScope.PeerPerspective("bob") };
        var countBefore = await store.Embeddings.CountPendingAsync(Ct);

        await store.Deletion.BeginDeleteSessionAsync(workspace, deleting, Ct);

        foreach (var scoped in new[] { request, perspective, request with { Scope = new MessageSearchScope.Session(deleting) } })
        {
            var lexical = await store.Search.LexicalAsync(scoped, ["apple"], 10, Ct);
            var vector = await store.Search.VectorAsync(scoped, Vector(0), 10, null, Ct);
            lexical.Concat(vector).ShouldAllBe(hit => hit.Message.SessionName == kept);
        }

        var pending = (await store.Embeddings.ListPendingAsync(100_000, Ct)).Where(p => p.WorkspaceName == workspace).ToList();
        pending.Count.ShouldBe(1);
        (await store.Embeddings.CountPendingAsync(Ct)).ShouldBe(countBefore - 1);

        await store.Deletion.BeginDeleteSessionAsync(workspace, kept, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        (await store.Search.LexicalAsync(request, ["apple"], 10, Ct)).ShouldBeEmpty();
        (await store.Search.VectorAsync(request, Vector(0), 10, null, Ct)).ShouldBeEmpty();
        (await store.Embeddings.ListPendingAsync(100_000, Ct)).ShouldNotContain(p => p.WorkspaceName == workspace);
    }

    [Fact]
    public async Task DeletingWorkspace_ItsPendingConclusions_LeaveTheEmbeddingBacklog()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, "bob", null, null, Ct);
        await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion("alice", "bob", null, ConclusionLevel.Explicit, "bob likes tea", null, [], null)], Ct);
        (await store.Embeddings.ListPendingAsync(100_000, Ct))
            .ShouldContain(p => p.WorkspaceName == workspace && p.Kind == PendingEmbeddingKind.Conclusion);
        var countBefore = await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, Ct);

        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        (await store.Embeddings.ListPendingAsync(100_000, Ct)).ShouldNotContain(p => p.WorkspaceName == workspace);
        (await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, Ct)).ShouldBe(countBefore - 1);
    }

    [Fact]
    public async Task WorkerCommitsUnderDeleting_AreDiscardedAndCompleted()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(
            workspace, session, new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveOthers: true) }, Ct);
        var messages = await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend(
                [.. Enumerable.Range(0, 20).Select(i => Msg("bob", $"m{i}"))],
                Derive: [.. Enumerable.Repeat(DeriveIntent.Derive, 20)],
                Summary: new SummaryIntent(20, 60)),
            Ct);
        var summaryLease = (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull();
        var derivationLease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        await store.Summaries.SaveAsync(
            summaryLease, workspace, session, [new NewSummary(SummaryKind.Short, "late", messages[19].PublicId, 20, 1)], Ct);
        await store.Conclusions.CommitDerivationAsync(
            derivationLease, new DerivationChanges(workspace, [Conclusion(session)], [], []), Ct);

        (await store.Summaries.ListAsync(workspace, session, Ct)).ShouldBeEmpty();
        (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Total.ShouldBe(0);
        await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.RenewAsync(summaryLease, Lease, Ct));
        await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.RenewAsync(derivationLease, Lease, Ct));
        (await store.WorkQueue.GetStatusAsync(workspace, null, null, session, Ct)).Totals.Completed.ShouldBe(2);
    }

    [Fact]
    public async Task ListJobs_ShowsDeletionsWithStatus_Paged()
    {
        var (store, clock) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        var sessions = new[] { Unique("sess"), Unique("sess"), Unique("sess") };
        foreach (var session in sessions)
        {
            await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
            await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var lease = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        await store.WorkQueue.FailAsync(lease, "boom", TimeSpan.Zero, maxAttempts: 1, Ct);
        var inProgress = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();

        var page = await store.Deletion.ListJobsAsync(workspace, new PageRequest(1, 2), Ct);

        page.Total.ShouldBe(3);
        page.Pages.ShouldBe(2);
        page.Items.Select(job => job.Target).ShouldBe([DeletionTarget.Session(workspace, sessions[0]), DeletionTarget.Session(workspace, sessions[1])]);
        page.Items[0].ShouldBe(new JobRecord(
            lease.Items[0].Id, WorkTaskType.Deletion, DeletionTarget.Session(workspace, sessions[0]), JobStatus.DeadLettered, 1, "boom", Start, Start.AddSeconds(3)));
        page.Items[1].Status.ShouldBe(JobStatus.InProgress);
        page.Items[1].Id.ShouldBe(inProgress.Items[0].Id);
        var last = (await store.Deletion.ListJobsAsync(workspace, new PageRequest(1, 1, Reverse: true), Ct)).Items.Single();
        last.Status.ShouldBe(JobStatus.Pending);
        last.Attempts.ShouldBe(0);
        last.Error.ShouldBeNull();
        last.CompletedAt.ShouldBeNull();
        (await store.Deletion.ListJobsAsync(await NewWorkspaceAsync(store), new PageRequest(), Ct)).Items.ShouldBeEmpty();
        await Should.ThrowAsync<NotFoundException>(() => store.Deletion.ListJobsAsync(Unique("ws"), new PageRequest(), Ct));
    }

    /// <summary>A purge's tombstones cascade to the fixpoint (D11, D38): a chain of derived conclusions falls together.</summary>
    [Fact]
    public async Task DerivedOfDerivedChainTombstonesToFixpoint()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session));
        var elsewhere = await AddAsync(store, workspace, Told("bob likes jazz", session: null));
        var first = await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        var second = await AddAsync(store, workspace, Inferred("bob owns a kettle", first.PublicId));
        var third = await AddAsync(store, workspace, Inferred("bob boils water daily", second.PublicId));
        var survivor = await AddAsync(store, workspace, Inferred("bob has routines", third.PublicId, elsewhere.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await RunSessionJobAsync(store, workspace, session, batchSize: 1);

        foreach (var gone in new[] { stated, first, second, third })
        {
            (await store.Conclusions.GetAsync(workspace, gone.PublicId, Ct)).ShouldBeNull(gone.Content);
        }

        (await store.Conclusions.GetAsync(workspace, survivor.PublicId, Ct)).ShouldNotBeNull("one of its sources is still live");
        (await store.Conclusions.GetAsync(workspace, elsewhere.PublicId, Ct)).ShouldNotBeNull();
    }

    /// <summary>
    /// One delayed, unscoped deletion refresh per pair whose conclusions the purge tombstoned (D11), however many fell in
    /// it; a pair the purge did not touch gets none.
    /// </summary>
    [Fact]
    public async Task PurgeEnqueuesOneDelayedCardRefreshPerPair()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var aboutBob = await AddAsync(store, workspace, Told("bob likes tea", session));
        var aboutAlice = await AddAsync(store, workspace, Told("alice likes jazz", session, "bob", "alice"));
        var carolKnows = await AddAsync(store, workspace, Told("bob likes rain", session: null, "carol", "bob"));
        await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", aboutBob.PublicId));
        await AddAsync(store, workspace, Inferred("bob owns a teapot", aboutBob.PublicId));
        await AddAsync(store, workspace, InferredFor("alice enjoys music", "bob", "alice", aboutAlice.PublicId));
        var carolInferred = await AddAsync(store, workspace, InferredFor("bob owns boots", "carol", "bob", carolKnows.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await RunSessionJobAsync(store, workspace, session);

        (await DreamItemsAsync(store, workspace)).ShouldBe(
            [DeletionRefresh(workspace, "alice", "bob"), DeletionRefresh(workspace, "bob", "alice")], ignoreOrder: true);
        (await store.Conclusions.GetAsync(workspace, carolInferred.PublicId, Ct)).ShouldNotBeNull();
    }

    /// <summary>
    /// D11: the purge refreshes the pair of each conclusion it removes, even one that nothing derives from, once per pair
    /// however many batches remove from it; a pair it removed nothing from gets none.
    /// </summary>
    [Fact]
    public async Task PurgeOfFactsWithoutDependentsRefreshesTheirOwnPair()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        await AddAsync(store, workspace, Told("bob likes tea", session));
        await AddAsync(store, workspace, Told("bob likes rain", session));
        await AddAsync(store, workspace, Told("bob likes boots", session: null, "carol", "bob"));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await RunSessionJobAsync(store, workspace, session, batchSize: 1);

        (await DreamItemsAsync(store, workspace)).ShouldBe([DeletionRefresh(workspace, "alice", "bob")]);
    }

    /// <summary>
    /// D28: the purge reads its workspace's lifecycle under the admission it holds and enqueues nothing once the workspace
    /// is being deleted (its own job removes the workspace's work anyway). Guard.
    /// </summary>
    [Fact]
    public async Task PurgeEnqueuesNothingForAWorkspaceBeingDeleted()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session));
        var derived = await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }

        (await store.Conclusions.GetAsync(workspace, derived.PublicId, Ct)).ShouldBeNull("the purge still tombstones");
        (await DreamItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    /// <summary>D28: a session purge never fails because its workspace is being deleted.</summary>
    [Fact]
    public async Task PurgeDoesNotThrowConflictWhenWorkspaceDeleting()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session));
        await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        for (var batch = 0; await store.Deletion.PurgeBatchAsync(job, target, 1, Ct); batch++)
        {
            batch.ShouldBeLessThan(50);
        }

        await store.Deletion.RemoveAsync(job, target, Ct);
        (await store.Sessions.GetAsync(workspace, session, Ct)).ShouldBeNull();
    }

    /// <summary>D26: the deletion refresh is unscoped, whatever session's purge enqueued it.</summary>
    [Fact]
    public async Task PurgeRefreshItemHasNullSessionId()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session));
        await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await RunSessionJobAsync(store, workspace, session);

        var refresh = (await DreamItemsAsync(store, workspace)).ShouldHaveSingleItem();
        refresh.Trigger.ShouldBe(DreamTrigger.Deletion);
        refresh.SessionName.ShouldBeNull();
    }

    /// <summary>Every batch that tombstones in a pair enqueues again; the pending dedupe keeps the first item (D5).</summary>
    [Fact]
    public async Task RepeatedBatchesCoalesceOnePendingRefresh()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var derived = new List<ConclusionRecord>();
        foreach (var content in new[] { "bob likes tea", "bob likes rain", "bob likes cats" })
        {
            var stated = await AddAsync(store, workspace, Told(content, session));
            derived.Add(await AddAsync(store, workspace, Inferred($"{content}, so he says", stated.PublicId)));
        }

        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);

        // One row per batch, a second apart: record when each batch that tombstoned ran.
        var tombstonedAt = new List<DateTimeOffset>();
        for (var batch = 0; ; batch++)
        {
            batch.ShouldBeLessThan(50);
            var at = clock.GetUtcNow();
            var more = await store.Deletion.PurgeBatchAsync(job, target, 1, Ct);
            var fallen = 0;
            foreach (var conclusion in derived)
            {
                fallen += await store.Conclusions.GetAsync(workspace, conclusion.PublicId, Ct) is null ? 1 : 0;
            }

            if (fallen > tombstonedAt.Count)
            {
                tombstonedAt.Add(at);
            }

            if (!more)
            {
                break;
            }

            clock.Advance(TimeSpan.FromSeconds(1));
        }

        tombstonedAt.Count.ShouldBe(3);
        (await DreamItemsAsync(store, workspace)).ShouldBe(
            [DeletionRefresh(workspace, "alice", "bob") with { AvailableAt = tombstonedAt[0] + DreamDefaults.DeletionRefreshDelay }]);
    }

    /// <summary>The refresh is unscoped, so the session's own removal leaves it, due after the delay.</summary>
    [Fact]
    public async Task SessionDeletionKeepsItsPairsRefreshItem()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session));
        await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await RunSessionJobAsync(store, workspace, session);

        (await store.Sessions.GetAsync(workspace, session, Ct)).ShouldBeNull();
        (await DreamItemsAsync(store, workspace)).ShouldBe([DeletionRefresh(workspace, "alice", "bob")]);
        (await AcquireAsync(store, WorkTaskType.Dream)).ShouldBeNull("the refresh waits out the delay");
        clock.Advance(DreamDefaults.DeletionRefreshDelay);
        (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull()
            .WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.CardRefresh, workspace, "alice", "bob"));
    }

    /// <summary>D26: the workspace purge removes the refresh items a session purge left pending. Guard.</summary>
    [Fact]
    public async Task WorkspaceDeletionPurgesPendingRefresh()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session));
        await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        await RunSessionJobAsync(store, workspace, session);
        (await DreamItemsAsync(store, workspace)).ShouldBe([DeletionRefresh(workspace, "alice", "bob")]);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Workspace(workspace);
        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }

        await store.Deletion.RemoveAsync(job, target, Ct);
        (await DreamItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    /// <summary>D37: a direct tombstone cascades across collections and refreshes every pair it tombstoned in.</summary>
    [Fact]
    public async Task DirectTombstoneCascadesAndEnqueuesRefresh()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session: null));
        var first = await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        var second = await AddAsync(store, workspace, InferredFor("bob owns a kettle", "carol", "bob", first.PublicId));
        var untouched = await AddAsync(store, workspace, Told("alice likes jazz", session: null, "bob", "alice"));

        await store.Conclusions.TombstoneAsync(workspace, stated.PublicId, Ct);

        (await store.Conclusions.GetAsync(workspace, first.PublicId, Ct)).ShouldBeNull();
        (await store.Conclusions.GetAsync(workspace, second.PublicId, Ct)).ShouldBeNull();
        (await store.Conclusions.GetAsync(workspace, untouched.PublicId, Ct)).ShouldNotBeNull();
        (await DreamItemsAsync(store, workspace)).ShouldBe(
            [DeletionRefresh(workspace, "alice", "bob"), DeletionRefresh(workspace, "carol", "bob")], ignoreOrder: true);
    }

    /// <summary>D37: a direct tombstone refreshes its own pair even when nothing derives from it, and no other. Guard.</summary>
    [Fact]
    public async Task DirectTombstoneWithoutDependentsRefreshesItsOwnPair()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session: null));
        await AddAsync(store, workspace, Told("bob likes boots", session: null, "carol", "bob"));

        await store.Conclusions.TombstoneAsync(workspace, stated.PublicId, Ct);

        (await DreamItemsAsync(store, workspace)).ShouldBe([DeletionRefresh(workspace, "alice", "bob")]);
    }

    /// <summary>
    /// D37: tombstoning a missing or already tombstoned conclusion changes nothing and enqueues nothing. Guard.
    /// </summary>
    [Fact]
    public async Task DirectTombstoneOfMissingConclusionEnqueuesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, _) = await PeopleSessionAsync(store);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session: null));
        var omni = new DreamRequest(workspace, DreamType.Omni, "alice", "bob", false, null, DreamTrigger.Manual);
        await store.Dreams.ScheduleAsync(omni, Start, Ct);
        var dream = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        (await store.Dreams.BeginAsync(dream, Gates, Ct)).Ended.ShouldBeNull();
        var newer = await AddAsync(store, workspace, Told("bob likes coffee", session: null));
        // A dream commit tombstones without enqueueing a refresh (D27).
        (await store.Dreams.CommitAsync(dream, omni, new DreamCommit([], [new(stated.PublicId, newer.PublicId, "bob likes tea")], null, null, DreamPhase.Deduction, [], Complete: false), Ct))
            .Tombstoned.ShouldBe(1);

        await store.Conclusions.TombstoneAsync(workspace, stated.PublicId, Ct);
        await store.Conclusions.TombstoneAsync(workspace, Unique("missing"), Ct);

        (await DreamItemsAsync(store, workspace)).ShouldNotContain(item => item.Trigger == DreamTrigger.Deletion);
    }

    /// <summary>D37: a direct tombstone is a write admitted by the workspace, refused once it is being deleted.</summary>
    [Fact]
    public async Task DirectTombstoneConflictsWhenWorkspaceDeleting()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = await NewWorkspaceAsync(store);
        await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, "bob", null, null, Ct);
        var stated = await AddAsync(store, workspace, Told("bob likes tea", session: null));
        await AddAsync(store, workspace, Inferred("bob enjoys hot drinks", stated.PublicId));
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        await ShouldConflictAsync(() => store.Conclusions.TombstoneAsync(workspace, stated.PublicId, Ct), WorkspaceDeleting);

        (await DreamItemsAsync(store, workspace)).ShouldBeEmpty();
    }

    /// <summary>A pending dream scoped to the session is removed with it (D29); an unscoped one of the pair stays.</summary>
    [Fact]
    public async Task SessionPurgeRemovesPendingScopedDream()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        await store.Dreams.ScheduleAsync(
            new DreamRequest(workspace, DreamType.Omni, "alice", "bob", false, session, DreamTrigger.Manual), Start, Ct);
        await store.Dreams.ScheduleAsync(
            new DreamRequest(workspace, DreamType.CardRefresh, "alice", "bob", false, null, DreamTrigger.Manual), Start, Ct);
        (await DreamItemsAsync(store, workspace)).Count.ShouldBe(2);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        await RunSessionJobAsync(store, workspace, session);

        (await DreamItemsAsync(store, workspace)).ShouldBe(
        [
            new DreamItemSnapshot(
                WorkUnitKeys.Dream(DreamType.CardRefresh, workspace, "alice", "bob"),
                DreamTrigger.Manual, false, false, DreamItemState.Open, null, Start, null, [], []),
        ]);
    }

    /// <summary>
    /// D42: a started dream scoped to the session loses its lease to the deletion job's fencing (not merely its item):
    /// the holder can neither renew nor begin nor commit, and nothing more is written. Deduction output it committed earlier
    /// stays, since its source is outside the session. Guard.
    /// </summary>
    [Fact]
    public async Task SessionPurgeFencesStartedScopedDream()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await PeopleSessionAsync(store);
        var elsewhere = await AddAsync(store, workspace, Told("bob likes jazz", session: null));
        var omni = new DreamRequest(workspace, DreamType.Omni, "alice", "bob", false, session, DreamTrigger.Manual);
        await store.Dreams.ScheduleAsync(omni, Start, Ct);
        var dream = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        (await store.Dreams.BeginAsync(dream, Gates, Ct)).Ended.ShouldBeNull();
        var deduced = new NewConclusion("alice", "bob", null, ConclusionLevel.Deductive, "bob likes music", null, [elsewhere.PublicId], null);
        (await store.Dreams.CommitAsync(dream, omni, new DreamCommit([deduced], [], null, null, DreamPhase.Deduction, [], Complete: false), Ct))
            .Created.ShouldBe(1);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);

        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);

        await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.RenewAsync(dream, Lease, Ct));
        await Should.ThrowAsync<LeaseLostException>(() => store.Dreams.BeginAsync(dream, Gates, Ct));
        var late = new NewConclusion("alice", "bob", null, ConclusionLevel.Deductive, "bob likes concerts", null, [elsewhere.PublicId], null);
        await Should.ThrowAsync<LeaseLostException>(
            () => store.Dreams.CommitAsync(dream, omni, new DreamCommit([late], [], null, null, DreamPhase.Induction, [], Complete: true), Ct));
        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }

        await store.Deletion.RemoveAsync(job, target, Ct);
        (await DreamItemsAsync(store, workspace)).ShouldBeEmpty();
        var live = (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Items;
        live.Select(c => c.Content).ShouldBe(["bob likes jazz", "bob likes music"], ignoreOrder: true);
    }

    /// <summary>A workspace with alice, bob and carol as members of one session.</summary>
    private static async Task<(string Workspace, string Session)> PeopleSessionAsync(IMemoryStore store)
    {
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", "bob", "carol"), Ct);
        return (workspace, session);
    }

    private static NewConclusion Told(string content, string? session, string observer = "alice", string observed = "bob") =>
        new(observer, observed, session, ConclusionLevel.Explicit, content, null, [], null);

    private static NewConclusion Inferred(string content, params string[] sources) => InferredFor(content, "alice", "bob", sources);

    private static NewConclusion InferredFor(string content, string observer, string observed, params string[] sources) =>
        new(observer, observed, null, ConclusionLevel.Deductive, content, null, sources, null);

    private static async Task<ConclusionRecord> AddAsync(IMemoryStore store, string workspace, NewConclusion conclusion) =>
        (await store.Conclusions.InsertAsync(workspace, [conclusion], Ct)).Single();

    /// <summary>Runs the session's whole deletion job under one lease.</summary>
    private static async Task RunSessionJobAsync(IMemoryStore store, string workspace, string session, int batchSize = 500)
    {
        var job = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(job, target, batchSize, Ct))
        {
        }

        await store.Deletion.RemoveAsync(job, target, Ct);
    }

    private async Task<IReadOnlyList<DreamItemSnapshot>> DreamItemsAsync(IMemoryStore store, string workspace) =>
        [.. (await ReadDreamItemsAsync(store)).Where(item => item.WorkUnitKey.Contains($":{workspace}:", StringComparison.Ordinal))];

    /// <summary>The pending deletion refresh of a pair, as enqueued at <see cref="M3ContractTestBase.Start"/>.</summary>
    private static DreamItemSnapshot DeletionRefresh(string workspace, string observer, string observed) =>
        new(
            WorkUnitKeys.Dream(DreamType.CardRefresh, workspace, observer, observed),
            DreamTrigger.Deletion,
            false,
            false,
            DreamItemState.Open,
            null,
            Start + DreamDefaults.DeletionRefreshDelay,
            null,
            [],
            []);
}
