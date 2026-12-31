using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Worker;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The <see cref="WorkTaskType.Dream"/> handler (spec §10.4, plan D39): begins the leased dream, re-checks that its workspace
/// still allows dreaming, runs the <see cref="IDreamRun"/> keyed by its <see cref="DreamType"/>, and reports the outcome the
/// store persisted.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IDreamStore.BeginAsync"/> is the first store call, before any other read or model call; the store completes the
/// item itself when it must not run (its resource is being deleted, or an unstarted idle dream is no longer due; D7, D33).
/// Then <c>dream.enabled</c> and <c>reasoning.enabled</c> are resolved for the workspace, for every trigger, as the scheduler
/// resolves them (D33): when either is false the store cancels the item (<c>cancelled_disabled</c>), and no model is called and
/// no count consumed. <c>peer_card.create</c> is resolved with them, from the same read, unset meaning true (spec §11.2): when
/// it is false a card refresh, of any trigger, is cancelled the same way, since writing the card is all it does (cancelling one
/// that covers a deletion still removes the card's entries that lost their evidence, which is logged as an error), and an omni
/// dream runs with <see cref="DreamRunContext.MayWriteCard"/> false, so neither specialist is offered <c>update_peer_card</c>.
/// A dream whose observer is a scope's is cancelled before that: no dream runs over a scope.
/// Otherwise the run keyed by the begun request's type runs it. The trigger, the rebuild flag and the
/// session scope come from that request, never from the leased payload, which a promotion may have changed since (D5, D29).
/// </para>
/// <para>
/// Telemetry (D12, D43): one <c>nachos.dream</c> span per handled lease, tagged <c>type</c> and <c>trigger</c>, and one
/// <c>nachos.dream.outcome</c> count of the typed outcome the store returned for the transition that ended the item. The
/// handler never reads the item's status and never reports <see cref="DreamOutcome.Unknown"/>; a dead-lettered dream is
/// counted as failed by <see cref="OnDeadLettered"/>. A partial or cancelled completion is also logged as a warning.
/// </para>
/// <para>
/// Failures take the queue's normal path: a run that throws is rethrown unchanged, and a type with no registered run, or a
/// run that returns an outcome other than a completion (succeeded, partially succeeded, cancelled or deleted), is an
/// <see cref="InvalidOperationException"/>, which is not transient. A lost lease (<see cref="LeaseLostException"/>), or an
/// <see cref="OperationCanceledException"/> once the handler's token is cancelled (the lease keeper found the lease lost, or
/// the worker is stopping), propagates unchanged without an outcome, and the span is marked not recorded, with no error:
/// the dream was not handled here.
/// </para>
/// <para>Scoped, because it resolves configuration through the scoped <see cref="IConfigurationResolver"/> and runs through scoped runs.</para>
/// </remarks>
public sealed partial class DreamHandler : IWorkHandler
{
    // The prefixes of WorkUnitKeys.Dream; a dream's type never changes, so its unit names it.
    private const string OmniUnitPrefix = "dream:omni:";
    private const string CardRefreshUnitPrefix = "dream:card_refresh:";

    private readonly IMemoryStore _store;
    private readonly IConfigurationResolver _configurationResolver;
    private readonly DreamOptions _options;
    // The scope's provider: it resolves the keyed run, which is scoped.
    private readonly IServiceProvider _services;
    private readonly ILogger<DreamHandler> _logger;

    public DreamHandler(
        IMemoryStore store,
        IConfigurationResolver configurationResolver,
        IOptions<DreamOptions> options,
        IServiceProvider services,
        ILogger<DreamHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(configurationResolver);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _configurationResolver = configurationResolver;
        _options = options.Value;
        _services = services;
        _logger = logger;
    }

    public WorkTaskType TaskType => WorkTaskType.Dream;

    /// <summary>A dream is due when it is available, and every dream item is leased alone (D5).</summary>
    public WorkBatchPolicy BatchPolicy => WorkBatchPolicy.Immediate;

    /// <exception cref="LeaseLostException">The lease was lost; the new owner runs the dream.</exception>
    /// <exception cref="InvalidOperationException">
    /// No <see cref="IDreamRun"/> is registered for the dream's type, or the run returned an outcome that is not a completion.
    /// </exception>
    public async Task HandleAsync(WorkLease lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var begin = await _store.Dreams.BeginAsync(lease, _options.ToThresholds(), cancellationToken).ConfigureAwait(false);
        var request = begin.Request;
        using var span = DreamTelemetry.StartDream(request.Type, request.Trigger);
        DreamOutcome outcome;
        try
        {
            outcome = await RunAsync(lease, begin, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LeaseLostException || (ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // The lease is lost (the lease keeper cancels the token when a renewal finds it so) or the worker is stopping: the
            // dream was not handled here, so its span is dropped and nothing is counted (D12).
            if (span is not null)
            {
                span.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            }

            throw;
        }
        catch (Exception ex)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            span?.SetTag("error.type", ex.GetType().FullName);
            throw;
        }

        Report(request, outcome);
    }

    /// <summary>Counts the dead-lettered dream as failed (D12, D31); a failure to count is logged, never thrown.</summary>
    public void OnDeadLettered(WorkLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        try
        {
            DreamTelemetry.RecordOutcome(TypeOf(lease.WorkUnitKey), DreamOutcome.Failed);
        }
        catch (Exception ex)
        {
            LogFailedNotCounted(ex, lease.WorkUnitKey);
        }
    }

    /// <returns>The outcome of the transition that ended the item: Begin's, the cancellation's, or the run's last commit's.</returns>
    /// <exception cref="InvalidOperationException">That outcome is not a completion (D43).</exception>
    private async Task<DreamOutcome> RunAsync(WorkLease lease, DreamBegin begin, CancellationToken ct)
    {
        var outcome = await EndAsync(lease, begin, ct).ConfigureAwait(false);
        return outcome is DreamOutcome.Succeeded or DreamOutcome.PartiallySucceeded or DreamOutcome.Cancelled or DreamOutcome.Deleted
            ? outcome
            : throw new InvalidOperationException(
                $"A {begin.Request.Type} dream ended {outcome}; only a completion is reported, and failing is the queue's.");
    }

    /// <summary>
    /// Ends the begun dream: Begin's outcome when the store already ended it; otherwise, from one read of the workspace's
    /// resolved configuration, a <see cref="DreamCancelReason.Disabled"/> cancellation when dreaming is disabled or when a
    /// card refresh may not write the card (<c>peer_card.create</c> false), or else the keyed run's outcome, the run told
    /// whether it may write the card.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace no longer exists.</exception>
    private async Task<DreamOutcome> EndAsync(WorkLease lease, DreamBegin begin, CancellationToken ct)
    {
        if (begin.Ended is { } ended)
        {
            return ended;
        }

        var snapshot = begin.Snapshot ?? throw new InvalidOperationException("The dream store began a dream without a snapshot.");
        var request = begin.Request;
        // Nothing queues such an item; one that exists anyway ends here, with no model call and no memory written.
        if (ScopeRecord.IsObserverName(request.ObserverName))
        {
            return (await _store.Dreams.CancelAsync(lease, DreamCancelReason.ScopeCollection, ct).ConfigureAwait(false)).Outcome;
        }

        var configuration = await ResolveAsync(request.WorkspaceName, ct).ConfigureAwait(false);
        var enabled = (configuration.Dream.Enabled.Value ?? true) && (configuration.Reasoning.Enabled.Value ?? true);
        var mayWriteCard = configuration.PeerCard.Create.Value ?? true;
        // A card refresh does nothing but write the card, so one that may not is ended like a disabled dream.
        if (!enabled || (request.Type == DreamType.CardRefresh && !mayWriteCard))
        {
            var cancelled = await _store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, ct).ConfigureAwait(false);
            if (cancelled.CardCleared)
            {
                DreamCommitLog.LogCardCleared(_logger, request.WorkspaceName, request.ObserverName, request.ObservedName);
            }

            return cancelled.Outcome;
        }

        var run = _services.GetKeyedService<IDreamRun>(request.Type)
            ?? throw new InvalidOperationException($"No dream run is registered for {request.Type} dreams.");
        return await run.RunAsync(new DreamRunContext(lease, request, snapshot) { MayWriteCard = mayWriteCard }, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The workspace's resolved configuration, as it is when the dream runs.</summary>
    /// <exception cref="NotFoundException">The workspace no longer exists.</exception>
    private async Task<ResolvedConfiguration> ResolveAsync(string workspaceName, CancellationToken ct)
    {
        var workspace = await _store.Workspaces.GetAsync(workspaceName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Workspace '{workspaceName}' not found.");
        return _configurationResolver.Resolve(workspace.Configuration);
    }

    private void Report(DreamRequest request, DreamOutcome outcome)
    {
        DreamTelemetry.RecordOutcome(request.Type, outcome);
        switch (outcome)
        {
            case DreamOutcome.PartiallySucceeded:
                LogPartiallySucceeded(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);
                break;
            case DreamOutcome.Cancelled:
                LogCancelled(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);
                break;
            default:
                LogEnded(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName, outcome);
                break;
        }
    }

    /// <exception cref="ArgumentException"><paramref name="workUnitKey"/> is not a dream unit.</exception>
    private static DreamType TypeOf(string workUnitKey) =>
        workUnitKey.StartsWith(OmniUnitPrefix, StringComparison.Ordinal) ? DreamType.Omni
        : workUnitKey.StartsWith(CardRefreshUnitPrefix, StringComparison.Ordinal) ? DreamType.CardRefresh
        : throw new ArgumentException($"'{workUnitKey}' is not a dream unit.", nameof(workUnitKey));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dream {Type} of {Workspace} ({Observer}, {Observed}) partially succeeded; its item records why.")]
    private partial void LogPartiallySucceeded(DreamType type, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dream {Type} of {Workspace} ({Observer}, {Observed}) was cancelled before it ran.")]
    private partial void LogCancelled(DreamType type, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dream {Type} of {Workspace} ({Observer}, {Observed}) ended: {Outcome}.")]
    private partial void LogEnded(DreamType type, string workspace, string observer, string observed, DreamOutcome outcome);

    [LoggerMessage(Level = LogLevel.Error, Message = "The dead-lettered dream of work unit {WorkUnitKey} could not be counted as failed.")]
    private partial void LogFailedNotCounted(Exception exception, string workUnitKey);
}
