using System.Diagnostics;
using System.Text.Json.Nodes;
using Azure.Identity;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core;
using Nachos.Core.Configuration;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.DataLayer.InMemory;
using Nachos.Hosting;

namespace Nachos.Evals;

/// <summary>
/// Nachos hosted in-process for an eval run: the in-memory store, the worker and the run's AI, built as the API host builds
/// them (<c>AddNachos</c>, <c>AddNachosWorker</c>). Each corpus gets a fresh workspace named for the corpus and the run, so
/// runs sharing a process never read each other's memory or usage.
/// </summary>
/// <remarks>
/// Every message of every corpus is appended before the worker starts, and the worker then takes one unit at a time with
/// every unit due at once, so the Deriver's batches, and with them its token use and dedup ratio, do not depend on timing.
/// Questions are asked only once the memory is complete and the worker has stopped (<see cref="IngestAsync"/>). Not
/// thread-safe.
/// </remarks>
internal sealed class EvalHost : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>The generic host's default shutdown timeout.</summary>
    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Settings under the caller's configuration, which may override any of them.</summary>
    private static readonly Dictionary<string, string?> Defaults = new()
    {
        // The corpora are far below the Deriver's 512-token threshold, and a run cannot wait its 30 minutes.
        ["Nachos:Deriver:EligibilityTokens"] = "1",
        ["Nachos:Deriver:MaxAge"] = "00:00:00",
        ["Worker:MaxConcurrency"] = "1",
        ["Worker:IdleDelay"] = "00:00:00.050",
        ["Worker:MaxIdleDelay"] = "00:00:00.250",
        ["Reconciler:Interval"] = "00:00:00.100",
        ["Reconciler:MaxInterval"] = "00:00:00.500",
    };

    private readonly ServiceProvider _services;
    private readonly FailedEmbeddingsStore _store;
    private readonly string _runId;
    private readonly TimeSpan _shutdownTimeout;
    private readonly List<IHostedService> _started = [];
    private bool _workerRan;

    /// <summary>
    /// The token the hosted services were started with, which a <see cref="BackgroundService"/> links into its stopping
    /// token: a work cancelled through it was asked to stop.
    /// </summary>
    private CancellationToken _startedWith;

    /// <summary>
    /// The stop of the last service in <see cref="_started"/>, joined with its work, once begun. Kept until it completes, so a
    /// later teardown waits for that stop rather than stopping the service again, which might return before the first ends.
    /// </summary>
    private Task? _stopping;

    /// <summary>The container's disposal once begun, kept so a later disposal waits for it instead of reporting it done.</summary>
    private Task? _disposal;

    private EvalHost(ServiceProvider services, FailedEmbeddingsStore store, string runId, TimeSpan shutdownTimeout)
    {
        _services = services;
        _store = store;
        _runId = runId;
        _shutdownTimeout = shutdownTimeout;
    }

    /// <summary>The offline AI: the fake chat client and the <see cref="DeterministicEmbeddingGenerator"/>.</summary>
    public static Action<NachosBuilder> FakeAI { get; } = nachos => nachos.UseFakeAI();

    public IMemoryStore Store => _store;

    public LlmOptions Llm => _services.GetRequiredService<IOptions<LlmOptions>>().Value;

    public WorkerMetrics WorkerMetrics => _services.GetRequiredService<WorkerMetrics>();

    public NachosChatClients ChatClients => _services.GetRequiredService<NachosChatClients>();

    /// <summary>The run's embedding generator, as the hosting pipeline wrapped it (with its OpenTelemetry stage).</summary>
    public IEmbeddingGenerator<string, Embedding<float>> Embeddings =>
        _services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

    /// <summary>
    /// Azure OpenAI through <c>DefaultAzureCredential</c> and the approved <paramref name="live"/> settings, which replace any
    /// <c>AzureOpenAI</c> configuration. A profile without a <see cref="ModelProfile.Model"/> is given the chat deployment,
    /// the deployment it calls anyway, so a call whose response names no model is still attributed to one.
    /// </summary>
    public static Action<NachosBuilder> AzureOpenAI(LiveSettings live) => nachos =>
    {
        nachos.UseAzureOpenAI(new DefaultAzureCredential(), azure =>
        {
            azure.Endpoint = live.Endpoint;
            azure.ChatDeployment = live.ChatDeployment;
            azure.EmbeddingDeployment = live.EmbeddingDeployment;
        });
        nachos.Services.PostConfigure<LlmOptions>(llm =>
        {
            foreach (var profile in llm.Profiles.Values)
            {
                profile.Model ??= live.ChatDeployment;
            }
        });
    };

    /// <param name="runId">Names the run's workspaces; hosts given the same id address the same workspaces.</param>
    /// <param name="useAI">Selects the chat client and embedding generator, such as <see cref="FakeAI"/>.</param>
    /// <param name="store">An existing store to read instead of a new in-memory one; the host does not own it.</param>
    /// <param name="shutdownTimeout">
    /// How long one teardown, ingestion's stop or disposal, may wait in all for the hosted services to stop and their work to
    /// end, and disposal for the container; by default the generic host's 30 seconds.
    /// </param>
    public static EvalHost Create(
        IConfiguration configuration, string runId, Action<NachosBuilder> useAI, IMemoryStore? store = null, TimeSpan? shutdownTimeout = null)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(Defaults).AddConfiguration(configuration).Build();
        var clock = new WholeSecondClock();
        // The in-memory store UseInMemory registers, built here so the run can read which embeddings were given up on.
        var memory = new FailedEmbeddingsStore(store ?? new InMemoryMemoryStore(clock));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(settings);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(typeof(ILogger<>), typeof(StderrLogger<>));
        services.AddNachos(nachos =>
        {
            nachos.UseInMemory();
            useAI(nachos);
            nachos.AddNachosWorker();
        });
        services.Configure<NachosOptions>(settings.GetSection("Nachos"));
        services.Replace(ServiceDescriptor.Singleton<IMemoryStore>(memory));

        return new EvalHost(
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }), memory, runId,
            shutdownTimeout ?? DefaultShutdownTimeout);
    }

    public string Workspace(EvalCorpus corpus) => $"{corpus.Id}-{_runId}";

    /// <summary>
    /// Builds every corpus's memory: its peers, its sessions with every speaker a member observing the others, then every
    /// message with its <c>created_at</c>; then starts the hosted services, waits until the work queue is idle and nothing
    /// is left to embed, and stops them again.
    /// </summary>
    /// <remarks>
    /// A drained queue does not end ingestion: the Deriver's commit completes its unit, and only then does the Deriver
    /// publish that batch's <c>nachos.dedup.ratio</c> sample, so the last sample can still be on its way. Stopping waits for
    /// every running handler, so when this returns every sample has been published to a <see cref="UsageRecorder"/>
    /// created before it, and nothing more will be; questions are then asked with the worker stopped.
    /// </remarks>
    /// <exception cref="TimeoutException">
    /// The memory was not complete within <paramref name="timeout"/>, or a hosted service was still running when the shutdown
    /// limit expired.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The host already ran its worker, a work item was dead-lettered, the reconciler gave up on an embedding, work was still
    /// outstanding once the worker stopped, or a hosted service's work or stop failed (<see cref="ShutdownFailure"/>); that
    /// is reported, by service, once every started service has been stopped.
    /// </exception>
    public async Task IngestAsync(IReadOnlyList<EvalCorpus> corpora, TimeSpan timeout, CancellationToken ct)
    {
        BeginWorkerRun();

        await using (var scope = _services.CreateAsyncScope())
        {
            var nachos = scope.ServiceProvider.GetRequiredService<NachosService>();
            foreach (var corpus in corpora)
            {
                var workspace = Workspace(corpus);
                await nachos.GetOrCreateWorkspaceAsync(workspace, ct: ct).ConfigureAwait(false);
                foreach (var peer in corpus.Peers)
                {
                    await nachos.GetOrCreatePeerAsync(workspace, peer, ct: ct).ConfigureAwait(false);
                }

                // Members before messages: a message is observed by the members it was sent to, and the gold facts
                // assume every speaker of a session observes every other.
                foreach (var session in corpus.Sessions)
                {
                    var members = session.Messages.Select(message => message.Peer).Distinct(StringComparer.Ordinal)
                        .ToDictionary(peer => peer, _ => new SessionPeerConfig(ObserveOthers: true), StringComparer.Ordinal);
                    await nachos.GetOrCreateSessionAsync(workspace, session.Id, peers: members, ct: ct).ConfigureAwait(false);
                }
            }

            foreach (var corpus in corpora)
            {
                foreach (var session in corpus.Sessions)
                {
                    await nachos.CreateMessagesAsync(Workspace(corpus), session.Id,
                        [.. session.Messages.Select(message => new MessageCreate(message.Content, message.Peer, CreatedAt: message.CreatedAt))],
                        ct: ct).ConfigureAwait(false);
                }
            }
        }

        await RunWorkerAsync(corpora, timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues a manual omni dream of (<paramref name="observer"/>, <paramref name="observed"/>) in <paramref name="corpus"/>'s
    /// workspace, which is due at once, then runs the worker as <see cref="IngestAsync"/> does until the workspace has no
    /// outstanding work and nothing is left to embed. A dream that failed and waits in retry backoff is not outstanding, so this
    /// can return before the dream completed: the caller checks the queue's status. For a host over the memory of an earlier
    /// host, whose model is the dream's.
    /// </summary>
    /// <exception cref="TimeoutException">See <see cref="IngestAsync"/>.</exception>
    /// <exception cref="InvalidOperationException">See <see cref="IngestAsync"/>; or dreaming is disabled.</exception>
    public async Task DreamAsync(EvalCorpus corpus, string observer, string observed, TimeSpan timeout, CancellationToken ct)
    {
        BeginWorkerRun();

        await using (var scope = _services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<NachosService>()
                .ScheduleDreamAsync(Workspace(corpus), DreamType.Omni, observer, observed, ct: ct).ConfigureAwait(false);
        }

        await RunWorkerAsync([corpus], timeout, ct).ConfigureAwait(false);
    }

    /// <summary>A host's worker runs once: its hosted services cannot be started again once stopped.</summary>
    private void BeginWorkerRun()
    {
        if (_workerRan)
        {
            throw new InvalidOperationException("This host has already run its worker.");
        }

        _workerRan = true;
    }

    private async Task RunWorkerAsync(IReadOnlyList<EvalCorpus> corpora, TimeSpan timeout, CancellationToken ct)
    {
        _startedWith = ct;
        foreach (var service in _services.GetServices<IHostedService>())
        {
            await service.StartAsync(ct).ConfigureAwait(false);
            _started.Add(service);
        }

        await WaitUntilCompleteAsync(corpora, timeout, ct).ConfigureAwait(false);
        using (var deadline = new CancellationTokenSource(_shutdownTimeout))
        {
            await StopStartedAsync(ct, deadline.Token).ConfigureAwait(false);
        }

        // With the worker stopped nothing changes any more, so this is the final word: a fault since the last poll, or work
        // that arrived after it (and that the stop interrupted), means the memory is not the one the run waited for.
        await ThrowIfFaultedAsync(corpora, ct).ConfigureAwait(false);
        var backlog = await BacklogAsync(corpora, ct).ConfigureAwait(false);
        if (!backlog.IsEmpty)
        {
            throw new InvalidOperationException(
                $"Work arrived after the corpora's memory was complete and was left unfinished when the worker stopped: {backlog}.");
        }
    }

    /// <summary>Asks <paramref name="question"/> at <paramref name="level"/>, with evidence, as the API's <c>P/chat</c> would.</summary>
    public async Task<DialecticResponse> AskAsync(EvalCorpus corpus, EvalQuestion question, string level, CancellationToken ct)
    {
        await using var scope = _services.CreateAsyncScope();
        // Each request gets its own copy: the corpus is shared by every level and host.
        var options = new DialecticOptions(question.Question, level,
            ResponseFormat: (JsonObject?)question.ResponseFormat?.DeepClone(),
            IncludeEvidence: true,
            SessionId: question.SessionId,
            Target: question.Target);
        return await scope.ServiceProvider.GetRequiredService<NachosService>()
            .ChatAsync(Workspace(corpus), question.Observer, options, ct).ConfigureAwait(false);
    }

    /// <summary>Every explicit conclusion the run derived for <paramref name="corpus"/>.</summary>
    public async Task<IReadOnlyList<Conclusion>> ExplicitConclusionsAsync(EvalCorpus corpus, CancellationToken ct)
    {
        await using var scope = _services.CreateAsyncScope();
        var nachos = scope.ServiceProvider.GetRequiredService<NachosService>();
        var conclusions = new List<Conclusion>();
        for (var page = 1; ; page++)
        {
            var result = await nachos.ListConclusionsAsync(Workspace(corpus), new JsonObject { ["level"] = "explicit" },
                new PageRequest(page, PageRequest.MaxSize), ct).ConfigureAwait(false);
            conclusions.AddRange(result.Items);
            if (page >= result.Pages)
            {
                return conclusions;
            }
        }
    }

    /// <summary>Stops the hosted services still running, then disposes the services, all within the shutdown limit.</summary>
    /// <exception cref="TimeoutException">
    /// A hosted service was still running when the shutdown limit expired, so nothing was disposed; or the container's
    /// disposal was. Either is left running, and a later disposal waits for it again.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A hosted service's work or stop failed (<see cref="ShutdownFailure"/>); every service was still stopped and then disposed.
    /// </exception>
    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(_shutdownTimeout);
        try
        {
            await StopStartedAsync(CancellationToken.None, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            // A service still running at the shutdown limit may yet use anything the container owns, so then nothing is
            // disposed: a deliberate leak, reported by the TimeoutException, in place of failures its disposal would cause.
            if (_started.Count == 0)
            {
                await DisposeServicesAsync(deadline.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stops the started hosted services in reverse order, as a host does, and forgets each one only once its stop and its
    /// work have both finished. <paramref name="ct"/> can cut short a service's own stop, but not the wait for its work,
    /// because the services that work still uses must not be disposed under it; <paramref name="deadline"/> bounds both.
    /// A service whose stop or work failed is forgotten too, and the first such failure is thrown once the rest are stopped.
    /// </summary>
    /// <exception cref="TimeoutException">
    /// A service was still running at <paramref name="deadline"/>; it and the services started before it stay tracked, so
    /// disposal leaves the container undisposed, and its stop is left running for the next teardown to wait for.
    /// </exception>
    /// <exception cref="InvalidOperationException">A service's work or stop failed (<see cref="ShutdownFailure"/>).</exception>
    private async Task StopStartedAsync(CancellationToken ct, CancellationToken deadline)
    {
        Task? failedStop = null;
        while (_started.Count > 0)
        {
            var service = _started[^1];
            // A stop begun by an earlier teardown carries that teardown's token; this one only waits for it.
            _stopping ??= StopAndJoinAsync(service, ct, deadline);
            await _stopping.WaitAsync(deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!_stopping.IsCompleted)
            {
                throw new TimeoutException(
                    $"{service.GetType().Name} was still running when the {_shutdownTimeout} shutdown limit expired; "
                    + "nothing it may use is disposed while it runs.");
            }

            _started.RemoveAt(_started.Count - 1);
            failedStop ??= _stopping.IsCompletedSuccessfully ? null : _stopping;
            _stopping = null;
        }

        if (failedStop is not null)
        {
            await failedStop.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops <paramref name="service"/> with a token cancelled by <paramref name="ct"/> or <paramref name="deadline"/>, then
    /// waits for its work. It runs off the caller's thread: a stop that blocks before it returns a task would otherwise hold
    /// the caller past any deadline. Faults if the work failed (<see cref="WorkFailure"/>), since a
    /// <see cref="BackgroundService"/>'s stop returns normally however its work ended, or if the stop failed
    /// (<see cref="ShutdownFailure"/>).
    /// </summary>
    private Task StopAndJoinAsync(IHostedService service, CancellationToken ct, CancellationToken deadline)
    {
        var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
        return Task.Run(async () =>
        {
            using (stopping)
            {
                // Read before the stop, after which any cancellation of the work counts as the stop's own.
                var failedUnasked = WorkFailure(service, stopRequested: false);
                Exception? stopFailure = null;
                try
                {
                    await service.StopAsync(stopping.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Reported, with the work's failure, once the work has ended.
                    stopFailure = ex;
                }

                // A BackgroundService's stop returns once its token is cancelled, whether or not its work has ended.
                if (service is BackgroundService { ExecuteTask: { } work })
                {
                    await work.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                if (ShutdownFailure(service, failedUnasked ?? WorkFailure(service, stopRequested: true), stopFailure, ct) is { } failure)
                {
                    throw failure;
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// How <paramref name="service"/>'s shutdown failed, or null if neither its work nor its stop did. A work failure is
    /// reported first, with any stop failure kept beside it, so a failing stop cannot hide why the work ended. A stop failure
    /// alone is an <see cref="InvalidOperationException"/> naming the service, which the runner reports as a failed run
    /// whatever the stop threw, unless it is a cancellation by <paramref name="ct"/>: the caller asked for that, and it
    /// propagates as the cancellation it is.
    /// </summary>
    private static Exception? ShutdownFailure(
        IHostedService service, InvalidOperationException? workFailure, Exception? stopFailure, CancellationToken ct)
    {
        if (stopFailure is null)
        {
            return workFailure;
        }

        var stopFailed = $"{service.GetType().Name}'s stop failed: {stopFailure.GetType().Name}: {stopFailure.Message}";
        if (workFailure is not null)
        {
            return new InvalidOperationException($"{workFailure.Message} Then {stopFailed}", new AggregateException(workFailure, stopFailure));
        }

        return stopFailure is OperationCanceledException && ct.IsCancellationRequested
            ? stopFailure
            : new InvalidOperationException(stopFailed, stopFailure);
    }

    /// <summary>
    /// Why <paramref name="service"/>'s work failed, or null if it has not ended or ended normally. A work fails by faulting,
    /// or by being cancelled before it was asked to stop by anything other than the token it was started with, as the
    /// generic host judges a <see cref="BackgroundService"/>. Once <paramref name="stopRequested"/>, a cancellation cannot be
    /// told from the stop's own, so only a fault counts. A work that returns early is the service's choice, not a failure.
    /// </summary>
    private InvalidOperationException? WorkFailure(IHostedService service, bool stopRequested)
    {
        // The work's state is read before the token: cancelling the token is what cancels a work through it, so a work
        // cancelled that way always finds the token cancelled.
        if (service is not BackgroundService { ExecuteTask: { IsCompleted: true } work })
        {
            return null;
        }

        var name = service.GetType().Name;
        if (work.Exception is { } faulted)
        {
            Exception fault = faulted.InnerExceptions is [var single] ? single : faulted;
            return new InvalidOperationException($"{name}'s work failed: {fault.GetType().Name}: {fault.Message}", fault);
        }

        return work.IsCanceled && !stopRequested && !_startedWith.IsCancellationRequested
            ? new InvalidOperationException($"{name}'s work was cancelled before it was asked to stop.")
            : null;
    }

    /// <summary>
    /// Disposes the container off the caller's thread, since a service's <see cref="IDisposable.Dispose"/> may block, and
    /// waits for it until <paramref name="deadline"/>. A disposal still running then is left running, a deliberate leak.
    /// </summary>
    /// <exception cref="TimeoutException">The disposal was still running at <paramref name="deadline"/>.</exception>
    private async Task DisposeServicesAsync(CancellationToken deadline)
    {
        _disposal ??= Task.Run(() => _services.DisposeAsync().AsTask(), CancellationToken.None);
        await _disposal.WaitAsync(deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!_disposal.IsCompleted)
        {
            throw new TimeoutException(
                $"Disposing the services was still running when the {_shutdownTimeout} shutdown limit expired; it is left to finish.");
        }

        await _disposal.ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until no corpus has outstanding work (<see cref="IWorkQueue.CountOutstandingAsync"/>: only a dream delayed to a
    /// later time and not under a lease is not outstanding) and the store has nothing left
    /// to embed: the reconciler embeds the messages' chunks and any conclusion stored without a vector, and the dialectic
    /// reads rank by them. A fault (<see cref="ThrowIfFaultedAsync"/>) fails the wait as soon as it is seen; a service whose
    /// work failed (<see cref="WorkFailure"/>) ends it as soon as it is seen, since the memory may never be complete, and
    /// stopping the services then reports it.
    /// </summary>
    private async Task WaitUntilCompleteAsync(IReadOnlyList<EvalCorpus> corpora, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            await ThrowIfFaultedAsync(corpora, ct).ConfigureAwait(false);
            if (_started.Any(service => WorkFailure(service, stopRequested: false) is not null))
            {
                return;
            }

            var backlog = await BacklogAsync(corpora, ct).ConfigureAwait(false);
            if (backlog.IsEmpty)
            {
                return;
            }

            if (clock.Elapsed > timeout)
            {
                throw new TimeoutException(
                    $"The corpora's memory was not complete after {timeout}: {backlog}. See the worker's warnings above.");
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task<Backlog> BacklogAsync(IReadOnlyList<EvalCorpus> corpora, CancellationToken ct)
    {
        var outstanding = 0L;
        foreach (var corpus in corpora)
        {
            // Not the queue's status: that counts a dream delayed to a later time as pending, which no wait would outlast.
            outstanding += await Store.WorkQueue.CountOutstandingAsync(Workspace(corpus), ct).ConfigureAwait(false);
        }

        return new Backlog(outstanding, await Store.Embeddings.CountPendingAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Fails on work that ended without building its memory; a drained queue counts both as done.</summary>
    /// <exception cref="InvalidOperationException">A work item was dead-lettered, or the reconciler gave up on an embedding.</exception>
    private async Task ThrowIfFaultedAsync(IReadOnlyList<EvalCorpus> corpora, CancellationToken ct)
    {
        // W/queue/status counts a dead-lettered item as completed; for an eval it is memory that was never built.
        foreach (var corpus in corpora)
        {
            var status = await Store.WorkQueue.GetStatusAsync(Workspace(corpus), null, null, null, ct).ConfigureAwait(false);
            if (status.Totals.DeadLettered > 0)
            {
                throw new InvalidOperationException(
                    $"{status.Totals.DeadLettered} work items of corpus '{corpus.Id}' were dead-lettered, so its memory is incomplete. "
                    + "See the worker's warnings above.");
            }

            // Nor does the embedding backlog count an item the reconciler gave up on: its text is missing from vector reads.
            var failed = _store.Failed.Count(item => item.WorkspaceName == Workspace(corpus));
            if (failed > 0)
            {
                throw new InvalidOperationException(
                    $"{failed} embeddings of corpus '{corpus.Id}' were marked failed, so its memory is missing their vectors. "
                    + "See the worker's warnings above.");
            }
        }
    }

    private readonly record struct Backlog(long Outstanding, long Unembedded)
    {
        public bool IsEmpty => Outstanding == 0 && Unembedded == 0;

        public override string ToString() =>
            $"{Outstanding} work items outstanding and {Unembedded} items not yet embedded";
    }

    /// <summary>
    /// The system clock without fractions of a second. Times the run stores (a conclusion's <c>created_at</c>) reach the
    /// model's input as JSON, which drops a fraction's trailing zeros, so a full-precision clock would vary the input's length,
    /// and with it the fake AI's character-counted tokens, from run to run. Timers are the system's.
    /// </summary>
    private sealed class WholeSecondClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var now = base.GetUtcNow();
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        }
    }
}
