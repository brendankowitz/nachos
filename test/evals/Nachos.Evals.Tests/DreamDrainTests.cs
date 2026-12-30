using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// What ingestion waits for once dreams are queued (D35, D40): outstanding work, which leaves out only a dream that is
/// delayed and unleased, while <c>W/queue/status</c> keeps counting it as pending. Each test arranges its queue from a
/// hosted service that runs before the worker starts, and bounds every wait by its own timeout. A test that expects the
/// drain to keep waiting does not infer it from a delay: it takes the count of two successive polls of the host itself
/// (<see cref="CommitPausingStore.NextOutstandingCount"/>), the second of which cannot happen unless the drain acted on the
/// first by waiting on.
/// </summary>
public sealed class DreamDrainTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);

    private static EvalCorpus Corpus() =>
        EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");

    [Fact]
    public async Task DrainIgnoresNotYetDueDreamItems()
    {
        using var test = new CancellationTokenSource(Bound);
        var (corpus, inner) = (Corpus(), new InMemoryMemoryStore(TimeProvider.System));
        EvalHost host = null!;
        host = Host(inner, async ct => await ScheduleAsync(inner, host.Workspace(corpus), corpus, Future(), ct));
        try
        {
            // The delayed refresh is not outstanding, so ingestion finishes; the queue's status still reports it pending.
            await host.IngestAsync([corpus], TimeSpan.FromSeconds(10), test.Token).WaitAsync(Bound, test.Token);

            var status = await inner.WorkQueue.GetStatusAsync(host.Workspace(corpus), null, null, null, test.Token);
            status.Totals.Pending.ShouldBeGreaterThanOrEqualTo(1);
            (await inner.WorkQueue.CountOutstandingAsync(host.Workspace(corpus), test.Token)).ShouldBe(0);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task DrainWaitsForALeasedDreamEvenIfNotDue()
    {
        using var test = new CancellationTokenSource(Bound);
        var (corpus, inner) = (Corpus(), new InMemoryMemoryStore(TimeProvider.System));
        var store = new CommitPausingStore(inner);
        store.RevealQueueStatus();
        var leased = new TaskCompletionSource<WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        EvalHost host = null!;
        host = Host(store, async ct =>
        {
            await ScheduleAsync(inner, host.Workspace(corpus), corpus, Future(), ct);
            leased.SetResult(await LeaseAsync(inner, host.Workspace(corpus), corpus, DreamType.CardRefresh, ct));
        });
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(15), test.Token);
        try
        {
            var lease = await BeforeIngestEndsAsync(leased.Task, ingest, test.Token);
            await DerivationsDoneAsync(inner, host.Workspace(corpus), test.Token);

            // The delayed dream is not due, but its unit is leased: the drain counts it, twice running.
            (await HostCountAsync(store, ingest, test.Token)).ShouldBe(1, "the drain did not count a leased dream that is not yet due");
            (await HostCountAsync(store, ingest, test.Token)).ShouldBe(1, "the drain stopped counting a leased dream that is not yet due");
            ingest.IsCompleted.ShouldBeFalse("ingestion ended with a leased dream outstanding");

            // Completing the lease releases the unit and leaves the delayed item open and pending.
            await inner.WorkQueue.CompleteAsync(lease, test.Token);

            await ingest.WaitAsync(TimeSpan.FromSeconds(10), test.Token);
            var status = await inner.WorkQueue.GetStatusAsync(host.Workspace(corpus), null, null, null, test.Token);
            status.Totals.Pending.ShouldBeGreaterThanOrEqualTo(1);
        }
        finally
        {
            await ingest.WaitAsync(Bound, test.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task DrainWaitsForADueManualDream()
    {
        using var test = new CancellationTokenSource(Bound);
        var (corpus, inner) = (Corpus(), new InMemoryMemoryStore(TimeProvider.System));
        // The worker may not lease dreams yet, so the due manual dream has no lease and no worker: open and due, nothing more.
        var store = new CommitPausingStore(inner, holdDreamAdmission: true);
        store.RevealQueueStatus();
        EvalHost host = null!;
        host = Host(store, async ct => await ScheduleAsync(
            inner, host.Workspace(corpus), corpus, DateTimeOffset.UtcNow.AddMinutes(-1), ct, DreamType.Omni, DreamTrigger.Manual));
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(20), test.Token);
        try
        {
            await DerivationsDoneAsync(inner, host.Workspace(corpus), test.Token);

            (await HostCountAsync(store, ingest, test.Token)).ShouldBe(1, "the drain did not count a due manual dream that no lease holds");
            (await HostCountAsync(store, ingest, test.Token)).ShouldBe(1, "the drain stopped counting a due manual dream that no lease holds");
            ingest.IsCompleted.ShouldBeFalse("ingestion ended with a due manual dream outstanding");

            // Admitted, the due dream is the worker's to run, and ingestion waits for it to finish.
            store.AdmitDreams();

            await ingest.WaitAsync(TimeSpan.FromSeconds(15), test.Token);
            var totals = (await inner.WorkQueue.GetStatusAsync(host.Workspace(corpus), null, null, null, test.Token)).Totals;
            (totals.Pending, totals.InProgress, totals.DeadLettered).ShouldBe((0, 0, 0));
        }
        finally
        {
            store.AdmitDreams();
            await ingest.WaitAsync(Bound, test.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task CommitPausingStoreIgnoresNotYetDueDreamItems()
    {
        using var test = new CancellationTokenSource(Bound);
        var (corpus, inner) = (Corpus(), new InMemoryMemoryStore(TimeProvider.System));
        var store = new CommitPausingStore(inner);
        EvalHost host = null!;
        host = Host(store, async ct => await ScheduleAsync(inner, host.Workspace(corpus), corpus, Future(), ct));
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(20), test.Token);
        try
        {
            // The last derivation's commit leaves only the delayed dream, which is not outstanding, so it is held.
            await store.CommitHeld.WaitAsync(TimeSpan.FromSeconds(10), test.Token);
            store.PausedCommits.ShouldBe(1);

            store.RevealQueueStatus();
            await ingest.WaitAsync(TimeSpan.FromSeconds(10), test.Token);
        }
        finally
        {
            store.RevealQueueStatus();
            await ingest.WaitAsync(Bound, test.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task CommitPausingStoreStillWaitsForRetryBackoffDerivation()
    {
        using var test = new CancellationTokenSource(Bound);
        using var ingestCancel = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        var (corpus, inner) = (Corpus(), new InMemoryMemoryStore(TimeProvider.System));
        var store = new CommitPausingStore(inner);
        // A derivation failed into a ten-minute retry backoff is outstanding though its AvailableAt is in the future, which
        // only a dream's is allowed to be (D40). Counting by AvailableAt alone would call the workspace drained. One lease takes
        // every item of its unit, so the whole unit waits out the backoff and none of it is due.
        var wholeUnit = new Dictionary<WorkTaskType, WorkBatchPolicy>
        {
            [WorkTaskType.Representation] = new WorkBatchPolicy(0, TimeSpan.Zero, int.MaxValue),
        };
        var host = Host(store, async ct =>
        {
            var lease = (await inner.WorkQueue.TryAcquireAsync("test-owner", wholeUnit, LeaseDuration, ct)).ShouldNotBeNull();
            await inner.WorkQueue.FailAsync(lease, "scripted failure", LeaseDuration, maxAttempts: 5, ct);
        });
        store.RevealQueueStatus();
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(25), ingestCancel.Token);
        try
        {
            // Every other derivation has run, each commit having made its gate decision, and only the failed batch's unit is
            // left, backing off. Nothing more can change (a lease holder would show as in progress), so a commit held by now
            // is one that counted the backoff items as drained.
            await PollAsync(async () =>
            {
                var eligible = (await inner.WorkQueue.GetBacklogAsync(AllTypes, test.Token)).EligibleUnits;
                var totals = (await inner.WorkQueue.GetStatusAsync(host.Workspace(corpus), null, null, null, test.Token)).Totals;
                return eligible == 0 && totals is { InProgress: 0, Completed: > 0 } && store.CommitGatesSettled;
            }, test.Token);

            store.PausedCommits.ShouldBe(0, "a commit was held with a derivation waiting out its retry backoff");
            store.CommitHeld.IsCompleted.ShouldBeFalse();

            // The host's drain counts the backed-off items too, twice running.
            (await HostCountAsync(store, ingest, test.Token)).ShouldNotBeNull().ShouldBeGreaterThan(0, "the drain did not count the derivation in retry backoff");
            (await HostCountAsync(store, ingest, test.Token)).ShouldNotBeNull().ShouldBeGreaterThan(0, "the drain stopped counting the derivation in retry backoff");
            ingest.IsCompleted.ShouldBeFalse("ingestion ended with a derivation in retry backoff outstanding");
        }
        finally
        {
            await ingestCancel.CancelAsync();
            await ingest.WaitAsync(Bound, test.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await host.DisposeAsync();
        }
    }

    private static DateTimeOffset Future() => DateTimeOffset.UtcNow.AddMinutes(5);

    /// <summary>A host on the fake AI over <paramref name="store"/>, whose first hosted service runs <paramref name="arrange"/> before the worker starts.</summary>
    private static EvalHost Host(IMemoryStore store, Func<CancellationToken, Task> arrange)
    {
        var service = new ArrangingService(arrange);
        return EvalHost.Create(new ConfigurationBuilder().Build(), EvalRunner.NewRunId(DateTimeOffset.UtcNow), nachos =>
        {
            nachos.UseFakeAI();
            // A factory registration, so the container disposes it with the host.
            nachos.Services.AddSingleton<IHostedService>(_ => service);
        }, store);
    }

    /// <summary>Queues a dream of the corpus's first peer with itself, available at <paramref name="availableAt"/>.</summary>
    private static Task<DreamScheduleResult> ScheduleAsync(
        InMemoryMemoryStore store, string workspace, EvalCorpus corpus, DateTimeOffset availableAt, CancellationToken ct,
        DreamType type = DreamType.CardRefresh, DreamTrigger trigger = DreamTrigger.Deletion) =>
        store.Dreams.ScheduleAsync(new DreamRequest(workspace, type, corpus.Peers[0], corpus.Peers[0], false, null, trigger), availableAt, ct);

    private static async Task<WorkLease> LeaseAsync(
        InMemoryMemoryStore store, string workspace, EvalCorpus corpus, DreamType type, CancellationToken ct) =>
        (await store.WorkQueue.TryLeaseAsync(
            WorkUnitKeys.Dream(type, workspace, corpus.Peers[0], corpus.Peers[0]), "test-owner", LeaseDuration, ct)).ShouldNotBeNull();

    /// <summary>
    /// Waits until the worker has derived everything: the dream is the one item neither completed nor dead-lettered (it is
    /// pending or leased), and some have completed. Read from the queue's status, not from the count the drain is under test for.
    /// </summary>
    private static Task DerivationsDoneAsync(InMemoryMemoryStore store, string workspace, CancellationToken ct) =>
        PollAsync(async () =>
            (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, ct)).Totals is { Pending: var pending, InProgress: var running, Completed: > 0 }
            && pending + running == 1, ct);

    /// <summary>
    /// What the host's own next poll counted as outstanding, or null if ingestion ended before it polled (a drain that counted
    /// nothing outstanding would end it).
    /// </summary>
    private static async Task<int?> HostCountAsync(CommitPausingStore store, Task ingest, CancellationToken ct)
    {
        var poll = store.NextOutstandingCount();
        if (await Task.WhenAny(poll, ingest).WaitAsync(Bound, ct) == ingest)
        {
            await ingest;
            return null;
        }

        return await poll;
    }

    /// <summary>Awaits <paramref name="value"/>, unless ingestion ends first, which surfaces why: the arrangement that sets it failed.</summary>
    private static async Task<T> BeforeIngestEndsAsync<T>(Task<T> value, Task ingest, CancellationToken ct)
    {
        if (await Task.WhenAny(value, ingest).WaitAsync(Bound, ct) == ingest)
        {
            await ingest;
        }

        return await value.WaitAsync(Bound, ct);
    }

    /// <summary>Every task type, each leasable at once, as the queue's backlog counts its eligible units.</summary>
    private static readonly IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> AllTypes =
        Enum.GetValues<WorkTaskType>().ToDictionary(type => type, _ => WorkBatchPolicy.Immediate);

    private static async Task PollAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition())
        {
            await Task.Delay(Poll, ct);
        }
    }

    /// <summary>
    /// Runs <paramref name="arrange"/> before the host's worker starts: the host starts services in order, and this one's
    /// start returns only once the arrangement has ended, however it ended. It waits on that and on nothing of the caller's,
    /// so a caller that cancels cannot leave it running unrecorded; an arrangement that fails fails the start.
    /// </summary>
    private sealed class ArrangingService(Func<CancellationToken, Task> arrange) : StartedBackgroundService
    {
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken);
            await ExecuteTask!;
        }

        protected override Task RunAsync(CancellationToken stoppingToken) => arrange(stoppingToken);
    }
}
