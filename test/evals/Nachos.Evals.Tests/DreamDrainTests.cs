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
/// hosted service that runs before the worker starts, and bounds every wait by its own timeout.
/// </summary>
public sealed class DreamDrainTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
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
        var leased = new TaskCompletionSource<WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        EvalHost host = null!;
        host = Host(inner, async ct =>
        {
            await ScheduleAsync(inner, host.Workspace(corpus), corpus, Future(), ct);
            leased.SetResult(await LeaseAsync(inner, host.Workspace(corpus), corpus, DreamType.CardRefresh, ct));
        });
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(15), test.Token);
        try
        {
            var lease = await leased.Task.WaitAsync(Bound, test.Token);
            await DerivationsDoneAsync(inner, host.Workspace(corpus), test.Token);
            await Task.Delay(Settle, test.Token);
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
        var leased = new TaskCompletionSource<WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        EvalHost host = null!;
        host = Host(inner, async ct =>
        {
            // Due now, but held by a lease so that the worker cannot run it yet: the dream is open and due, not delayed.
            await ScheduleAsync(inner, host.Workspace(corpus), corpus, DateTimeOffset.UtcNow, ct, DreamType.Omni, DreamTrigger.Manual);
            leased.SetResult(await LeaseAsync(inner, host.Workspace(corpus), corpus, DreamType.Omni, ct));
        });
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(20), test.Token);
        try
        {
            var lease = await leased.Task.WaitAsync(Bound, test.Token);
            await DerivationsDoneAsync(inner, host.Workspace(corpus), test.Token);
            await Task.Delay(Settle, test.Token);
            ingest.IsCompleted.ShouldBeFalse("ingestion ended with a due manual dream outstanding");

            // Released, the due dream is the worker's to run, and ingestion waits for it to finish.
            await inner.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, test.Token);

            await ingest.WaitAsync(TimeSpan.FromSeconds(15), test.Token);
            var totals = (await inner.WorkQueue.GetStatusAsync(host.Workspace(corpus), null, null, null, test.Token)).Totals;
            (totals.Pending, totals.InProgress, totals.DeadLettered).ShouldBe((0, 0, 0));
        }
        finally
        {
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
        var wholeUnit = new WorkBatchPolicy(0, TimeSpan.Zero, int.MaxValue);
        var policies = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = wholeUnit };
        var host = Host(store, async ct =>
        {
            var lease = (await inner.WorkQueue.TryAcquireAsync("test-owner", policies, LeaseDuration, ct)).ShouldNotBeNull();
            await inner.WorkQueue.FailAsync(lease, "scripted failure", LeaseDuration, maxAttempts: 5, ct);
        });
        store.RevealQueueStatus();
        var ingest = host.IngestAsync([corpus], TimeSpan.FromSeconds(25), ingestCancel.Token);
        try
        {
            // Every other derivation completes, leaving only the failed batch's unit (backing off, so not eligible). A
            // commit held instead means the drain wrongly counted the backoff item as drained.
            await PollAsync(async () =>
                store.PausedCommits > 0
                || ((await inner.WorkQueue.GetBacklogAsync(policies, test.Token)).EligibleUnits == 0
                    && (await inner.WorkQueue.GetStatusAsync(host.Workspace(corpus), null, null, null, test.Token)).Totals.Completed > 0),
                test.Token);
            await Task.Delay(Settle, test.Token);

            store.PausedCommits.ShouldBe(0, "a commit was held with a derivation waiting out its retry backoff");
            store.CommitHeld.IsCompleted.ShouldBeFalse();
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

    /// <summary>Waits until the worker has derived everything: one item outstanding (the dream), some completed, nothing to embed.</summary>
    private static Task DerivationsDoneAsync(InMemoryMemoryStore store, string workspace, CancellationToken ct) =>
        PollAsync(async () =>
            await store.WorkQueue.CountOutstandingAsync(workspace, ct) == 1
            && (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, ct)).Totals.Completed > 0
            && await store.Embeddings.CountPendingAsync(ct) == 0, ct);

    private static async Task PollAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition())
        {
            await Task.Delay(Poll, ct);
        }
    }

    /// <summary>Runs <paramref name="arrange"/> once the host has started it, and holds the host's start until it is done.</summary>
    private sealed class ArrangingService(Func<CancellationToken, Task> arrange) : StartedBackgroundService
    {
        private readonly TaskCompletionSource _arranged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken);
            // The worker's services start after this one, so the queue is arranged before anything leases from it.
            await _arranged.Task.WaitAsync(cancellationToken);
        }

        protected override async Task RunAsync(CancellationToken stoppingToken)
        {
            try
            {
                await arrange(stoppingToken);
                _arranged.TrySetResult();
            }
            catch (Exception failure)
            {
                _arranged.TrySetException(failure);
                throw;
            }
        }
    }
}
