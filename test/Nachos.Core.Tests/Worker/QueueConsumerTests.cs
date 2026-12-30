using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Worker;
using Shouldly;

namespace Nachos.Core.Tests.Worker;

public sealed class QueueConsumerTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ProcessesAndCompletes()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        var first = await fixture.SayAsync("one");
        var second = await fixture.SayAsync("two");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 2, Step);

        var handler = fixture.Handler!;
        handler.Calls.Select(c => c.Lease.Items.Single().MessageId).ShouldBe([first.PublicId, second.PublicId]);
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(0, 0, 2, 0));
        fixture.Store.Failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandlerThrows_FailsWithBackoff()
    {
        var retryDelay = TimeSpan.FromSeconds(10);
        await using var fixture = new WorkerFixture(configureWorker: options => options.RetryDelay = retryDelay);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        var calls = 0;
        handler.Behavior = (lease, ct) => Interlocked.Increment(ref calls) == 1
            ? throw new InvalidOperationException("model unavailable")
            : fixture.Store.WorkQueue.CompleteAsync(lease, ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Failures.Count == 1, Step);
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(1, 0, 0, 0));
        // Released for retry, not claimable before its delay: a competitor finds nothing due.
        (await fixture.CompeteAsync()).ShouldBeNull();

        // First retry: the base delay with at most 20% jitter, as handed to the store.
        fixture.Store.RetryDelays.Single().ShouldBeInRange(retryDelay * (1 - Backoff.Jitter), retryDelay * (1 + Backoff.Jitter));

        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, Step);
        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2]);
    }

    [Fact]
    public async Task DeadLettersAfterMaxAttempts()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 3);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        fixture.Handler!.Behavior = (_, _) => throw new InvalidOperationException("always broken");
        using var deadLettered = new MeasurementRecorder(fixture.Metrics, "nachos.queue.dead_lettered");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, TimeSpan.FromSeconds(5));

        fixture.Handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2, 3]);
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(0, 0, 0, 1));
        deadLettered.Total.ShouldBe(1);
    }

    [Fact]
    public async Task TransientProviderFailures_NeverDeadLetter_AndTheUnitSucceedsOnceTheProviderRecovers()
    {
        var retryDelay = TimeSpan.FromSeconds(10);
        await using var fixture = new WorkerFixture(
            configureNachos: options => options.Deriver.MaxAttempts = 2,
            configureWorker: options =>
            {
                options.RetryDelay = retryDelay;
                options.MaxRetryDelay = TimeSpan.FromMinutes(1);
            });
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        const int outage = 5;
        var calls = 0;
        handler.Behavior = (lease, ct) => Interlocked.Increment(ref calls) <= outage
            ? throw new HttpRequestException("model unavailable", null, HttpStatusCode.ServiceUnavailable)
            : fixture.Store.WorkQueue.CompleteAsync(lease, ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(5));

        // Far more failures than MaxAttempts, yet every run was the unit's first attempt and nothing was failed.
        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe(Enumerable.Repeat(1, outage + 1));
        fixture.Store.Failures.ShouldBeEmpty();
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(0, 0, 1, 0));

        // Released with the consumer's backoff, stepped by the consecutive transient failures (10 s, 20 s, 40 s, then the cap).
        var delays = fixture.Store.ReleaseDelays.ToList();
        delays.Count.ShouldBe(outage);
        TimeSpan[] expected = [retryDelay, retryDelay * 2, retryDelay * 4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)];
        for (var i = 0; i < outage; i++)
        {
            delays[i].ShouldBeInRange(expected[i] * (1 - Backoff.Jitter), expected[i] * (1 + Backoff.Jitter));
        }
    }

    [Fact]
    public async Task NonTransientProviderFailure_StillDeadLettersAfterMaxAttempts()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        fixture.Handler!.Behavior = (_, _) => throw new HttpRequestException("bad request", null, HttpStatusCode.BadRequest);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, TimeSpan.FromSeconds(5));

        fixture.Handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2]);
        fixture.Store.Releases.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeadLettersAUnitWhoseWorkersKeptDying_WithoutRunningIt()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("poison");
        // Two workers lease the unit and die: each lease counts an attempt and then expires unreleased.
        for (var crash = 0; crash < 2; crash++)
        {
            (await fixture.CompeteAsync($"crashed-{crash}")).ShouldNotBeNull();
            fixture.Clock.Advance(WorkerFixture.Lease + TimeSpan.FromTicks(1));
        }

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, Step);

        fixture.Handler!.Calls.ShouldBeEmpty();
        fixture.Store.Failures.Single().Items.Single().Attempts.ShouldBe(3);
    }

    [Fact]
    public async Task LostLease_EndsTheUnitWithoutFailingIt()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        handler.Behavior = (lease, ct) => handler.Calls.Count == 1
            ? throw new LeaseLostException(lease.WorkUnitKey)
            : fixture.Store.WorkQueue.CompleteAsync(lease, ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => handler.Calls.Count == 1, Step);

        // Not failed: the unit stays leased until the lease expires, then runs again.
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(0, 1, 0, 0));
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(30));
        fixture.Store.Failures.ShouldBeEmpty();
        handler.Calls.Last().Lease.Items.Single().Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task RenewsLongRunningLease()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler!.Behavior = async (lease, ct) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(ct);
            await fixture.Store.WorkQueue.CompleteAsync(lease, ct);
        };

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => started.Task.IsCompleted, Step);
        var leasedAt = fixture.Clock.GetUtcNow();

        fixture.Clock.Advance(WorkerFixture.Lease / 3);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Renewals >= 1, TimeSpan.Zero);
        fixture.Clock.SetUtcNow(leasedAt + WorkerFixture.Lease + TimeSpan.FromTicks(1));

        // Past the original expiry the unit is still held, so a competitor cannot take it.
        (await fixture.CompeteAsync()).ShouldBeNull();
        release.SetResult();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.Zero);
        fixture.Store.Failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task IgnoresUnregisteredTaskTypes()
    {
        await using var fixture = new WorkerFixture(handlerType: WorkTaskType.Summary);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Acquires.Count >= 3, Step);

        fixture.Store.Acquires.ShouldAllBe(types => types.SequenceEqual(new[] { WorkTaskType.Summary }));
        fixture.Handler!.Calls.ShouldBeEmpty();
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(1, 0, 0, 0));
    }

    [Fact]
    public async Task StopsCleanlyOnCancellation()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler!.Behavior = async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var consumer = await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => started.Task.IsCompleted, Step);

        await consumer.StopAsync(CancellationToken.None).WaitAsync(Wait);

        consumer.ExecuteTask.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
        // The interrupted unit is released at once, for another worker, with its attempt given back.
        fixture.Store.Releases.ShouldHaveSingleItem();
        fixture.Store.Failures.ShouldBeEmpty();
        var retried = (await fixture.CompeteAsync()).ShouldNotBeNull();
        retried.Items.Single().Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task InterruptedLastAttempt_RunsAgainInsteadOfDeadLettering()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Behavior = async (lease, ct) =>
        {
            if (lease.Items.Single().Attempts == 1)
            {
                throw new InvalidOperationException("first attempt fails");
            }

            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var first = await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => started.Task.IsCompleted, Step);
        await first.StopAsync(CancellationToken.None).WaitAsync(Wait);

        handler.Behavior = null;
        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, Step);

        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2, 2]);
        (await fixture.QueueAsync()).DeadLettered.ShouldBe(0);
    }

    [Fact]
    public async Task RenewalFailingWhileStopping_LeavesTheLoopRunning()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var renewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.HangNextRenewal = renewing;
        fixture.Handler!.Behavior = async (lease, ct) =>
        {
            await release.Task.WaitAsync(ct);
            await fixture.Store.WorkQueue.CompleteAsync(lease, ct);
        };

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => renewing.Task.IsCompleted, TimeSpan.FromSeconds(5));
        // The unit completes while its renewal is in flight; stopping the renewal makes it throw a non-cancellation error.
        release.SetResult();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.Zero);

        fixture.Handler.Behavior = null;
        await fixture.SayAsync("two");
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 2, Step);
        fixture.Store.Failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutHandlers_DoesNotPoll()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        var consumer = await fixture.StartConsumerAsync();

        await consumer.ExecuteTask.ShouldNotBeNull().WaitAsync(Wait);

        fixture.Store.Acquires.ShouldBeEmpty();
    }

    [Fact]
    public async Task AcquireFailing_KeepsTheLoopRunning()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        fixture.Store.FailAcquire = true;

        var consumer = await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Acquires.Count >= 3, Step);
        fixture.Store.FailAcquire = false;
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, Step);

        consumer.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
        fixture.Handler!.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task LeaseLostOnRenewal_CancelsTheHandler_WithoutFailingOrReleasing()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Behavior = async (_, ct) =>
        {
            await using var registration = ct.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        fixture.Store.RenewalFailure = lease => new LeaseLostException(lease.WorkUnitKey);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => handler.Calls.Count == 1, Step);
        await Pump.UntilAsync(fixture.Clock, () => cancelled.Task.IsCompleted, WorkerFixture.Lease / 6);

        fixture.Store.RenewalFailure = null;
        handler.Behavior = null;
        // Not failed or released: it has a new owner. Here nobody holds it, so it runs again once the lease expires.
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(30));
        fixture.Store.Failures.ShouldBeEmpty();
        fixture.Store.Releases.ShouldBeEmpty();
        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2]);
        fixture.Logs.At(LogLevel.Warning).ShouldContain(m => m.Contains("was lost to another owner"));
    }

    [Fact]
    public async Task OneRenewalError_DoesNotCancelTheHandler()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Behavior = async (lease, ct) =>
        {
            started.SetResult();
            await using (ct.Register(() => cancelled.TrySetResult()))
            {
                await release.Task.WaitAsync(ct);
            }

            await fixture.Store.WorkQueue.CompleteAsync(lease, ct);
        };
        fixture.Store.RenewalFailure = _ => new InvalidOperationException("The store is briefly unavailable.");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => started.Task.IsCompleted, Step);
        fixture.Clock.Advance(WorkerFixture.Lease / 3);
        await Pump.UntilAsync(
            fixture.Clock, () => fixture.Logs.At(LogLevel.Warning).Any(m => m.Contains("Renewing the lease")), TimeSpan.Zero);
        fixture.Store.RenewalFailure = null;
        // Stepped, not one jump: the warning is logged before the keeper waits for its next interval.
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Renewals >= 1, WorkerFixture.Lease / 6);
        release.SetResult();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.Zero);

        cancelled.Task.IsCompleted.ShouldBeFalse();
        fixture.Store.Failures.ShouldBeEmpty();
        handler.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AQueryBeforeTheEmbeddingModelIsChecked_ReleasesWithoutUsingAnAttempt()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        var gate = new EmbeddingSpaceGate();
        gate.Close();
        using var closed = new GatedEmbeddingGenerator(new DeterministicEmbeddingGenerator(), gate);
        const int early = 3;
        var calls = 0;
        handler.Behavior = async (lease, ct) =>
        {
            if (Interlocked.Increment(ref calls) <= early)
            {
                await QueryEmbedding.EmbedAsync(closed, "what a dream searches for", ct);
            }

            await fixture.Store.WorkQueue.CompleteAsync(lease, ct);
        };

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(30));

        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe(Enumerable.Repeat(1, early + 1));
        fixture.Store.Failures.ShouldBeEmpty();
    }

    /// <summary>Unlike the closed gate, a missing generator names no time to retry after: waiting does not configure one.</summary>
    [Fact]
    public async Task AQueryWithoutAnEmbeddingGenerator_DeadLettersAfterMaxAttempts()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("I live in Paris.");
        fixture.Handler!.Behavior = (_, ct) => QueryEmbedding.EmbedAsync(generator: null, "Paris", ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).DeadLettered == 1, TimeSpan.FromSeconds(5));

        fixture.Handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe([1, 2]);
        fixture.Store.Releases.ShouldBeEmpty();
    }

    [Fact]
    public async Task TransientStoreFailures_ReleaseWithoutUsingAnAttempt()
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        const int deadlocks = 3;
        var calls = 0;
        handler.Behavior = (lease, ct) => Interlocked.Increment(ref calls) <= deadlocks
            ? throw new TransientStoreException()
            : fixture.Store.WorkQueue.CompleteAsync(lease, ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(30));

        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe(Enumerable.Repeat(1, deadlocks + 1));
        fixture.Store.Failures.ShouldBeEmpty();
        fixture.Store.Releases.Count.ShouldBe(deadlocks);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AuthorizationFailures_NeverDeadLetter(HttpStatusCode status)
    {
        await using var fixture = new WorkerFixture(configureNachos: options => options.Deriver.MaxAttempts = 2);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        const int propagation = 3;
        var calls = 0;
        handler.Behavior = (lease, ct) => Interlocked.Increment(ref calls) <= propagation
            ? throw new HttpRequestException("role assignment not yet propagated", null, status)
            : fixture.Store.WorkQueue.CompleteAsync(lease, ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(30));

        handler.Calls.Select(c => c.Lease.Items.Single().Attempts).ShouldBe(Enumerable.Repeat(1, propagation + 1));
        fixture.Store.Failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task TransientStreak_EscalatesToErrorAtTheThreshold_AndResetsAfterSuccess()
    {
        await using var fixture = new WorkerFixture(configureWorker: options => options.TransientFailuresBeforeError = 3);
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        var handler = fixture.Handler!;
        var failing = 4;
        handler.Behavior = (lease, ct) => Interlocked.Decrement(ref failing) >= 0
            ? throw new HttpRequestException("model unavailable", null, HttpStatusCode.ServiceUnavailable)
            : fixture.Store.WorkQueue.CompleteAsync(lease, ct);

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 1, TimeSpan.FromSeconds(30));

        // Failures 1 and 2 are warnings; 3 and 4, at and past the threshold, are errors.
        Transient(fixture, LogLevel.Warning).Count.ShouldBe(2);
        var errors = Transient(fixture, LogLevel.Error);
        errors.Count.ShouldBe(2);
        errors[0].ShouldContain("number 3 in a row");
        errors[1].ShouldContain("number 4 in a row");

        // The success reset the streak: the unit's next transient failure is the first again.
        Interlocked.Exchange(ref failing, 1);
        await fixture.SayAsync("two");
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.QueueAsync()).Completed == 2, TimeSpan.FromSeconds(30));
        Transient(fixture, LogLevel.Warning).Count.ShouldBe(3);
        Transient(fixture, LogLevel.Warning)[^1].ShouldContain("(1 in a row)");
        Transient(fixture, LogLevel.Error).Count.ShouldBe(2);
    }

    private static List<string> Transient(WorkerFixture fixture, LogLevel level) =>
        [.. fixture.Logs.At(level).Where(m => m.Contains("transient failure"))];
}

/// <summary>Sums the measurements of one instrument of one <see cref="WorkerMetrics"/> instance.</summary>
internal sealed class MeasurementRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly List<double> _values = [];

    public MeasurementRecorder(WorkerMetrics metrics, string instrument)
    {
        _listener.InstrumentPublished = (published, listener) =>
        {
            if (ReferenceEquals(published.Meter.Scope, metrics) && published.Name == instrument)
            {
                listener.EnableMeasurementEvents(published);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Add(value));
        _listener.SetMeasurementEventCallback<double>((_, value, _, _) => Add(value));
        _listener.Start();
    }

    public IReadOnlyList<double> Values
    {
        get
        {
            lock (_values)
            {
                return [.. _values];
            }
        }
    }

    public double Total => Values.Sum();

    public void Dispose() => _listener.Dispose();

    private void Add(double value)
    {
        lock (_values)
        {
            _values.Add(value);
        }
    }
}
