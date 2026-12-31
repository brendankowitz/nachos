using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Deriver;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Dreaming;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Worker;
using Nachos.Hosting;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

/// <summary>
/// What the worker's services log when a model provider fails with an exception that echoes what it was sent: its types and
/// status, and in no entry of any category or level its message, its data or the exception itself.
/// </summary>
public sealed class ProviderFailureLogTests : IDisposable
{
    private const string Marker = "canary-text";
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    private readonly CapturedLogs _logs = new();

    public void Dispose() => _logs.Dispose();

    [Theory]
    [InlineData("chat", HttpStatusCode.ServiceUnavailable, "transient failure number")]
    [InlineData("chat", HttpStatusCode.BadRequest, "dead-lettering them")]
    [InlineData("embeddings", HttpStatusCode.ServiceUnavailable, "transient failure number")]
    [InlineData("embeddings", HttpStatusCode.BadRequest, "dead-lettering them")]
    public async Task TheQueueConsumer_NamesTheTypeAndStatusOfAModelFailure(string failing, HttpStatusCode status, string last)
    {
        using var chat = new TranscriptChatClient(transcript => failing == "chat"
            ? throw Failure(status)
            : [new ExtractedFact("Alice likes tea.", [transcript.TargetIds[0]])]);
        await using var fixture = Fixture(chat, new Failing(() => Failure(status)), builder => builder.AddNachosWorker());
        await fixture.SeedAsync();
        await fixture.SayAsync("A message.");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => _logs.Entries.Any(entry => entry.Text.Contains(last)), Step);

        ShouldNameTypeAndStatus<QueueConsumerService>(status, "Work unit ", last);
        _logs.Entries.Where(entry => entry.Category == typeof(QueueConsumerService).FullName && entry.Text.Contains("Failure: "))
            .ShouldAllBe(entry => entry.Text.Contains("; reason: none."), "a provider's data is no reason");
    }

    [Theory]
    [InlineData("length", FailureReasons.CutAtProfileLimit)]
    [InlineData("content_filter", FailureReasons.ContentFiltered)]
    [InlineData("not JSON", FailureReasons.InvalidJson)]
    [InlineData("vectors", FailureReasons.WrongVectors)]
    public async Task TheQueueConsumer_NamesTheReasonOfAFailedCheck(string failing, string reason)
    {
        using var transcripts = new TranscriptChatClient(transcript => [new ExtractedFact("Alice likes tea.", [transcript.TargetIds[0]])]);
        using var chat = new HookedChat(transcripts)
        {
            AfterCall = (_, response) => failing switch
            {
                "length" or "content_filter" => new ChatResponse(response.Messages) { FinishReason = new ChatFinishReason(failing) },
                "not JSON" => new ChatResponse(new ChatMessage(ChatRole.Assistant, Marker)),
                _ => response,
            },
        };
        await using var fixture = Fixture(chat, new WrongSize(), builder => builder.AddNachosWorker());
        await fixture.SeedAsync();
        await fixture.SayAsync("A message.");

        await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => _logs.Entries.Any(entry => entry.Text.Contains("dead-lettering them")), Step);

        ShouldNameReason<QueueConsumerService>(reason, "retrying in", "dead-lettering them");
    }

    [Fact]
    public async Task TheReconciler_NamesTheReasonOfWrongVectors()
    {
        using var chat = new TranscriptChatClient(_ => []);
        await using var fixture = Fixture(chat, new WrongSize());
        await fixture.SeedAsync();
        await fixture.Store.Conclusions.InsertAsync(
            WorkerFixture.WorkspaceId,
            [new NewConclusion("alice", "alice", null, ConclusionLevel.Explicit, "a fact", null, [], null)],
            CancellationToken.None);

        await RunReconcilerAsync(fixture, () => _logs.Entries.Any(entry => entry.Text.Contains("reconciler ticks in a row")));

        ShouldNameReason<ReconcilerService>(FailureReasons.WrongVectors, "Embedding Conclusion", "not transiently");
    }

    [Theory]
    [InlineData(true, false, "was interrupted by shutdown")]
    [InlineData(false, false, "failed after its lease was lost")]
    [InlineData(false, true, "stopped after its lease was lost")]
    public async Task TheQueueConsumer_NamesTheTypeOfAFailureThatEndsWithTheLease(bool stopping, bool cancelled, string expected)
    {
        await using var fixture = new WorkerFixture(configure: Capture);
        await fixture.SeedAsync();
        await fixture.SayAsync("A message.");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler!.Behavior = async (_, ct) =>
        {
            started.TrySetResult();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = ct.Register(stopped.SetResult);
            await stopped.Task;
            throw cancelled ? new OperationCanceledException(Marker, Failure(HttpStatusCode.BadGateway)) : Failure(HttpStatusCode.BadGateway);
        };

        var consumer = await fixture.StartConsumerAsync();
        await Pump.UntilAsync(fixture.Clock, () => started.Task.IsCompleted, Step);
        if (stopping)
        {
            await consumer.StopAsync(CancellationToken.None);
        }
        else
        {
            fixture.Store.RenewalFailure = lease => new LeaseLostException(lease.WorkUnitKey);
        }

        await Pump.UntilAsync(fixture.Clock, () => _logs.Entries.Any(entry => entry.Text.Contains(expected)), WorkerFixture.Lease / 6);

        ShouldNameTypeAndStatus<QueueConsumerService>(HttpStatusCode.BadGateway, expected);
    }

    [Theory]
    [InlineData(1, HttpStatusCode.BadRequest, "Embedding Conclusion", "not transiently")]
    [InlineData(2, HttpStatusCode.BadRequest, "one by one", "Embedding Conclusion", "not transiently")]
    [InlineData(2, HttpStatusCode.ServiceUnavailable, "in a way that would fail any input", "with transient failures")]
    public async Task TheReconciler_NamesTheTypeAndStatusOfAnEmbeddingFailure(int items, HttpStatusCode status, params string[] expected)
    {
        using var chat = new TranscriptChatClient(_ => []);
        await using var fixture = Fixture(chat, new Failing(() => Failure(status)));
        await fixture.SeedAsync();
        await fixture.Store.Conclusions.InsertAsync(
            WorkerFixture.WorkspaceId,
            [.. Enumerable.Range(0, items).Select(i =>
                new NewConclusion("alice", "alice", null, ConclusionLevel.Explicit, $"fact {i}", null, [], null))],
            CancellationToken.None);

        await RunReconcilerAsync(fixture, () => _logs.Entries.Any(entry => entry.Text.Contains("reconciler ticks in a row")));

        ShouldNameTypeAndStatus<ReconcilerService>(status, expected);
    }

    [Theory]
    [InlineData(true, "Chunking unchunked messages failed")]
    [InlineData(false, "A reconciler tick failed")]
    public async Task TheReconciler_NamesTheTypeOfAFailedStep(bool backfill, string expected)
    {
        await using var fixture = new WorkerFixture(handlerType: null, configure: Capture);
        await fixture.SeedAsync();
        fixture.Store.FailBackfill = backfill;
        fixture.Store.FailBacklog = !backfill;

        await RunReconcilerAsync(fixture, () => _logs.Entries.Any(entry => entry.Text.Contains(expected)));

        var entry = _logs.Entries.First(entry => entry.Text.Contains(expected));
        entry.Text.ShouldContain(typeof(InvalidOperationException).FullName!);
        entry.Text.ShouldNotContain("backfill failed");
        entry.Text.ShouldNotContain("The store is unavailable");
        entry.HasException.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, "Reading the dead-lettered card refreshes failed")]
    [InlineData(false, "Cleaning the card after the dead-lettered card refresh 7 failed")]
    public async Task TheReconciler_NamesTheTypeOfAFailureToSettleACardRefresh(bool reading, string expected)
    {
        await using var fixture = new WorkerFixture(handlerType: null, configure: Capture);
        await fixture.SeedAsync();
        fixture.Store.DreamsOverride = reading
            ? FailingCall<IDreamStore>.Create(
                fixture.Inner.Dreams, nameof(IDreamStore.ListDeadLetteredDeletionRefreshesAsync), new InvalidOperationException("poisoned"))
            : DreamHistoryTests.PoisonedDreams.Create(fixture.Inner.Dreams, poisoned: 7, real: 8);

        await RunReconcilerAsync(fixture, () => _logs.Entries.Any(entry => entry.Text.Contains(expected)));

        var entry = _logs.Entries.First(entry => entry.Text.Contains(expected));
        entry.Text.ShouldContain($"Failure: {typeof(InvalidOperationException).FullName}; provider status: none; SQL error: none");
        entry.Text.ShouldNotContain("poisoned");
        entry.HasException.ShouldBeFalse();
    }

    /// <summary>The specialist's failure is thrown by the model client here, so its text and data are what a provider wrote.</summary>
    [Theory]
    [InlineData(null, Marker, "none")]
    [InlineData(DreamPartialReason.ToolRoundCap, Marker, nameof(DreamPartialReason.ToolRoundCap))]
    [InlineData(null, $"{DreamSpecialistException.FinalAnswerIncomplete}: {Marker}", "none")]
    public async Task TheOmniDream_NamesTheTypeAndReasonOfAFailedSpecialist(DreamPartialReason? reason, string message, string named)
    {
        await using var host = new DreamHost(services: Capture);
        await host.SeedAsync();
        await host.DeriveAsync("alice drinks tea");
        await host.ScheduleAsync(DreamHost.Omni());
        host.Model.BeforeCall = call => call == 1
            ? throw new DreamSpecialistException(message, reason) { Data = { ["body"] = Marker } }
            : Task.CompletedTask;
        host.Chat.EnqueueText("no pattern yet");

        await host.HandleAsync(await host.LeaseAsync());

        _logs.Entries.ShouldAllBe(entry => !entry.Text.Contains(Marker));
        var entry = _logs.Entries.Single(entry => entry.Category == typeof(OmniDream).FullName && entry.Text.Contains("its phase commits nothing"));
        entry.HasException.ShouldBeFalse();
        entry.Text.ShouldContain($"; reason: {named}.");
        entry.Text.ShouldContain($"Failure: {typeof(DreamSpecialistException).FullName}; provider status: none");
        entry.Text.ShouldContain($"at {typeof(OmniDream).FullName}.{nameof(OmniDream.RunAsync)}");
    }

    [Fact]
    public async Task AnUnansweredStartupProbe_IsLoggedByItsTypeAndStatus()
    {
        using var chat = new TranscriptChatClient(_ => []);
        await using var fixture = Fixture(chat, new Failing(() => Failure(HttpStatusCode.ServiceUnavailable)));

        await SpaceCheck(fixture).StartAsync(CancellationToken.None);

        ShouldNameTypeAndStatus<EmbeddingSpaceCheck>(HttpStatusCode.ServiceUnavailable, "dimension probe could not complete");
    }

    /// <summary>The host logs the exception a hosted service fails to start with, so it must not hold the provider's.</summary>
    [Fact]
    public async Task ARefusedStartupProbe_FailsStartupWithItsTypeAndStatus()
    {
        using var chat = new TranscriptChatClient(_ => []);
        await using var fixture = Fixture(chat, new Failing(() => Failure(HttpStatusCode.NotFound)));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => SpaceCheck(fixture).StartAsync(CancellationToken.None));

        error.ToString().ShouldNotContain(Marker);
        error.Message.ShouldContain(typeof(HttpRequestException).FullName!);
        error.Message.ShouldContain("404");
        _logs.Entries.ShouldAllBe(entry => !entry.Text.Contains(Marker));
    }

    private void ShouldNameTypeAndStatus<TService>(HttpStatusCode status, params string[] messages)
    {
        _logs.Entries.ShouldAllBe(entry => !entry.Text.Contains(Marker));
        foreach (var message in messages)
        {
            var entries = _logs.Entries.Where(entry => entry.Category == typeof(TService).FullName && entry.Text.Contains(message)).ToList();
            entries.ShouldNotBeEmpty(message);
            entries.ShouldAllBe(entry => entry.Text.Contains($"{typeof(HttpRequestException).FullName} <- {typeof(FormatException).FullName}"));
            entries.ShouldAllBe(entry => entry.Text.Contains($"status: {(int)status}"));
        }
    }

    private void ShouldNameReason<TService>(string reason, params string[] messages)
    {
        _logs.Entries.ShouldAllBe(entry => !entry.Text.Contains(Marker));
        foreach (var message in messages)
        {
            var entries = _logs.Entries.Where(entry => entry.Category == typeof(TService).FullName && entry.Text.Contains(message)).ToList();
            entries.ShouldNotBeEmpty(message);
            entries.ShouldAllBe(entry => entry.Text.Contains($"; reason: {reason}."), message);
        }
    }

    private static HttpRequestException Failure(HttpStatusCode status) =>
        new($"cannot process '{Marker}'", new FormatException($"near '{Marker}'"), status) { Data = { ["body"] = Marker, ["nachos.failure_reason"] = Marker } };

    private WorkerFixture Fixture(IChatClient chat, IEmbeddingGenerator<string, Embedding<float>> embeddings, Action<NachosBuilder>? configure = null) =>
        new(
            handlerType: null,
            configure: builder =>
            {
                builder.UseChatClient((_, _) => chat).UseEmbeddingGenerator(_ => embeddings, _ => EmbeddingChunking.Cl100kBase());
                configure?.Invoke(builder);
                Capture(builder);
            },
            configureNachos: options =>
            {
                options.Deriver.EligibilityTokens = 0;
                options.Deriver.MaxAge = TimeSpan.Zero;
                options.Deriver.MaxAttempts = 2;
            },
            configureWorker: options => options.TransientFailuresBeforeError = 2);

    /// <summary>Real loggers for every category, the libraries' included.</summary>
    private void Capture(NachosBuilder builder) => Capture(builder.Services);

    private void Capture(IServiceCollection services)
    {
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        services.Replace(ServiceDescriptor.Singleton(typeof(ILogger<>), typeof(Logger<>)));
    }

    private static EmbeddingSpaceCheck SpaceCheck(WorkerFixture fixture) =>
        fixture.Services.GetServices<IHostedService>().OfType<EmbeddingSpaceCheck>().Single();

    private static async Task RunReconcilerAsync(WorkerFixture fixture, Func<bool> done)
    {
        var options = new ReconcilerOptions { FailedEmbeddingTicksBeforeError = 2 };
        using var reconciler = new ReconcilerService(
            fixture.Store,
            fixture.Clock,
            Options.Create(options),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Metrics,
            fixture.Services.GetRequiredService<ILogger<ReconcilerService>>(),
            fixture.Services.GetService<IEmbeddingGenerator<string, Embedding<float>>>(),
            new MessageChunker(EmbeddingChunking.Cl100kBase(), chunkTokens: 40));
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await Pump.UntilAsync(fixture.Clock, done, options.Interval);
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    private sealed class Failing(Func<Exception> failure) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromException<GeneratedEmbeddings<Embedding<float>>>(failure());

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>One vector of the wrong size for each text.</summary>
    private sealed class WrongSize : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[3]))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>Every entry of every category and level, with its state, its exceptions and their data as text.</summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Text, bool HasException)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturedLogs logs, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var parts = new List<string> { formatter(state, exception) };
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                {
                    parts.AddRange(values.Select(value => $"{value.Key}={value.Value}"));
                }

                for (var current = exception; current is not null; current = current.InnerException)
                {
                    parts.Add(current.ToString());
                    parts.AddRange(current.Data.Cast<DictionaryEntry>().Select(entry => $"{entry.Key}={entry.Value}"));
                }

                logs.Entries.Enqueue((category, string.Join('\n', parts), exception is not null));
            }
        }
    }
}
