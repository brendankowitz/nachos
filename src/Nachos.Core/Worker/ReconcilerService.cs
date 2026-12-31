using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Llm;
using Nachos.Core.Memory;

namespace Nachos.Core.Worker;

/// <summary>
/// The cluster's housekeeping, run by one replica at a time under the <see cref="WorkUnitKeys.Reconciler"/> lease. Each
/// tick embeds pending conclusions and message chunks, chunks one batch (<see cref="ReconcilerOptions.BackfillBatch"/>) of
/// messages that have none (when a <see cref="MessageChunker"/> is registered), deletes tombstoned conclusions older than
/// <see cref="ReconcilerOptions.TombstoneRetention"/>, prunes succeeded work items older than
/// <see cref="ReconcilerOptions.CompletedRetention"/>, refreshes the backlog gauges of <see cref="WorkerMetrics"/>, and
/// deletes expired idempotency records. It also cleans the card after a dead-lettered card refresh that covered a deletion, and
/// prunes dream runs older than <see cref="ReconcilerOptions.DreamHistoryRetention"/>.
/// </summary>
/// <remarks>
/// <para>
/// A replica that holds the lease keeps it (renewed every third of <see cref="ReconcilerOptions.LeaseDuration"/>) until
/// it stops, then releases it; the others try to take it every tick. Every step is safe to repeat, so a lease lost
/// mid-tick at worst runs a step twice.
/// </para>
/// <para>
/// Embedding: pending conclusions are embedded oldest first in batches of
/// <see cref="ReconcilerOptions.EmbeddingBatchSize"/>, while batches come back full (at most 100 batches per tick),
/// reading past the items that failed, so rejected items at the head of the backlog cannot hold back the rest. When a
/// batch call fails each of its conclusions is retried alone, so one bad conclusion cannot hold back the rest; but a
/// failure that would fail any input ends the step for the tick instead: the service failing (429, 503, a gateway error,
/// a timeout, a connection error; not 500, which one input can provoke) or a misconfigured generator (401, 403, 404,
/// vectors of the wrong number or size). Such failures never count. Any other failure counts only when another
/// embedding of the tick succeeded, or when the service rejected that input (HTTP 400, 413 or 422) or returned a vector with
/// a NaN or infinite component for it, and then embedded a short fixed probe text, so a setting that makes every request a
/// 400 cannot fail the whole backlog. During an outage nothing counts. A conclusion with
/// <see cref="ReconcilerOptions.EmbeddingMaxAttempts"/> counted failures, at most one per tick, is marked failed and
/// leaves the backlog (until its content is replaced). Failure counts live in memory and restart with the lease holder.
/// From the <see cref="ReconcilerOptions.FailedEmbeddingTicksBeforeError"/>th consecutive tick in which embeddings
/// failed and none succeeded, each such tick is logged as an error. Without an embedding generator nothing is embedded
/// and the other steps still run.
/// </para>
/// <para>
/// The steps are isolated: one that throws is logged and the others still run. A tick with such a step (the store is
/// unavailable) delays the next one exponentially, up to <see cref="ReconcilerOptions.MaxInterval"/>; embedding failures of
/// single conclusions do not.
/// </para>
/// </remarks>
public sealed partial class ReconcilerService : BackgroundService
{
    /// <summary>Bounds one tick's embedding work, so the other steps run even under a large backlog.</summary>
    private const int MaxBatchesPerTick = 100;

    /// <summary>Bounds one tick's cleaning of cards; the rest wait for the next tick.</summary>
    private const int DeadLetteredRefreshesPerTick = 100;

    private readonly IMemoryStore _store;
    private readonly TimeProvider _clock;
    private readonly ReconcilerOptions _options;
    private readonly IServiceScopeFactory _scopes;
    private readonly WorkerMetrics _metrics;
    private readonly ILogger<ReconcilerService> _logger;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddings;
    private readonly MessageChunker? _chunker;
    private readonly string _embeddingModel;
    private readonly Dictionary<(PendingEmbeddingKind Kind, string Workspace, string Source, int Chunk), int> _embeddingFailures = [];
    private int _failedEmbeddingTicks;
    private readonly string _owner = $"{Environment.MachineName}:{Environment.ProcessId}:reconciler:{Guid.NewGuid():N}";

    /// <param name="scopes">Reads the handlers' batch policies, which define a due unit for the backlog gauges.</param>
    public ReconcilerService(
        IMemoryStore store,
        TimeProvider clock,
        IOptions<ReconcilerOptions> options,
        IServiceScopeFactory scopes,
        WorkerMetrics metrics,
        ILogger<ReconcilerService> logger,
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null,
        MessageChunker? chunker = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);

        // Both values feed Task.Delay between ticks; a non-positive one would spin the loop. AddNachosWorker validates the
        // same rule at start-up, but a service built directly bypasses it.
        var tick = options.Value;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tick.Interval, TimeSpan.Zero, nameof(ReconcilerOptions.Interval));
        ArgumentOutOfRangeException.ThrowIfLessThan(tick.MaxInterval, tick.Interval, nameof(ReconcilerOptions.MaxInterval));
        _store = store;
        _clock = clock;
        _options = tick;
        _scopes = scopes;
        _metrics = metrics;
        _logger = logger;
        _embeddings = embeddings;
        _chunker = chunker;
        _embeddingModel = embeddings is null ? EmbeddingModelName.Unknown : EmbeddingModelName.Of(embeddings);
    }

    private string Owner => _owner.Length <= WorkLease.MaxOwnerLength ? _owner : _owner[^WorkLease.MaxOwnerLength..];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_embeddings is null)
        {
            LogNoGenerator();
        }

        // Task.Run: a synchronous store (in-memory) would otherwise run the first tick inline, inside host startup.
        await Task.Run(() => RunAsync(stoppingToken), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        WorkLease? lease = null;
        LeaseKeeper? keeper = null;
        var failedTicks = 0;
        var policies = await WorkHandlerPolicies.ReadAsync(_scopes).ConfigureAwait(false);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (keeper is { IsLost: true })
                {
                    await keeper.DisposeAsync().ConfigureAwait(false);
                    (keeper, lease) = (null, null);
                    _embeddingFailures.Clear();
                    _failedEmbeddingTicks = 0;
                    _metrics.ClearBacklog();
                }

                if (keeper is null)
                {
                    lease = await TryLeaseAsync(ct).ConfigureAwait(false);
                    if (lease is not null)
                    {
                        LogLeader(Owner);
                        keeper = LeaseKeeper.Start(_store.WorkQueue, lease, _options.LeaseDuration, _clock, _logger, ct);
                    }
                }

                if (keeper is not null)
                {
                    failedTicks = await TryTickAsync(keeper, policies, ct).ConfigureAwait(false) ? 0 : failedTicks + 1;
                }

                var delay = failedTicks == 0
                    ? _options.Interval
                    : Backoff.Delay(_options.Interval * 2, _options.MaxInterval, failedTicks);
                await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Shutdown; a provider may report its own cancellation as something other than OperationCanceledException.
        }
        finally
        {
            _metrics.ClearBacklog();
            if (keeper is not null)
            {
                await keeper.DisposeAsync().ConfigureAwait(false);
                if (!keeper.IsLost)
                {
                    await ReleaseAsync(lease!).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<WorkLease?> TryLeaseAsync(CancellationToken ct)
    {
        try
        {
            return await _store.WorkQueue.TryLeaseAsync(WorkUnitKeys.Reconciler, Owner, _options.LeaseDuration, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogLeaseFailed(ex);
            return null;
        }
    }

    /// <summary>Releases the lease so another replica can take over at once.</summary>
    private async Task ReleaseAsync(WorkLease lease)
    {
        try
        {
            // CancellationToken.None: the stopping token is already cancelled, and the host's shutdown timeout bounds this.
            await _store.WorkQueue.CompleteAsync(lease, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The lease expires on its own; another replica then takes over.
            LogReleaseFailed(ex);
        }
    }

    /// <returns>False when a step threw; embedding failures of single conclusions do not count.</returns>
    private async Task<bool> TryTickAsync(
        LeaseKeeper keeper, IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> policies, CancellationToken ct)
    {
        try
        {
            return await TickAsync(policies, keeper.Token).ConfigureAwait(false);
        }
        catch (Exception) when (keeper.IsLost && !ct.IsCancellationRequested)
        {
            _metrics.ClearBacklog();
            return true;
        }
    }

    /// <returns>False when a step threw.</returns>
    private async Task<bool> TickAsync(IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> policies, CancellationToken ct)
    {
        var succeeded = true;

        // First: a card must not keep a deleted fact because another step is slow.
        var settled = await TrySettleDeadLettersAsync(ct).ConfigureAwait(false);
        var embedding = await StepAsync(
            "embedding",
            () => _embeddings is null ? Task.FromResult(new EmbeddingOutcome(0, 0, 0)) : EmbedPendingAsync(_embeddings, ct)).ConfigureAwait(false)
            ?? new EmbeddingOutcome(0, 0, 0);
        var tombstones = await StepAsync(
            "tombstone purge", () => _store.Conclusions.PurgeTombstonesAsync(_options.TombstoneRetention, ct)).ConfigureAwait(false);
        // After the purge: a run whose last restorable conclusion just went can go in the same tick.
        var runs = await StepAsync(
            "dream run pruning", () => _store.Dreams.PruneRunsAsync(_options.DreamHistoryRetention, ct)).ConfigureAwait(false);
        var items = await StepAsync(
            "work item pruning", () => _store.WorkQueue.PruneSucceededAsync(_options.CompletedRetention, ct)).ConfigureAwait(false);
        if (!await StepAsync("backlog", () => RefreshBacklogAsync(policies, ct)).ConfigureAwait(false))
        {
            // The gauges would otherwise keep reporting the last good tick's values while the store is failing.
            _metrics.ClearBacklog();
        }

        var idempotency = await StepAsync("idempotency purge", () => _store.Idempotency.PurgeExpiredAsync(ct)).ConfigureAwait(false);
        var backfilled = await TryBackfillChunksAsync(ct).ConfigureAwait(false);
        LogTick(embedding.Embedded, embedding.Failed, embedding.MarkedFailed, backfilled, tombstones, runs, items, idempotency, settled);
        return succeeded;

        // Runs one step; when it throws, logs that and returns the default. The caller's cancellation passes through.
        async Task<T?> StepAsync<T>(string step, Func<Task<T>> run)
        {
            try
            {
                return await run().ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                succeeded = false;
                LogTickFailed(step, FailureTypes.Describe(ex));
                return default;
            }
        }
    }

    /// <summary>
    /// Settles the dead-lettered card refreshes that covered a deletion
    /// (<see cref="IDreamStore.SettleDeadLetteredDeletionRefreshAsync"/>), so that the card keeps no entry resting on what was
    /// deleted. Each is isolated; one that fails is tried again next tick.
    /// </summary>
    /// <returns>How many were settled, whether or not the card had such an entry.</returns>
    private async Task<int> TrySettleDeadLettersAsync(CancellationToken ct)
    {
        IReadOnlyList<long> items;
        try
        {
            items = await _store.Dreams.ListDeadLetteredDeletionRefreshesAsync(DeadLetteredRefreshesPerTick, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogSettlingFailed(FailureTypes.Describe(ex));
            return 0;
        }

        var settled = 0;
        foreach (var item in items)
        {
            try
            {
                if (await _store.Dreams.SettleDeadLetteredDeletionRefreshAsync(item, ct).ConfigureAwait(false) is { } cleared)
                {
                    LogDeadLetterCleared(
                        cleared.WorkItemId, cleared.WorkspaceName, cleared.ObserverName, cleared.ObservedName, cleared.EntriesDropped);
                }

                settled++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogSettlingItemFailed(item, FailureTypes.Describe(ex));
            }
        }

        return settled;
    }

    /// <summary>
    /// Chunks one batch of messages that have none (appended before chunking existed, or while no embedding model was
    /// registered), oldest first, so their chunks join the embedding backlog.
    /// </summary>
    /// <returns>How many messages were chunked.</returns>
    private async Task<int> TryBackfillChunksAsync(CancellationToken ct)
    {
        try
        {
            return await BackfillChunksAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Last, and isolated, so one message the chunker or the store rejects cannot stop the purges and gauges.
            LogBackfillFailed(FailureTypes.Describe(ex));
            return 0;
        }
    }

    private async Task<int> BackfillChunksAsync(CancellationToken ct)
    {
        if (_chunker is null)
        {
            return 0;
        }

        var messages = await _store.Embeddings.ListUnchunkedMessagesAsync(_options.BackfillBatch, ct).ConfigureAwait(false);
        var chunks = messages
            .SelectMany(message => _chunker.Chunk(message.Content, ct)
                .Select((content, index) => new MessageChunk(message.WorkspaceName, message.SessionName, message.PublicId, index, content)))
            .ToList();
        if (chunks.Count > 0)
        {
            await _store.Embeddings.AddChunksAsync(chunks, ct).ConfigureAwait(false);
        }

        return messages.Count;
    }

    /// <returns>True: the gauges were refreshed.</returns>
    private async Task<bool> RefreshBacklogAsync(IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> policies, CancellationToken ct)
    {
        var backlog = await _store.WorkQueue.GetBacklogAsync(policies, ct).ConfigureAwait(false);
        var conclusionsPending = await _store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, ct).ConfigureAwait(false);
        var messagesPending = await _store.Embeddings.CountPendingAsync(PendingEmbeddingKind.MessageChunk, ct).ConfigureAwait(false);
        var oldestAge = backlog.OldestOpenItemCreatedAt is { } oldest
            ? TimeSpan.FromTicks(Math.Max(0, (_clock.GetUtcNow() - oldest).Ticks))
            : TimeSpan.Zero;
        _metrics.RecordBacklog(backlog.EligibleUnits, oldestAge, conclusionsPending, messagesPending);
        return true;
    }

    /// <summary>
    /// Embeds the backlog, then counts the tick's failures towards <see cref="ReconcilerOptions.EmbeddingMaxAttempts"/>
    /// as the class remarks describe, so neither an outage nor a misconfiguration marks conclusions failed.
    /// </summary>
    private async Task<EmbeddingOutcome> EmbedPendingAsync(IEmbeddingGenerator<string, Embedding<float>> generator, CancellationToken ct)
    {
        var embedded = 0;
        var failures = new List<(PendingEmbedding Pending, Exception Error)>();
        bool? generatorWorks = null;
        IReadOnlyList<PendingEmbedding> previous = [];
        for (var batch = 0; batch < MaxBatchesPerTick; batch++)
        {
            // Items that failed stay at the head of the backlog, so skipping as many as have failed reads past them.
            var pending = await _store.Embeddings.ListPendingAsync(_options.EmbeddingBatchSize, failures.Count, ct)
                .ConfigureAwait(false);
            // A save that did not take (the store kept the conclusion pending) would otherwise repeat one batch for the rest of the tick.
            if (pending.Count == 0 || pending.Select(FailureKey).SequenceEqual(previous.Select(FailureKey)))
            {
                break;
            }

            var failed = failures.Count;
            var before = embedded;
            embedded += await EmbedBatchAsync(generator, pending, failures, ct).ConfigureAwait(false);
            if (pending.Count < _options.EmbeddingBatchSize)
            {
                break;
            }

            var added = failures.Skip(failed).ToList();
            if (added.Any(f => IsBatchWide(f.Error, ct)))
            {
                break;
            }

            // A batch with failures that saved nothing is worth reading past only if they are of its inputs and the generator
            // is shown to work. Otherwise it may be failing everything, and reading on would count the whole backlog.
            if (added.Count > 0 && embedded == before
                && !(added.All(f => IsOfTheInput(f.Error))
                     && (generatorWorks ??= await ProbeAsync(generator, ct).ConfigureAwait(false))))
            {
                break;
            }

            previous = pending;
        }

        // After a save that did not take, the skip is off by that item, so a failed one can be tried twice. It counts once.
        failures = failures.DistinctBy(f => FailureKey(f.Pending)).ToList();

        // When nothing was embedded, a rejection may be of the request (a setting the model refuses) rather than of the
        // input, and a vector that is not finite may be all the model returns, so it counts only once the probe has been
        // embedded: a configuration mistake must not fail the backlog.
        if (embedded == 0 && failures.Any(f => IsOfTheInput(f.Error)))
        {
            generatorWorks ??= await ProbeAsync(generator, ct).ConfigureAwait(false);
        }

        var counted = failures
            .Where(f => !IsBatchWide(f.Error, ct) && (embedded > 0 || (IsOfTheInput(f.Error) && generatorWorks == true)))
            .ToList();
        if (counted.Count < failures.Count)
        {
            LogServiceUnavailable(failures.Count - counted.Count);
        }

        TrackFailedTick(embedded > 0 || generatorWorks == true, failures, ct);

        var markedFailed = 0;
        foreach (var (pending, _) in counted)
        {
            markedFailed += await RecordFailureAsync(pending, ct).ConfigureAwait(false) ? 1 : 0;
        }

        return new EmbeddingOutcome(embedded, failures.Count, markedFailed);
    }

    /// <summary>Counts consecutive ticks in which embeddings failed and none succeeded, and escalates a long run.</summary>
    private void TrackFailedTick(bool generatorWorked, List<(PendingEmbedding Pending, Exception Error)> failures, CancellationToken ct)
    {
        if (generatorWorked || failures.Count == 0)
        {
            _failedEmbeddingTicks = 0;
            return;
        }

        _failedEmbeddingTicks++;
        if (_failedEmbeddingTicks < _options.FailedEmbeddingTicksBeforeError)
        {
            return;
        }

        var last = failures[^1].Error;
        if (failures.Any(f => ProviderFailure.IsTransient(f.Error, ct)))
        {
            LogEmbeddingUnavailablePersists(_failedEmbeddingTicks, FailureTypes.Describe(last));
        }
        else
        {
            LogEmbeddingMisconfigured(_failedEmbeddingTicks, FailureTypes.Describe(last));
        }
    }

    /// <summary>Whether <see cref="EmbeddingRequests.ProbeAsync"/> finds that the generator works.</summary>
    private static async Task<bool> ProbeAsync(IEmbeddingGenerator<string, Embedding<float>> generator, CancellationToken ct)
    {
        try
        {
            await EmbeddingRequests.ProbeAsync(generator, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <returns>How many conclusions were embedded; the failed ones are added to <paramref name="failures"/>.</returns>
    private async Task<int> EmbedBatchAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        IReadOnlyList<PendingEmbedding> pending,
        List<(PendingEmbedding Pending, Exception Error)> failures,
        CancellationToken ct)
    {
        IReadOnlyList<ReadOnlyMemory<float>> vectors;
        try
        {
            vectors = await EmbeddingRequests.GenerateAsync(generator, [.. pending.Select(p => p.Content)], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (pending.Count == 1)
            {
                LogEmbeddingFailed(pending[0].Kind, pending[0].SourceId, FailureTypes.Describe(ex));
                failures.Add((pending[0], ex));
                return 0;
            }

            if (IsBatchWide(ex, ct))
            {
                LogBatchFailedForAll(pending.Count, FailureTypes.Describe(ex));
                failures.AddRange(pending.Select(item => (item, ex)));
                return 0;
            }

            LogBatchFailed(pending.Count, FailureTypes.Describe(ex));
            return await EmbedOneByOneAsync(generator, pending, failures, ct).ConfigureAwait(false);
        }

        var saved = 0;
        for (var i = 0; i < pending.Count; i++)
        {
            saved += await TrySaveAsync(pending[i], vectors[i], failures, ct).ConfigureAwait(false) ? 1 : 0;
        }

        return saved;
    }

    private async Task<int> EmbedOneByOneAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        IReadOnlyList<PendingEmbedding> pending,
        List<(PendingEmbedding Pending, Exception Error)> failures,
        CancellationToken ct)
    {
        var embedded = 0;
        foreach (var item in pending)
        {
            ReadOnlyMemory<float> vector;
            try
            {
                vector = (await EmbeddingRequests.GenerateAsync(generator, [item.Content], ct).ConfigureAwait(false))[0];
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogEmbeddingFailed(item.Kind, item.SourceId, FailureTypes.Describe(ex));
                failures.Add((item, ex));
                continue;
            }

            embedded += await TrySaveAsync(item, vector, failures, ct).ConfigureAwait(false) ? 1 : 0;
        }

        return embedded;
    }

    /// <summary>
    /// True when the failure is not of one input but would fail any: the service failed (a transient failure such as 429,
    /// 503, a gateway error, a timeout or a connection error, but not HTTP 500, which one input can provoke), or the
    /// generator is misconfigured (401 or 403, 404 for a missing deployment, or vectors of the wrong number or size).
    /// Such a batch is not retried one by one, and its failures never count against conclusions.
    /// </summary>
    private static bool IsBatchWide(Exception exception, CancellationToken ct) =>
        (ProviderFailure.IsTransient(exception, ct) &&
            ProviderFailure.StatusOf(exception) != (int)HttpStatusCode.InternalServerError) ||
        ProviderFailure.IsAuthorizationFailure(exception) ||
        ProviderFailure.StatusOf(exception) == (int)HttpStatusCode.NotFound ||
        exception is EmbeddingShapeException;

    /// <summary>
    /// True when the failure can be of the one input: the provider refused it, or returned a vector for it that is not
    /// finite. It is, once the generator has embedded another text.
    /// </summary>
    private static bool IsOfTheInput(Exception exception) =>
        ProviderFailure.IsInputRefusal(exception) || exception is EmbeddingNotFiniteException;

    /// <returns>
    /// False when the vector is not finite; the item is then added to <paramref name="failures"/>. The store's own failures
    /// are thrown: they are not of the item.
    /// </returns>
    private async Task<bool> TrySaveAsync(
        PendingEmbedding pending,
        ReadOnlyMemory<float> vector,
        List<(PendingEmbedding Pending, Exception Error)> failures,
        CancellationToken ct)
    {
        try
        {
            EmbeddingRequests.RequireFinite(vector);
        }
        catch (EmbeddingNotFiniteException ex)
        {
            LogEmbeddingFailed(pending.Kind, pending.SourceId, FailureTypes.Describe(ex));
            failures.Add((pending, ex));
            return false;
        }

        await _store.Embeddings.SaveAsync(pending, vector, _embeddingModel, ct).ConfigureAwait(false);
        _embeddingFailures.Remove(FailureKey(pending));
        return true;
    }

    private static (PendingEmbeddingKind Kind, string Workspace, string Source, int Chunk) FailureKey(PendingEmbedding pending) =>
        (pending.Kind, pending.WorkspaceName, pending.SourceId, pending.ChunkIndex);

    /// <returns>True when this failure was the last allowed and the conclusion was marked failed.</returns>
    private async Task<bool> RecordFailureAsync(PendingEmbedding pending, CancellationToken ct)
    {
        var key = FailureKey(pending);
        var failures = _embeddingFailures.GetValueOrDefault(key) + 1;
        if (failures < _options.EmbeddingMaxAttempts)
        {
            _embeddingFailures[key] = failures;
            return false;
        }

        await _store.Embeddings.MarkFailedAsync(pending, ct).ConfigureAwait(false);
        _embeddingFailures.Remove(key);
        LogMarkedFailed(pending.Kind, pending.SourceId, pending.WorkspaceName, failures);
        return true;
    }

    private sealed record EmbeddingOutcome(int Embedded, int Failed, int MarkedFailed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No embedding generator is registered; the reconciler will not embed pending conclusions or message chunks.")]
    private partial void LogNoGenerator();

    [LoggerMessage(Level = LogLevel.Information, Message = "{Owner} now holds the reconciler lease.")]
    private partial void LogLeader(string owner);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Taking the reconciler lease failed; retrying next interval.")]
    private partial void LogLeaseFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing the reconciler lease failed; another replica takes over when it expires.")]
    private partial void LogReleaseFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A reconciler tick failed in its {Step} step; the other steps still run, and the next tick is delayed. Failure: {Failure}")]
    private partial void LogTickFailed(string step, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Failures} embedding failures this tick are not counted towards marking items failed: they would fail any input (the service is down or the generator misconfigured), or nothing was embedded.")]
    private partial void LogServiceUnavailable(int failures);

    [LoggerMessage(Level = LogLevel.Error, Message = "Embedding has failed with nothing embedded for {Ticks} reconciler ticks in a row, with transient failures; the embedding service has been unavailable or throttling. Check its health and quota; persistent throttling (429) can also mean Reconciler:EmbeddingBatchSize is too large for the deployment's rate limit. Failure: {Failure}")]
    private partial void LogEmbeddingUnavailablePersists(int ticks, string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "Embedding has failed with nothing embedded for {Ticks} reconciler ticks in a row, and not transiently: likely a misconfiguration. Check the Embeddings endpoint, deployment, dimensions and role assignment. Failure: {Failure}")]
    private partial void LogEmbeddingMisconfigured(int ticks, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Embedding a batch of {Count} items failed; embedding them one by one. Failure: {Failure}")]
    private partial void LogBatchFailed(int count, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Embedding a batch of {Count} items failed in a way that would fail any input (the service is throttled or unavailable, or the generator is misconfigured); retrying them next tick, not one by one. Failure: {Failure}")]
    private partial void LogBatchFailedForAll(int count, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Embedding {Kind} {SourceId} failed. Failure: {Failure}")]
    private partial void LogEmbeddingFailed(PendingEmbeddingKind kind, string sourceId, string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Kind} {SourceId} in workspace {WorkspaceName} failed to embed {Failures} times; marked failed, it is invisible to semantic reads until its content changes.")]
    private partial void LogMarkedFailed(PendingEmbeddingKind kind, string sourceId, string workspaceName, int failures);

    [LoggerMessage(Level = LogLevel.Error, Message = "Chunking unchunked messages failed; the other reconciler steps ran, and the backfill is retried next tick. Failure: {Failure}")]
    private partial void LogBackfillFailed(string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "The card refresh {WorkItemId} after a deletion in {Workspace} ({Observer}, {Observed}) was dead-lettered: {Entries} card entries that lost evidence were dropped and one fresh refresh queued.")]
    private partial void LogDeadLetterCleared(long workItemId, string workspace, string observer, string observed, int entries);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reading the dead-lettered card refreshes failed; retried next tick. Failure: {Failure}")]
    private partial void LogSettlingFailed(string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cleaning the card after the dead-lettered card refresh {WorkItemId} failed; it may still hold entries that lost evidence. Retried next tick. Failure: {Failure}")]
    private partial void LogSettlingItemFailed(long workItemId, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reconciler tick: embedded {Embedded}, {Failed} embedding failures ({MarkedFailed} marked failed), chunked {Backfilled} unchunked messages, purged {Tombstones} tombstones, pruned {Runs} dream runs, {Items} work items and {Idempotency} idempotency records, settled {Settled} dead-lettered card refreshes.")]
    private partial void LogTick(int embedded, int failed, int markedFailed, int backfilled, int tombstones, int runs, int items, int idempotency, int settled);
}
