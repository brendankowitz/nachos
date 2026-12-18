using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;

namespace Nachos.Core.Dreaming;

/// <summary>
/// Schedules idle <see cref="DreamType.Omni"/> dreams (spec §10.5, §11.10). Each scan pages every candidate collection
/// (<see cref="IDreamStore.ListCandidatesAsync"/>), keeps those the <see cref="DreamGate"/> finds due whose workspace has
/// dreaming and reasoning enabled, and schedules one idle dream for each, available at once. The store deduplicates, so a
/// collection that stays due across scans still has at most one open dream.
/// </summary>
/// <remarks>
/// <para>
/// Scans run every <see cref="DreamOptions.ScanIntervalSeconds"/>, or sooner after <see cref="Poke"/>: a poke during the
/// wait starts the next scan at once, and any number of pokes during a scan cause exactly one more scan.
/// </para>
/// <para>
/// A candidate whose evaluation or scheduling throws is logged and the scan goes on. A scan that throws as a whole (the store
/// is unavailable) is logged as an error and the next one waits longer: the scan interval after the first failure, doubling
/// with each consecutive one up to <see cref="DreamDefaults.MaxTickBackoffFactor"/> times it, and back to the scan interval
/// after a good scan (D36). Pokes do not shorten those waits, so no wait after a failure is shorter than the scan interval.
/// </para>
/// <para>
/// One singleton serves as both the hosted service and the <see cref="IDreamTrigger"/> (D41). Every scan has its own
/// service scope, because the store and the configuration resolver are scoped. Every replica scans; the store's
/// deduplication makes that safe.
/// </para>
/// </remarks>
public sealed partial class DreamScheduler : BackgroundService, IDreamTrigger
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly DreamOptions _options;
    private readonly ILogger<DreamScheduler> _logger;
    private readonly TimeSpan _scanInterval;

    // Completed by a poke; replaced at the start of each scan, so a poke during the scan completes the one the wait reads.
    private TaskCompletionSource _poked = NewSignal();

    /// <summary>
    /// Creates the scheduler; <see cref="DreamOptions.ScanIntervalSeconds"/> must be from 1 to
    /// <see cref="DreamOptions.MaxScanIntervalSeconds"/>.
    /// </summary>
    public DreamScheduler(IServiceScopeFactory scopes, TimeProvider clock, IOptions<DreamOptions> options, ILogger<DreamScheduler> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        // Feeds Task.Delay between scans: a non-positive one would spin, and one whose longest failure wait exceeds the timer
        // would throw on that wait and end the scheduler. AddDreamer validates the same rule at start-up, but a scheduler built
        // directly bypasses it.
        var settings = options.Value;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(settings.ScanIntervalSeconds, 0, nameof(DreamOptions.ScanIntervalSeconds));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            settings.ScanIntervalSeconds, DreamOptions.MaxScanIntervalSeconds, nameof(DreamOptions.ScanIntervalSeconds));
        _scopes = scopes;
        _clock = clock;
        _options = settings;
        _logger = logger;
        _scanInterval = TimeSpan.FromSeconds(settings.ScanIntervalSeconds);
    }

    /// <inheritdoc/>
    public void Poke() => Volatile.Read(ref _poked).TrySetResult();

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        // Task.Run: a synchronous store (in-memory) would otherwise run the first scan inline, inside host startup.
        Task.Run(() => RunAsync(stoppingToken), CancellationToken.None);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // A poke that completed the previous signal came after the commit it reports, so this scan sees that commit.
                var poked = NewSignal();
                Volatile.Write(ref _poked, poked);
                try
                {
                    await ScanAsync(ct).ConfigureAwait(false);
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failures++;
                    var delay = FailureDelay(failures);
                    LogScanFailed(ex, failures, delay);
                    await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
                    continue;
                }

                await WaitAsync(poked.Task, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Shutdown; a provider may report its own cancellation as something other than OperationCanceledException.
        }
    }

    /// <summary>The scan interval doubled per consecutive failure after the first, capped at the backoff factor.</summary>
    private TimeSpan FailureDelay(int failures)
    {
        var factor = Math.Min(1L << Math.Min(failures - 1, 30), DreamDefaults.MaxTickBackoffFactor);
        return _scanInterval * factor;
    }

    /// <summary>Waits the scan interval, or until <paramref name="poked"/> completes.</summary>
    private async Task WaitAsync(Task poked, CancellationToken ct)
    {
        using var interval = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var elapsed = Task.Delay(_scanInterval, _clock, interval.Token);
        await Task.WhenAny(elapsed, poked).ConfigureAwait(false);
        // Releases the timer when the poke won.
        await interval.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<IMemoryStore>();
            var resolver = scope.ServiceProvider.GetRequiredService<IConfigurationResolver>();
            var enabled = new Dictionary<string, bool>(StringComparer.Ordinal);
            long after = 0;
            while (true)
            {
                var page = await store.Dreams.ListCandidatesAsync(_options.MinNewExplicit, after, _options.CandidateBatchSize, ct)
                    .ConfigureAwait(false);
                foreach (var candidate in page.Items)
                {
                    await ConsiderAsync(store, resolver, enabled, candidate, ct).ConfigureAwait(false);
                }

                if (page.NextAfter is not { } next)
                {
                    return;
                }

                // A cursor that does not advance would repeat the same page forever inside one scan.
                if (next <= after)
                {
                    throw new InvalidOperationException($"The dream candidate cursor did not advance past {after} (next {next}).");
                }

                after = next;
            }
        }
    }

    /// <summary>
    /// Schedules an idle dream for <paramref name="candidate"/> when it is due; never throws but for cancellation.
    /// <paramref name="enabled"/> caches, per workspace read in this scan, whether dreaming and reasoning are enabled.
    /// </summary>
    private async Task ConsiderAsync(
        IMemoryStore store,
        IConfigurationResolver resolver,
        Dictionary<string, bool> enabled,
        DreamCandidate candidate,
        CancellationToken ct)
    {
        try
        {
            var now = _clock.GetUtcNow();
            var gate = DreamGate.Evaluate(candidate, _options, now);
            if (!gate.IsDue)
            {
                LogNotDue(candidate.WorkspaceName, candidate.ObserverName, candidate.ObservedName, gate.Reason);
                return;
            }

            if (!enabled.TryGetValue(candidate.WorkspaceName, out var isEnabled))
            {
                isEnabled = await IsEnabledAsync(store, resolver, candidate.WorkspaceName, ct).ConfigureAwait(false);
                enabled[candidate.WorkspaceName] = isEnabled;
            }

            if (!isEnabled)
            {
                LogDisabled(candidate.WorkspaceName, candidate.ObserverName, candidate.ObservedName);
                return;
            }

            var request = new DreamRequest(
                candidate.WorkspaceName, DreamType.Omni, candidate.ObserverName, candidate.ObservedName, false, null, DreamTrigger.Idle);
            var result = await store.Dreams.ScheduleAsync(request, now, ct).ConfigureAwait(false);
            LogScheduled(candidate.WorkspaceName, candidate.ObserverName, candidate.ObservedName, result);
        }
        catch (Exception ex) when ((ex is NotFoundException or ConflictException) && !ct.IsCancellationRequested)
        {
            // The workspace, or a peer, was deleted or is being deleted since the candidate was read; nothing to dream about.
            LogGone(candidate.WorkspaceName, candidate.ObserverName, candidate.ObservedName, ex.Message);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogCandidateFailed(ex, candidate.WorkspaceName, candidate.ObserverName, candidate.ObservedName);
        }
    }

    /// <summary>Whether the workspace's resolved configuration allows dreaming: both <c>dream</c> and <c>reasoning</c> enabled.</summary>
    /// <exception cref="NotFoundException">The workspace no longer exists.</exception>
    private static async Task<bool> IsEnabledAsync(IMemoryStore store, IConfigurationResolver resolver, string workspaceName, CancellationToken ct)
    {
        var workspace = await store.Workspaces.GetAsync(workspaceName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Workspace '{workspaceName}' not found.");
        var configuration = resolver.Resolve(workspace.Configuration);
        return (configuration.Dream.Enabled.Value ?? true) && (configuration.Reasoning.Enabled.Value ?? true);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Dream scan failed ({Failures} in a row); the next scan is in {Delay}.")]
    private partial void LogScanFailed(Exception exception, int failures, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduling a dream for {Workspace} ({Observer}, {Observed}) failed; the scan goes on.")]
    private partial void LogCandidateFailed(Exception exception, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No dream for {Workspace} ({Observer}, {Observed}): {Reason}.")]
    private partial void LogNotDue(string workspace, string observer, string observed, DreamGateResult.NotDueReason? reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No dream for {Workspace} ({Observer}, {Observed}): dreaming or reasoning is disabled.")]
    private partial void LogDisabled(string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No dream for {Workspace} ({Observer}, {Observed}): {Detail}")]
    private partial void LogGone(string workspace, string observer, string observed, string detail);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Idle dream for {Workspace} ({Observer}, {Observed}): {Result}.")]
    private partial void LogScheduled(string workspace, string observer, string observed, DreamScheduleResult result);
}
