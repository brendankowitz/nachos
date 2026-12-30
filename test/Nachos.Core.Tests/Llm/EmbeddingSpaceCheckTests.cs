using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Llm;
using Nachos.DataLayer.InMemory;
using NSubstitute;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

public sealed class EmbeddingSpaceCheckTests
{
    private const string Fake = DeterministicEmbeddingGenerator.ModelId;
    private const string Azure = "text-embedding-3-small";

    private readonly InMemoryMemoryStore _store = new(TimeProvider.System);

    private readonly StopRecorder _lifetime = new();

    private readonly EmbeddingSpaceGate _gate = new();

    private EmbeddingSpaceCheck Check(
        IEmbeddingGenerator<string, Embedding<float>> generator, ILogger<EmbeddingSpaceCheck>? logger = null, IMemoryStore? store = null)
    {
        var scopes = new ServiceCollection().AddSingleton(store ?? _store).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new(generator, scopes, _gate, logger ?? NullLogger<EmbeddingSpaceCheck>.Instance, _lifetime);
    }

    /// <summary>The generator as the pipeline wraps it: behind <see cref="_gate"/>.</summary>
    private GatedEmbeddingGenerator Gated() => new(new DeterministicEmbeddingGenerator(), _gate);

    /// <summary>
    /// A store that cannot be reached for the first <paramref name="failures"/> stamp reads, then reads <paramref name="stamp"/>.
    /// </summary>
    private static IMemoryStore FlakyStore(int failures, EmbeddingSpace stamp, Exception? failure = null, bool unavailable = true)
    {
        var embeddings = Substitute.For<IEmbeddingStore>();
        var reads = 0;
        embeddings.GetSpaceAsync(Arg.Any<CancellationToken>()).Returns(_ => ++reads <= failures
            ? Task.FromException<EmbeddingSpace?>(failure ?? new TimeoutException("the database is not up yet"))
            : Task.FromResult<EmbeddingSpace?>(stamp));
        var store = Substitute.For<IMemoryStore>();
        store.Embeddings.Returns(embeddings);
        store.IsTransientFailure(Arg.Any<Exception>()).Returns(unavailable);
        store.IsUnavailableFailure(Arg.Any<Exception>()).Returns(unavailable);
        return store;
    }

    [Fact]
    public async Task StoreUnavailableAtStartup_EmbeddingsWait_ThenRunOnceTheRecheckMatches()
    {
        using var generator = Gated();
        using var check = Check(generator, store: FlakyStore(failures: 2, new EmbeddingSpace(Fake, VectorSpace.Dimensions)));

        await check.StartAsync(default);
        var held = generator.GenerateAsync(["held back"]);

        _gate.IsOpen.ShouldBeFalse();
        held.IsCompleted.ShouldBeFalse();
        (await held.WaitAsync(TimeSpan.FromSeconds(30))).Count.ShouldBe(1);
        _gate.IsOpen.ShouldBeTrue();
        _lifetime.Stopped.Task.IsCompleted.ShouldBeFalse();
        await check.StopAsync(default);
    }

    [Fact]
    public async Task StoreUnavailableAtStartup_RecheckMismatch_KeepsEmbeddingsHeldAndStopsTheHostWithExitCode1()
    {
        using var generator = Gated();
        using var check = Check(generator, store: FlakyStore(failures: 2, new EmbeddingSpace(Azure, VectorSpace.Dimensions)));
        try
        {
            await check.StartAsync(default);
            var held = generator.GenerateAsync(["held back"]);

            await _lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await check.StopAsync(default);

            Environment.ExitCode.ShouldBe(1);
            held.IsCompleted.ShouldBeFalse();
            _gate.IsOpen.ShouldBeFalse();
        }
        finally
        {
            Environment.ExitCode = 0;
        }
    }

    [Fact]
    public async Task HeldEmbedding_Cancelled_ThrowsOperationCanceled()
    {
        using var generator = Gated();
        _gate.Close();
        using var cancel = new CancellationTokenSource();

        var held = generator.GenerateAsync(["held back"], cancellationToken: cancel.Token);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => held);
    }

    [Fact]
    public async Task Probe_NeverWaitsOnTheGate()
    {
        using var generator = Gated();
        _gate.Close();

        await Check(generator).StartAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task StoreUnavailable_StopCancelsTheRecheck()
    {
        using var check = Check(new DeterministicEmbeddingGenerator(), store: FlakyStore(failures: int.MaxValue, new EmbeddingSpace(Fake, VectorSpace.Dimensions)));
        await check.StartAsync(default);

        await check.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));

        _lifetime.Stopped.Task.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ShutdownDuringARecheck_IsNotAVerdict_EvenWhenTheStoreThrowsSomethingElse()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        async Task<EmbeddingSpace?> FailOnceCancelled(CancellationToken ct)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }

            // What a provider may throw instead of OperationCanceledException once its call is cancelled.
            throw new InvalidOperationException("Operation cancelled by user.");
        }

        var embeddings = Substitute.For<IEmbeddingStore>();
        embeddings.GetSpaceAsync(Arg.Any<CancellationToken>()).Returns(call => ++reads == 1
            ? Task.FromException<EmbeddingSpace?>(new TimeoutException("the database is not up yet"))
            : FailOnceCancelled(call.Arg<CancellationToken>()));
        var store = Substitute.For<IMemoryStore>();
        store.Embeddings.Returns(embeddings);
        store.IsUnavailableFailure(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        using var check = Check(new DeterministicEmbeddingGenerator(), store: store);
        await check.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await check.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));

        _lifetime.Stopped.Task.IsCompleted.ShouldBeFalse();
        Environment.ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task LongOutage_LogsTheStackOnce_ThenOneLinePerAttempt()
    {
        var logger = new WarningLogger();
        using var generator = Gated();
        // Unreachable at startup and for the first two rechecks, then stamped with the configured model.
        using var check = Check(generator, logger, FlakyStore(failures: 3, new EmbeddingSpace(Fake, VectorSpace.Dimensions)));

        await check.StartAsync(default);
        await _gate.WaitAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        await check.StopAsync(default);

        logger.WarningsWithException.ShouldBe(2); // the startup warning and the first recheck failure
        logger.Warnings.ShouldBe(3);
    }

    [Fact]
    public async Task StopAfterDispose_IsANoOp()
    {
        var check = Check(new DeterministicEmbeddingGenerator(), store: FlakyStore(failures: int.MaxValue, new EmbeddingSpace(Fake, VectorSpace.Dimensions)));
        await check.StartAsync(default);

        check.Dispose();

        await check.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StopThenDisposeWithAQueuedRecheck_NeverFaultsStop()
    {
        // StartAsync queues the recheck on the thread pool; Stop cancels it and Dispose follows before the queued delegate
        // has run. The delegate must not read the (now disposed) cancellation source, or the recheck faults and so does Stop.
        var store = FlakyStore(failures: int.MaxValue, new EmbeddingSpace(Fake, VectorSpace.Dimensions));
        for (var i = 0; i < 500; i++)
        {
            var check = Check(new DeterministicEmbeddingGenerator(), store: store);
            try
            {
                await check.StartAsync(default);
                var stop = check.StopAsync(default);
                check.Dispose();

                await stop.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                check.Dispose();
            }
        }

        _lifetime.Stopped.Task.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public void StopRacingDispose_NeverThrows()
    {
        // A host may dispose its services while it stops them (WebApplicationFactory does). Each iteration releases a StopAsync
        // and a Dispose of a fresh instance together; many iterations are needed to hit the narrow window between the
        // disposed check and the cancel.
        const int Iterations = 20_000;
        var checks = Enumerable.Range(0, Iterations).Select(_ => Check(new DeterministicEmbeddingGenerator())).ToArray();
        var failures = new List<Exception>();
        using var barrier = new Barrier(2);

        void Record(Exception exception)
        {
            lock (failures)
            {
                failures.Add(exception);
            }
        }

        // Every exception, including the barrier's, is recorded rather than escaping a raw thread; a worker that fails to
        // rendezvous leaves the barrier so its partner is not stranded. Background threads cannot keep the test host alive.
        Thread Worker(Action<EmbeddingSpaceCheck> act) => new(() =>
        {
            try
            {
                foreach (var check in checks)
                {
                    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                    {
                        throw new TimeoutException("barrier");
                    }

                    try
                    {
                        act(check);
                    }
                    catch (Exception exception)
                    {
                        Record(exception);
                    }
                }
            }
            catch (Exception exception)
            {
                Record(exception);
                try
                {
                    barrier.RemoveParticipant();
                }
                catch (Exception)
                {
                    // Already removed or disposed: nothing left to release.
                }
            }
        })
        {
            IsBackground = true,
        };

        var stopper = Worker(check => check.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult());
        var disposer = Worker(check => check.Dispose());

        stopper.Start();
        disposer.Start();
        var overallTimeout = TimeSpan.FromMinutes(5);
        var deadline = Stopwatch.StartNew();
        var stopperDone = stopper.Join(overallTimeout);
        var remaining = overallTimeout - deadline.Elapsed;
        var disposerDone = disposer.Join(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);

        int failureCount;
        string failureSummary;
        lock (failures)
        {
            failureCount = failures.Count;
            failureSummary = string.Join(Environment.NewLine, failures.Take(3));
        }

        stopperDone.ShouldBeTrue($"the stopping thread did not finish: {failureSummary}");
        disposerDone.ShouldBeTrue($"the disposing thread did not finish: {failureSummary}");
        failureCount.ShouldBe(0, failureSummary);
    }

    [Fact]
    public async Task StoreFailureThatIsNotAvailability_FailsStartup()
    {
        var missingTable = new InvalidOperationException("Schema is stamped current but table EmbeddingSpace is missing.");
        using var check = Check(
            new DeterministicEmbeddingGenerator(),
            store: FlakyStore(failures: 1, new EmbeddingSpace(Fake, VectorSpace.Dimensions), missingTable, unavailable: false));

        (await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(default))).ShouldBeSameAs(missingTable);
        _gate.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public async Task InvalidModelId_FailsStartup()
    {
        using var generator = new NamedGenerator(new string('m', EmbeddingSpace.MaxModelLength + 1));

        await Should.ThrowAsync<ArgumentException>(() => Check(generator).StartAsync(default));
    }

    private async Task<(string Workspace, string Session)> NewSessionAsync()
    {
        await _store.Workspaces.GetOrCreateAsync("w", null, null, default);
        await _store.Sessions.GetOrCreateAsync("w", "s", null, null, null, default);
        await _store.Sessions.AddPeersAsync("w", "s", new Dictionary<string, SessionPeerConfig> { ["alice"] = new(), ["bob"] = new() }, default);
        return ("w", "s");
    }

    private async Task SeedConclusionVectorAsync(string model)
    {
        var (workspace, session) = await NewSessionAsync();
        var vector = new float[VectorSpace.Dimensions];
        vector[0] = 1;
        await _store.Conclusions.InsertAsync(
            workspace,
            [new NewConclusion("alice", "bob", session, ConclusionLevel.Explicit, "bob likes tea", vector, [], new JsonObject { [VectorSpace.ModelMetadataKey] = model })],
            default);
    }

    [Fact]
    public async Task Mismatch_FailsWithResetCommand()
    {
        await _store.Embeddings.StampSpaceAsync(new EmbeddingSpace(Azure, VectorSpace.Dimensions), default);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Check(new DeterministicEmbeddingGenerator()).StartAsync(default));

        error.Message.ShouldBe(
            $"Embedding model '{Fake}' does not match the database's '{Azure}'. " +
            $"Run 'nachos embeddings reset --model {Fake}' to re-embed, or configure '{Azure}'.");
    }

    [Fact]
    public async Task Unstamped_NoVectors_Stamps()
    {
        var (workspace, session) = await NewSessionAsync();
        await _store.Messages.AppendAsync(workspace, session, new MessageAppend([new NewMessage("bob", "hi", 1, null, null)], Chunks: [["hi"]]), default);

        await Check(new DeterministicEmbeddingGenerator()).StartAsync(default);

        (await _store.Embeddings.GetSpaceAsync(default)).ShouldBe(new EmbeddingSpace(Fake, VectorSpace.Dimensions));
    }

    [Fact]
    public async Task Unstamped_MatchingRecordedModel_Stamps()
    {
        await SeedConclusionVectorAsync(Fake);

        await Check(new DeterministicEmbeddingGenerator()).StartAsync(default);

        (await _store.Embeddings.GetSpaceAsync(default))!.Model.ShouldBe(Fake);
    }

    [Fact]
    public async Task Unstamped_OtherRecordedModel_Fails()
    {
        await SeedConclusionVectorAsync(Azure);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Check(new DeterministicEmbeddingGenerator()).StartAsync(default));

        error.Message.ShouldBe(EmbeddingSpaceCheck.MismatchMessage(Fake, Azure));
        (await _store.Embeddings.GetSpaceAsync(default)).ShouldBeNull();
    }

    [Fact]
    public async Task Unstamped_ChunkVectors_Fail_BecauseTheyRecordNoModel()
    {
        var (workspace, session) = await NewSessionAsync();
        await _store.Messages.AppendAsync(workspace, session, new MessageAppend([new NewMessage("bob", "hi", 1, null, null)], Chunks: [["hi"]]), default);
        var chunk = (await _store.Embeddings.ListPendingAsync(10, default)).Single();
        var vector = new float[VectorSpace.Dimensions];
        vector[1] = 1;
        await _store.Embeddings.SaveAsync(chunk, vector, Fake, default);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Check(new DeterministicEmbeddingGenerator()).StartAsync(default));

        error.Message.ShouldBe(EmbeddingSpaceCheck.MismatchMessage(Fake, "(not recorded)"));
    }

    [Fact]
    public async Task Reset_MarksAllPendingAndRestamps()
    {
        await _store.Embeddings.StampSpaceAsync(new EmbeddingSpace(Azure, VectorSpace.Dimensions), default);
        await SeedConclusionVectorAsync(Azure);
        await Should.ThrowAsync<InvalidOperationException>(() => Check(new DeterministicEmbeddingGenerator()).StartAsync(default));

        (await _store.Embeddings.ResetSpaceAsync(EmbeddingSpaceCheck.SpaceOf(Fake), 100, default)).ShouldBe(1);

        await Check(new DeterministicEmbeddingGenerator()).StartAsync(default);
        (await _store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, default)).ShouldBe(1);
    }

    [Theory]
    [InlineData("bge-small-en-v1.5", 384)]
    [InlineData("all-minilm-l6-v2", 384)]
    [InlineData(Fake, VectorSpace.Dimensions)]
    [InlineData(Azure, VectorSpace.Dimensions)]
    public void SpaceOf_RecordsTheModelsOwnSize(string model, int dimensions)
    {
        EmbeddingSpaceCheck.SpaceOf(model).ShouldBe(new EmbeddingSpace(model, dimensions));
    }

    [Fact]
    public async Task Mismatch_FailsStartupWithActionableMessage()
    {
        var check = Check(new DeterministicEmbeddingGenerator(dimensions: 768));

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => check.StartAsync(CancellationToken.None));

        error.Message.ShouldContain("768");
        error.Message.ShouldContain("1536");
        error.Message.ShouldContain("Embeddings:RequestDimensions");
    }

    [Fact]
    public async Task NoEmbeddingForTheProbe_FailsStartupWithActionableMessage()
    {
        var check = Check(new EmptyGenerator());

        var error = await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));

        error.Message.ShouldContain("returned 0 embeddings");
    }

    [Fact]
    public async Task MatchingDimensions_StartsNormally()
    {
        await Check(new DeterministicEmbeddingGenerator()).StartAsync(CancellationToken.None);
    }

    public static TheoryData<string, Exception> PassingFailures => new()
    {
        { "connection error", new HttpRequestException("refused") },
        { "503", new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable) },
        { "403 while a role propagates", new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden) },
        { "timeout", new TimeoutException() },
    };

    [Theory]
    [MemberData(nameof(PassingFailures))]
    public async Task TransientOrAuthorizationProbeFailure_LogsAWarning_AndStartupContinues(string name, Exception failure)
    {
        var logger = new WarningLogger();
        var check = Check(new ThrowingGenerator(failure), logger);

        await check.StartAsync(CancellationToken.None);

        logger.Warnings.ShouldBe(1, name);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task RefusedProbe_FailsStartup(HttpStatusCode status)
    {
        var refusal = new HttpRequestException("refused", null, status);
        var check = Check(new ThrowingGenerator(refusal));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));

        error.InnerException.ShouldBeNull();
        error.Message.ShouldContain($"Failure: {typeof(HttpRequestException).FullName}; provider status: {(int)status}");
        error.Message.ShouldContain("The generator reports no model name");
    }

    /// <summary>The message replaces the provider's exception, so it alone must say what to correct.</summary>
    [Fact]
    public async Task RefusedProbe_NamesTheConfiguredModelAndTheSettingsToCheck()
    {
        var refusal = new HttpRequestException("refused", null, HttpStatusCode.NotFound);
        var check = Check(new ThrowingGenerator(refusal, model: "my-deployment"));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));

        error.Message.ShouldContain("'my-deployment'");
        error.Message.ShouldContain("AzureOpenAI:EmbeddingDeployment");
        error.Message.ShouldContain("Embeddings:RequestDimensions");
    }

    /// <summary>The host logs what startup throws, so a provider's failure that the cancellation caused is left out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStartupCancelledDuringTheProbe_ThrowsTheCancellationWithoutTheProvidersException(bool wrapped)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var failure = new HttpRequestException("canary-text");
        var check = Check(new ThrowingGenerator(wrapped ? new OperationCanceledException("canary-text", failure) : failure));

        var error = await Should.ThrowAsync<OperationCanceledException>(() => check.StartAsync(cancelled.Token));

        error.CancellationToken.ShouldBe(cancelled.Token);
        error.InnerException.ShouldBeNull();
        error.ToString().ShouldNotContain("canary-text");
    }

    [Fact]
    public async Task CancelledStartup_StillPropagates()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var check = Check(new ThrowingGenerator(new OperationCanceledException(cancelled.Token)));

        await Should.ThrowAsync<OperationCanceledException>(() => check.StartAsync(cancelled.Token));
    }

    /// <summary>A working 1536-dimension generator that reports <paramref name="model"/> as its model id.</summary>
    private sealed class NamedGenerator(string model) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly DeterministicEmbeddingGenerator _inner = new();

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.GenerateAsync(values, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("test", defaultModelId: model) : null;

        public void Dispose() => _inner.Dispose();
    }

    private sealed class StopRecorder : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stopped.TrySetResult();
    }

    private sealed class ThrowingGenerator(Exception failure, string? model = null) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromException<GeneratedEmbeddings<Embedding<float>>>(failure);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            model is not null && serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata(defaultModelId: model) : null;

        public void Dispose()
        {
        }
    }

    private sealed class EmptyGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>());

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class WarningLogger : ILogger<EmbeddingSpaceCheck>
    {
        private int _warnings;
        private int _warningsWithException;

        public int Warnings => Volatile.Read(ref _warnings);

        public int WarningsWithException => Volatile.Read(ref _warningsWithException);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Interlocked.Increment(ref _warnings);
                if (exception is not null)
                {
                    Interlocked.Increment(ref _warningsWithException);
                }
            }
        }
    }
}
