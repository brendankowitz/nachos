using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dreaming;
using Nachos.Core.Tests.Dreaming;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Worker;

/// <summary>
/// <see cref="IWorkHandler.OnDeadLettered"/> (D31): the consumer calls it once the store has dead-lettered items of a
/// lease, never for a release, and a failing hook never masks the failure that dead-lettered them.
/// </summary>
public sealed class DeadLetterHookTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DeadLetteredItemCallsTheHandlerHookAndCountsFailed()
    {
        var omni = new ThrowingRun();
        await using var host = new DreamHost(omni: omni);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        using var probe = TelemetryProbe.Start();

        var consumer = await host.Fixture.StartConsumerAsync();
        await Pump.UntilAsync(host.Clock, async () => (await host.Fixture.QueueAsync()).DeadLettered == 1, Step);
        // Stopping waits for the loop to finish the unit, dead-letter hook included.
        await consumer.StopAsync(CancellationToken.None);

        probe.Outcomes.ShouldBe([("omni", "failed")]);
        omni.Runs.ShouldBe(3, "the run failed on every allowed attempt");
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.DeadLettered);
        item.Error.ShouldBe($"handler_failed: {typeof(InvalidOperationException).FullName}", "the hook changes nothing persisted");
        host.Logs.At(LogLevel.Error).ShouldNotContain(m => m.Contains("dead-letter hook", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HookIsNotCalledForTransientRelease()
    {
        var handler = new HookedHandler();
        await using var fixture = NewFixture(handler);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var calls = 0;
        handler.Behavior = _ => Interlocked.Increment(ref calls) == 1
            ? throw new TransientStoreException()
            : throw new InvalidOperationException("always broken");

        var consumer = await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Releases.Count == 1, Step);
        handler.DeadLettered.ShouldBeEmpty("a transient failure releases the unit; nothing is dead-lettered");

        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, Step);
        // Stopping waits for the loop to finish the unit, dead-letter hook included.
        await consumer.StopAsync(CancellationToken.None);

        var (lease, deadLetteredBefore) = handler.DeadLettered.ShouldHaveSingleItem();
        lease.Items.ShouldHaveSingleItem().Attempts.ShouldBe(3, "the released attempt was given back");
        deadLetteredBefore.ShouldBe(1, "the hook runs after the store dead-lettered the item");
        fixture.Store.Releases.Count.ShouldBe(1);
        fixture.Store.Failures.Count.ShouldBe(3);
    }

    [Fact]
    public async Task HookFailureDoesNotMaskTheOriginalFailure()
    {
        var handler = new HookedHandler { HookFailure = new InvalidOperationException("telemetry exporter is down") };
        await using var fixture = NewFixture(handler);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        handler.Behavior = _ => throw new FormatException("always broken");
        using var deadLettered = new MeasurementRecorder(fixture.Metrics, "nachos.queue.dead_lettered");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, Step);

        // The loop goes on: the next unit is processed as usual, after the failed unit's hook (one loop runs).
        handler.Behavior = null;
        await fixture.SayAsync("two");
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, Step);

        handler.DeadLettered.Count.ShouldBe(1);
        deadLettered.Total.ShouldBe(1);
        var errors = fixture.Logs.At(LogLevel.Error);
        errors.ShouldContain(m => m.Contains("dead-letter hook", StringComparison.Ordinal), "the hook's failure is logged");
        errors.ShouldContain(m => m.Contains("dead-lettering them", StringComparison.Ordinal), "the original failure is logged");
        (await fixture.QueueAsync()).DeadLettered.ShouldBe(1);
    }

    [Fact]
    public async Task ExistingHandlersKeepWorkingWithTheDefaultHook()
    {
        // (guard) A handler that does not override the hook dead-letters exactly as before, and nothing fails in the hook.
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        fixture.Handler!.Behavior = (_, _) => throw new InvalidOperationException("always broken");
        using var deadLettered = new MeasurementRecorder(fixture.Metrics, "nachos.queue.dead_lettered");

        var consumer = await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, Step);
        // Stopping waits for the loop to finish the unit, dead-letter hook included.
        await consumer.StopAsync(CancellationToken.None);

        fixture.Handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2, 3]);
        deadLettered.Total.ShouldBe(1);
        fixture.Logs.At(LogLevel.Error).ShouldNotContain(m => m.Contains("dead-letter hook", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FinalHandlerFailureIsLoggedAtErrorBeforeDeadLettering()
    {
        // (guard) D31: the final failure is logged at Error where the consumer handles it, then the item is dead-lettered.
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        fixture.Handler!.Behavior = (_, _) => throw new InvalidOperationException("always broken");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, Step);

        var lease = fixture.Handler.Calls.First().Lease;
        var item = lease.Items.Single().Id;
        fixture.Logs.At(LogLevel.Error).ShouldContain(m => m.StartsWith(
            $"Work unit {lease.WorkUnitKey} (items {item}) failed on attempt 3, the last for 1 of its items; dead-lettering them.",
            StringComparison.Ordinal));
        fixture.Logs.At(LogLevel.Warning).Count(m => m.Contains($"(items {item}) failed on attempt", StringComparison.Ordinal))
            .ShouldBe(2, "the earlier attempts are warnings");
    }

    [Fact]
    public async Task RejectedFinalFailureDoesNotCallTheHook()
    {
        // (guard) A final failure the store rejects (the lease was lost before it was recorded) dead-letters nothing, so the
        // hook is never called; the unit's new owner decides what happens to it.
        var handler = new HookedHandler();
        await using var fixture = NewFixture(handler);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        handler.Behavior = _ => throw new InvalidOperationException("always broken");
        var store = new FinalFailRejectingStore(fixture.Store);
        var consumer = ActivatorUtilities.CreateInstance<QueueConsumerService>(fixture.Services, store);
        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await Pump.UntilAsync(fixture.Clock, () => store.RejectedFails == 1, Step);
        }
        finally
        {
            // Stopping waits for the loop to finish the unit, dead-letter hook included.
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }

        handler.DeadLettered.ShouldBeEmpty();
        fixture.Store.Failures.Count.ShouldBe(2, "the earlier attempts were failed as usual");
        (await fixture.QueueAsync()).DeadLettered.ShouldBe(0);
    }

    private static WorkerFixture NewFixture(HookedHandler handler)
    {
        var fixture = new WorkerFixture(handlerType: null, configure: builder => builder.Services.AddSingleton<IWorkHandler>(handler));
        handler.Store = fixture.Store;
        return fixture;
    }

    /// <summary>A representation handler that runs <see cref="Behavior"/>, or completes, and records each dead-letter hook call.</summary>
    private sealed class HookedHandler : IWorkHandler
    {
        public WorkTaskType TaskType => WorkTaskType.Representation;

        public WorkBatchPolicy BatchPolicy => WorkBatchPolicy.Immediate;

        public ObservedStore? Store { get; set; }

        public Func<WorkLease, Task>? Behavior { get; set; }

        public Exception? HookFailure { get; init; }

        /// <summary>Each hook call, with how many items the queue held dead-lettered when it was called.</summary>
        public ConcurrentQueue<(WorkLease Lease, long DeadLetteredBefore)> DeadLettered { get; } = new();

        public async Task HandleAsync(WorkLease lease, CancellationToken cancellationToken)
        {
            if (Behavior is { } behavior)
            {
                await behavior(lease);
                return;
            }

            await Store!.WorkQueue.CompleteAsync(lease, cancellationToken);
        }

        public void OnDeadLettered(WorkLease lease)
        {
            // The hook is synchronous; the in-memory store answers without blocking.
            var status = Store!.WorkQueue.GetStatusAsync(WorkerFixture.WorkspaceId, null, null, null, CancellationToken.None)
                .GetAwaiter().GetResult();
            DeadLettered.Enqueue((lease, status.Totals.DeadLettered));
            if (HookFailure is { } failure)
            {
                throw failure;
            }
        }
    }

    /// <summary>An omni run that always fails the way a broken run does: not transiently.</summary>
    private sealed class ThrowingRun : IDreamRun
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public Task<DreamOutcome> RunAsync(DreamRunContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);
            throw new InvalidOperationException("The run is broken.");
        }
    }

    /// <summary>
    /// A store whose work queue rejects, with <see cref="LeaseLostException"/>, every failure that would dead-letter an item,
    /// as a store does when the lease was lost before the failure was recorded; everything else goes to the store it wraps.
    /// </summary>
    private sealed class FinalFailRejectingStore(IMemoryStore inner) : IMemoryStore, IWorkQueue
    {
        private int _rejectedFails;

        public int RejectedFails => Volatile.Read(ref _rejectedFails);

        public IWorkspaceStore Workspaces => inner.Workspaces;
        public IPeerStore Peers => inner.Peers;
        public ISessionStore Sessions => inner.Sessions;

        public IScopeStore Scopes => inner.Scopes;
        public IMessageStore Messages => inner.Messages;
        public IGrantStore Grants => inner.Grants;
        public IIdempotencyStore Idempotency => inner.Idempotency;
        public IConclusionStore Conclusions => inner.Conclusions;
        public IPeerCardStore PeerCards => inner.PeerCards;
        public IWorkQueue WorkQueue => this;
        public IEmbeddingStore Embeddings => inner.Embeddings;
        public ISummaryStore Summaries => inner.Summaries;
        public IMessageSearch Search => inner.Search;
        public IDeletionStore Deletion => inner.Deletion;
        public IDreamStore Dreams => inner.Dreams;

        public bool IsTransientFailure(Exception exception) => inner.IsTransientFailure(exception);

        public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

        public Task<WorkLease?> TryAcquireAsync(
            string owner, IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.WorkQueue.TryAcquireAsync(owner, taskTypes, leaseDuration, ct);

        public Task<WorkLease?> TryLeaseAsync(string workUnitKey, string owner, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.WorkQueue.TryLeaseAsync(workUnitKey, owner, leaseDuration, ct);

        public Task RenewAsync(WorkLease lease, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.WorkQueue.RenewAsync(lease, leaseDuration, ct);

        public Task CompleteAsync(WorkLease lease, CancellationToken ct) => inner.WorkQueue.CompleteAsync(lease, ct);

        public Task ReleaseAsync(WorkLease lease, TimeSpan retryDelay, CancellationToken ct) =>
            inner.WorkQueue.ReleaseAsync(lease, retryDelay, ct);

        public Task FailAsync(WorkLease lease, string reason, TimeSpan retryDelay, int maxAttempts, CancellationToken ct)
        {
            if (lease.Items.Any(item => item.Attempts >= maxAttempts))
            {
                Interlocked.Increment(ref _rejectedFails);
                return Task.FromException(new LeaseLostException(lease.WorkUnitKey));
            }

            return inner.WorkQueue.FailAsync(lease, reason, retryDelay, maxAttempts, ct);
        }

        public Task<QueueStatusRecord> GetStatusAsync(
            string workspaceName, string? observerName, string? senderName, string? sessionName, CancellationToken ct) =>
            inner.WorkQueue.GetStatusAsync(workspaceName, observerName, senderName, sessionName, ct);

        public Task<QueueBacklog> GetBacklogAsync(IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, CancellationToken ct) =>
            inner.WorkQueue.GetBacklogAsync(taskTypes, ct);

        public Task<int> CountOutstandingAsync(string workspaceName, CancellationToken ct) =>
            inner.WorkQueue.CountOutstandingAsync(workspaceName, ct);

        public Task<int> PruneSucceededAsync(TimeSpan retention, CancellationToken ct) => inner.WorkQueue.PruneSucceededAsync(retention, ct);
    }
}
