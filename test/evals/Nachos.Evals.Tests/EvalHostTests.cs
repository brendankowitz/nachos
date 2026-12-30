using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Evals.Tests;

public sealed class EvalHostTests
{
    [Fact]
    public async Task Ingest_FailsWhenAnEmbeddingIsGivenUp()
    {
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");
        var messages = corpus.Sessions.SelectMany(session => session.Messages).Select(message => message.Content).ToHashSet(StringComparer.Ordinal);
        // Tiny chunks, so the reconciler embeds pieces of messages while the Deriver embeds whole messages (the fake AI's
        // facts): only the reconciler's pieces mentioning basil fail. One counted failure marks a chunk failed, and the
        // reconciler then drops it from the backlog, so the queue drains with those vectors missing.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Embeddings:ChunkTokens"] = "4",
            ["Reconciler:EmbeddingMaxAttempts"] = "1",
        }).Build();
        var generator = new FailingEmbeddingGenerator(input => input.Contains("basil", StringComparison.Ordinal) && !messages.Contains(input));
        await using var host = EvalHost.Create(configuration, EvalRunner.NewRunId(DateTimeOffset.UtcNow),
            nachos => nachos.UseFakeAI().UseEmbeddingGenerator(_ => generator, _ => EmbeddingChunking.Cl100kBase()));

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => host.IngestAsync([corpus], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None));

        generator.Failures.ShouldBeGreaterThan(0);
        error.Message.ShouldContain("household-preferences");
        error.Message.ShouldContain("embedding");
    }

    [Fact]
    public async Task Ingest_ReturnsOnlyOnceTheLastBatchsDedupSampleIsPublished()
    {
        // The last batch's commit drains the queue but is held before the Deriver publishes its dedup sample, until the worker
        // stops. A host that took a drained queue as the end of ingestion would return with that sample still to come, and
        // the run's mean would be missing it. The held commit's lease is lost first, while the worker runs on, so a hold that
        // ended on the lease's token rather than the worker's stop would let the sample out early.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");
        var store = new CommitPausingStore(new InMemoryMemoryStore(TimeProvider.System));
        // A short lease, so the lease keeper renews (and finds the held commit's lease lost) within a fraction of a second.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Nachos:Deriver:LeaseDuration"] = "00:00:00.600" }).Build();
        var host = EvalHost.Create(configuration, EvalRunner.NewRunId(DateTimeOffset.UtcNow), EvalHost.FakeAI, store);
        using var samples = new DedupSamples(host.WorkerMetrics);
        using var recorder = new UsageRecorder(host.Llm, host.WorkerMetrics, embeddings: null);
        int samplesAtHold;
        int samplesAtIngest;
        double? meanAtIngest;
        // The store withholds the queue's status, so ingestion cannot see the drained queue and stop the worker yet.
        var ingest = host.IngestAsync([corpus], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None);
        try
        {
            await store.CommitHeld.WaitAsync(test.Token);
            samplesAtHold = samples.Count;
            // Completes only after any callback the hold registered on the commit's token has run, so a hold that ends on
            // that token has ended by then.
            var holdEndedOnLeaseLoss = await store.LeaseLostWhileHeld.WaitAsync(test.Token);

            holdEndedOnLeaseLoss.ShouldBeFalse("the held commit was released when its lease was lost, before the worker stopped");
            store.HoldsEnded.ShouldBe(0);
            samples.Count.ShouldBe(samplesAtHold, "the held batch's dedup sample was published before the worker stopped");
            ingest.IsCompleted.ShouldBeFalse();

            store.RevealQueueStatus();
            await ingest.WaitAsync(test.Token);
            samplesAtIngest = samples.Count;
            meanAtIngest = recorder.DedupRatioMean;
        }
        finally
        {
            store.RevealQueueStatus();
            await ingest.WaitAsync(test.Token)
                .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await host.DisposeAsync();
        }

        store.PausedCommits.ShouldBe(1);
        store.HoldsReleasedByWorkerStop.ShouldBe(1, "the held commit was not let go by the worker stopping");
        store.HoldsReleasedByWatchdog.ShouldBe(0, "the held commit was let go by the watchdog, not by the worker stopping");
        samples.Count.ShouldBeGreaterThan(0);
        samplesAtIngest.ShouldBe(samplesAtHold + 1, "releasing the held commit did not publish exactly its batch's one dedup sample");
        samplesAtIngest.ShouldBe(samples.Count, "a dedup sample was published after ingestion returned, too late for the run's mean");
        meanAtIngest.ShouldNotBeNull().ShouldBe(samples.Mean, 1e-12);
    }

    [Fact]
    public async Task Teardown_WaitsForAServiceStillStoppingWhenTheCallerCancels()
    {
        // The caller cancels while the services are stopping, which cuts BackgroundService.StopAsync's wait short while the
        // service is still unwinding. Disposing the services under it would tear down what it still uses.
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");
        using var caller = new CancellationTokenSource();
        var slow = new SlowToStopService(onStopping: caller.Cancel);
        var host = EvalHost.Create(new ConfigurationBuilder().Build(), EvalRunner.NewRunId(DateTimeOffset.UtcNow), nachos =>
        {
            nachos.UseFakeAI();
            // A factory registration, so the container disposes it with the host.
            nachos.Services.AddSingleton<IHostedService>(_ => slow);
        });
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(
                () => host.IngestAsync([corpus], EvalRunner.QueueTimeout(EvalMode.Offline), caller.Token));
        }
        finally
        {
            await host.DisposeAsync();
        }

        slow.Stopped.ShouldBeTrue();
        slow.DisposedWhileRunning.ShouldBeFalse("the host was disposed while a service it had stopped was still unwinding");
    }

    [Fact]
    public async Task Teardown_GivesUpOnAServiceThatIgnoresItsStopAtTheShutdownLimitAndDisposesNothing()
    {
        // The limit covers each teardown as a whole, the wait for the service's work included: ingestion's stop reports the
        // stuck service once the limit expires, and disposal, waiting its own limit for the same work, reports it again
        // without disposing anything it may still use.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stuck = new StuckService();
        var host = CreateHost(stuck, shutdownTimeout: TimeSpan.FromSeconds(1));
        try
        {
            var stopError = await Should.ThrowAsync<TimeoutException>(
                () => host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token));
            stopError.Message.ShouldContain(nameof(StuckService));

            var disposeError = await Should.ThrowAsync<TimeoutException>(() => host.DisposeAsync().AsTask().WaitAsync(test.Token));
            disposeError.Message.ShouldContain(nameof(StuckService));
            stuck.Disposed.ShouldBeFalse("the host disposed its services while a service was still running");
        }
        finally
        {
            stuck.Finish();
        }

        // Once its work has ended, disposal completes the teardown.
        await stuck.ExecuteTask.ShouldNotBeNull().WaitAsync(test.Token);
        await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        stuck.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Teardown_GivesUpOnAStopThatBlocksItsCallerAtTheShutdownLimit()
    {
        // The stop blocks before it returns a task, so a host that invoked it on its own thread would never reach its deadline.
        // Each teardown runs off the test's thread, so one that blocks fails this test rather than hanging it.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var blocking = new BlockingStopService();
        var host = CreateHost(blocking, shutdownTimeout: TimeSpan.FromSeconds(1));
        try
        {
            var stopError = await Should.ThrowAsync<TimeoutException>(() =>
                Task.Run(() => host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None)).WaitAsync(test.Token));
            stopError.Message.ShouldContain(nameof(BlockingStopService));

            var disposeError = await Should.ThrowAsync<TimeoutException>(() =>
                Task.Run(() => host.DisposeAsync().AsTask()).WaitAsync(test.Token));
            disposeError.Message.ShouldContain(nameof(BlockingStopService));
            blocking.Disposed.ShouldBeFalse("the host disposed its services while a service's stop was still running");
        }
        finally
        {
            blocking.Release();
        }

        await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        blocking.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Teardown_GivesUpOnADisposalThatOutlivesTheShutdownLimit()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var blocking = new BlockingDisposeService();
        var host = CreateHost(blocking, shutdownTimeout: TimeSpan.FromSeconds(1));
        await host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token);
        try
        {
            var error = await Should.ThrowAsync<TimeoutException>(() => Task.Run(() => host.DisposeAsync().AsTask()).WaitAsync(test.Token));
            error.Message.ShouldContain("dispos");

            // Once the provider has entered disposal, disposing it again can return without waiting for the first call.
            await blocking.DisposeEntered.WaitAsync(test.Token);
            var retryError = await Should.ThrowAsync<TimeoutException>(() => Task.Run(() => host.DisposeAsync().AsTask()).WaitAsync(test.Token));
            retryError.Message.ShouldContain("dispos");
        }
        finally
        {
            blocking.Release();
        }

        await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        blocking.DisposeCalls.ShouldBe(1);
        blocking.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Teardown_RetriedWhileAStopOutlivesTheShutdownLimit_WaitsForThatStopWithoutStoppingAgain()
    {
        // A repeated stop of this service returns at once, as a stop already under way may, so a retry that stopped the service
        // again would take it for stopped and dispose its services while the first stop is still running.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var gated = new GatedStopService();
        var host = CreateHost(gated, shutdownTimeout: TimeSpan.FromSeconds(1));
        try
        {
            await Should.ThrowAsync<TimeoutException>(() =>
                host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token));
            var disposeError = await Should.ThrowAsync<TimeoutException>(() => host.DisposeAsync().AsTask().WaitAsync(test.Token));
            disposeError.Message.ShouldContain(nameof(GatedStopService));

            gated.StopCalls.ShouldBe(1, "the retry stopped the service again instead of waiting for its first stop");
            gated.Disposed.ShouldBeFalse("the host disposed its services while the service's first stop was still running");
        }
        finally
        {
            gated.Open();
        }

        // Once the first stop has finished, disposal completes the teardown.
        await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        gated.StopCalls.ShouldBe(1);
        gated.Disposed.ShouldBeTrue();
        gated.DisposedWhileStopping.ShouldBeFalse();
    }

    [Fact]
    public async Task Ingest_FailsOnAServiceWhoseWorkFaultsWithTheQueueDrained()
    {
        // Nothing is left to do, so the memory reads as complete however the work ended; the fault must still fail the run,
        // and only once the services started before the faulted one have stopped too.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var startedFirst = new SlowToStopService(onStopping: () => { });
        // With no work to wait for, the host stops its services at once, which could cancel this work before it faults;
        // so its start returns only once it has.
        var faulting = new FaultingService(faultsBeforeStartReturns: true);
        var host = EvalHost.Create(new ConfigurationBuilder().Build(), EvalRunner.NewRunId(DateTimeOffset.UtcNow), nachos =>
        {
            nachos.UseFakeAI();
            nachos.Services.AddSingleton<IHostedService>(_ => startedFirst);
            nachos.Services.AddSingleton<IHostedService>(_ => faulting);
        });
        try
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(
                () => host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token));

            error.Message.ShouldContain(nameof(FaultingService));
            error.Message.ShouldContain(nameof(ArgumentOutOfRangeException));
            error.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>();
            startedFirst.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeTrue("the fault was reported before every service had stopped");
        }
        finally
        {
            // Every service was stopped and forgotten, so disposal reports nothing more and disposes the container.
            await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        }

        faulting.Disposed.ShouldBeTrue();
        startedFirst.DisposedWhileRunning.ShouldBeFalse();
    }

    [Fact]
    public async Task Ingest_FailsAsSoonAsAServiceWorkFaultsWhileWorkIsOutstanding()
    {
        // The backlog never drains, so a host that looked only at the backlog would wait out the queue timeout; the fault is
        // reported instead, as soon as it is seen.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");
        var faulting = new FaultingService();
        var host = CreateHostWithEndlessBacklog(faulting, corpus);
        try
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(
                () => host.IngestAsync([corpus], TimeSpan.FromSeconds(10), CancellationToken.None).WaitAsync(test.Token));

            error.Message.ShouldContain(nameof(FaultingService));
            error.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>();
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        }

        faulting.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Ingest_AServiceWhoseWorkAndStopBothFail_ReportsTheWorkFailureAndKeepsTheStopFailure()
    {
        // The stop's exception, of a type the runner does not map to a failed run, must not hide the work's fault: the work
        // failure is reported, by service, as a failure the runner maps, with the stop's failure kept beside it.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var failing = new ShutdownFaultingService(workFaults: true, stopFails: true);
        var host = CreateHost(failing, shutdownTimeout: TimeSpan.FromSeconds(30));
        try
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(
                () => host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token));

            error.Message.ShouldStartWith($"{nameof(ShutdownFaultingService)}'s work failed");
            error.Message.ShouldContain(ShutdownFaultingService.WorkFault);
            error.Message.ShouldContain(ShutdownFaultingService.StopFault);
            var both = error.InnerException.ShouldBeOfType<AggregateException>().InnerExceptions;
            both.Count.ShouldBe(2);
            both[0].ShouldBeOfType<InvalidOperationException>().InnerException.ShouldBeOfType<ShutdownFaultException>()
                .Message.ShouldBe(ShutdownFaultingService.WorkFault);
            both[1].ShouldBeOfType<ShutdownFaultException>().Message.ShouldBe(ShutdownFaultingService.StopFault);
        }
        finally
        {
            // The service was stopped and forgotten, so disposal reports nothing more and disposes the container.
            await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        }

        failing.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Ingest_AServiceWhoseStopFails_ReportsTheStopFailureByService()
    {
        // The work ends as a stopped work should, but the stop itself fails with an exception the runner does not map: the
        // run cannot be trusted, so it is reported, by service, as a failure the runner maps.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var failing = new ShutdownFaultingService(workFaults: false, stopFails: true);
        var host = CreateHost(failing, shutdownTimeout: TimeSpan.FromSeconds(30));
        try
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(
                () => host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token));

            error.Message.ShouldStartWith($"{nameof(ShutdownFaultingService)}'s stop failed");
            error.Message.ShouldContain(ShutdownFaultingService.StopFault);
            error.InnerException.ShouldBeOfType<ShutdownFaultException>();
            failing.ExecuteTask.ShouldNotBeNull().IsCanceled.ShouldBeTrue();
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        }

        failing.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Ingest_TakesAWorkCancelledByItsStopAsStopped()
    {
        // The usual way a BackgroundService ends: its stopping token cancels its wait, and the OperationCanceledException
        // escapes. That is the stop working, not a failure.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancelled = new CancelledOnStopService();
        var host = CreateHost(cancelled, shutdownTimeout: TimeSpan.FromSeconds(30));

        await host.IngestAsync([], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None).WaitAsync(test.Token);
        await host.DisposeAsync().AsTask().WaitAsync(test.Token);

        cancelled.ExecuteTask.ShouldNotBeNull().IsCanceled.ShouldBeTrue();
        cancelled.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Ingest_CancelledByTheCaller_PropagatesTheCancellationOfAWorkStartedWithItsToken()
    {
        // The services are started with the caller's token, which BackgroundService links into their stopping tokens, so the
        // caller's cancellation cancels their work before they are asked to stop. That is a cancelled run, not a failed one,
        // during ingestion and in the disposal that stops the services afterwards.
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = new CancellationTokenSource();
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");
        var cancelled = new CancelledOnStopService();
        var host = CreateHostWithEndlessBacklog(cancelled, corpus);
        try
        {
            var ingest = host.IngestAsync([corpus], EvalRunner.QueueTimeout(EvalMode.Offline), caller.Token);
            await Task.WhenAny(cancelled.Started, ingest).WaitAsync(test.Token);
            ingest.IsCompleted.ShouldBeFalse("ingestion ended before the service started");
            await caller.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(() => ingest.WaitAsync(test.Token));
            // The work ends on its own continuation, perhaps after ingestion saw the cancellation; wait for it, so disposal
            // finds it cancelled before it asks the service to stop.
            await cancelled.ExecuteTask.ShouldNotBeNull().WaitAsync(test.Token)
                .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            cancelled.ExecuteTask.IsCanceled.ShouldBeTrue();
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(test.Token);
        }

        cancelled.Disposed.ShouldBeTrue();
    }

    /// <summary>
    /// A host running <paramref name="service"/> beside the worker over a backlog that never drains: every embedding the
    /// reconciler makes of a piece of <paramref name="corpus"/>'s messages fails, and it never gives up on one.
    /// </summary>
    private static EvalHost CreateHostWithEndlessBacklog(IHostedService service, EvalCorpus corpus)
    {
        var messages = corpus.Sessions.SelectMany(session => session.Messages).Select(message => message.Content).ToHashSet(StringComparer.Ordinal);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Embeddings:ChunkTokens"] = "4",
            ["Reconciler:EmbeddingMaxAttempts"] = "1000000",
        }).Build();
        var generator = new FailingEmbeddingGenerator(
            input => !messages.Contains(input) && messages.Any(message => message.Contains(input, StringComparison.Ordinal)));
        return EvalHost.Create(configuration, EvalRunner.NewRunId(DateTimeOffset.UtcNow), nachos =>
        {
            nachos.UseFakeAI().UseEmbeddingGenerator(_ => generator, _ => EmbeddingChunking.Cl100kBase());
            // A factory registration, so the container disposes it with the host.
            nachos.Services.AddSingleton<IHostedService>(_ => service);
        });
    }

    /// <summary>A host running <paramref name="service"/> beside the worker, its stop following the worker's.</summary>
    private static EvalHost CreateHost(IHostedService service, TimeSpan shutdownTimeout) =>
        EvalHost.Create(new ConfigurationBuilder().Build(), EvalRunner.NewRunId(DateTimeOffset.UtcNow), nachos =>
        {
            nachos.UseFakeAI();
            // A factory registration, so the container disposes it with the host.
            nachos.Services.AddSingleton<IHostedService>(_ => service);
        }, shutdownTimeout: shutdownTimeout);

    /// <summary>A service whose stop blocks its caller's thread, ignoring its token, until <see cref="Release"/>.</summary>
    private sealed class BlockingStopService : IHostedService, IDisposable
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _disposed;

        public bool Disposed => _disposed;

        public void Release() => _released.TrySetResult();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _released.Task.Wait(CancellationToken.None);
            return Task.CompletedTask;
        }

        public void Dispose() => _disposed = true;
    }

    /// <summary>A service whose disposal blocks its caller's thread until <see cref="Release"/>.</summary>
    private sealed class BlockingDisposeService : IHostedService, IDisposable
    {
        private readonly TaskCompletionSource _disposeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCalls;
        private volatile bool _disposed;

        public Task DisposeEntered => _disposeEntered.Task;

        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        /// <summary>True once a disposal has finished.</summary>
        public bool Disposed => _disposed;

        public void Release() => _released.TrySetResult();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCalls);
            _disposeEntered.TrySetResult();
            _released.Task.Wait(CancellationToken.None);
            _disposed = true;
        }
    }

    /// <summary>
    /// A service whose first stop, ignoring its token, runs until <see cref="Open"/>; any later stop returns at once. It records
    /// how often it was asked to stop and whether it was disposed before its first stop finished.
    /// </summary>
    private sealed class GatedStopService : IHostedService, IDisposable
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _stopCalls;
        private volatile bool _stopFinished;
        private volatile bool _disposed;
        private volatile bool _disposedWhileStopping;

        public int StopCalls => Volatile.Read(ref _stopCalls);

        public bool Disposed => _disposed;

        public bool DisposedWhileStopping => _disposedWhileStopping;

        public void Open() => _gate.TrySetResult();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _stopCalls) == 1 ? StopFirstAsync() : Task.CompletedTask;

        public void Dispose()
        {
            _disposedWhileStopping |= !_stopFinished;
            _disposed = true;
        }

        private async Task StopFirstAsync()
        {
            await _gate.Task.ConfigureAwait(false);
            _stopFinished = true;
        }
    }

    /// <summary>
    /// A background service whose start returns only once its work has been entered. .NET runs all of
    /// <c>ExecuteAsync</c> on the thread pool, so a host with nothing to wait for could otherwise stop the service, and
    /// cancel its work, before any of it had run.
    /// </summary>
    private abstract class RunningService : BackgroundService
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            // A start whose token is already cancelled never runs the work.
            await Task.WhenAny(_entered.Task, ExecuteTask!).ConfigureAwait(false);
        }

        protected sealed override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var work = RunAsync(stoppingToken);
            _entered.TrySetResult();
            return work;
        }

        protected abstract Task RunAsync(CancellationToken stoppingToken);
    }

    /// <summary>A service whose work faults soon after it starts, before it is asked to stop, as a worker's bad wait would.</summary>
    private sealed class FaultingService(bool faultsBeforeStartReturns = false) : RunningService
    {
        private volatile bool _disposed;

        public bool Disposed => _disposed;

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            if (faultsBeforeStartReturns)
            {
                await ExecuteTask!.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        public override void Dispose()
        {
            _disposed = true;
            base.Dispose();
        }

        protected override async Task RunAsync(CancellationToken stoppingToken)
        {
            // Past the start, so the fault is the work's rather than the start's; then a wait longer than Task.Delay allows,
            // as a reconciler configured with a 50-day interval makes.
            await Task.Yield();
            await Task.Delay(TimeSpan.FromDays(50), stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>A service whose work waits for its stopping token and lets the cancellation escape, as most do.</summary>
    private sealed class CancelledOnStopService : RunningService
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _disposed;

        public Task Started => _started.Task;

        public bool Disposed => _disposed;

        public override void Dispose()
        {
            _disposed = true;
            base.Dispose();
        }

        protected override async Task RunAsync(CancellationToken stoppingToken)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>A service whose work ignores its stopping token and runs until <see cref="Finish"/>.</summary>
    private sealed class StuckService : RunningService
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _disposed;

        public bool Disposed => _disposed;

        public void Finish() => _finished.TrySetResult();

        public override void Dispose()
        {
            _disposed = true;
            base.Dispose();
        }

        protected override Task RunAsync(CancellationToken stoppingToken) => _finished.Task;
    }

    /// <summary>
    /// A service that calls <paramref name="onStopping"/> once asked to stop, then takes a while to finish, as a worker
    /// handler finishing its unit does; it records being disposed before it finished.
    /// </summary>
    private sealed class SlowToStopService(Action onStopping) : RunningService
    {
        private volatile bool _stopped;
        private volatile bool _disposedWhileRunning;

        public bool Stopped => _stopped;

        public bool DisposedWhileRunning => _disposedWhileRunning;

        public override void Dispose()
        {
            _disposedWhileRunning |= ExecuteTask is { IsCompleted: false };
            base.Dispose();
        }

        protected override async Task RunAsync(CancellationToken stoppingToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stopped = true;
            onStopping();
            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Every <c>nachos.dedup.ratio</c> sample one <see cref="WorkerMetrics"/> publishes.</summary>
    private sealed class DedupSamples : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Lock _gate = new();
        private readonly List<double> _samples = [];

        public DedupSamples(WorkerMetrics metrics)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == metrics && instrument.Name == "nachos.dedup.ratio")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, ratio, _, _) =>
            {
                lock (_gate)
                {
                    _samples.Add(ratio);
                }
            });
            _listener.Start();
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _samples.Count;
                }
            }
        }

        public double Mean
        {
            get
            {
                lock (_gate)
                {
                    return _samples.Average();
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>The deterministic embeddings, except that a request holding any input <paramref name="fails"/> picks fails.</summary>
    private sealed class FailingEmbeddingGenerator(Func<string, bool> fails)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(new DeterministicEmbeddingGenerator())
    {
        private int _failures;

        public int Failures => Volatile.Read(ref _failures);

        public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var inputs = values.ToList();
            if (inputs.Any(fails))
            {
                Interlocked.Increment(ref _failures);
                throw new InvalidOperationException("The embedding provider rejected this input.");
            }

            return base.GenerateAsync(inputs, options, cancellationToken);
        }
    }
}
