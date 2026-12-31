using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Memory;
using Nachos.Core.Worker;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The card refresh dream (spec §11.10): the card-refresh specialist brings the peer card up to date with the conclusions,
/// then one fenced commit of the card it staged completes the item. Keyed by <see cref="DreamType.CardRefresh"/>.
/// </summary>
/// <remarks>
/// <para>
/// The specialist starts from the live card Begin returned (<see cref="DreamSnapshot.Card"/>), or from no card when the
/// request rebuilds it (<see cref="DreamAgentContext"/>). Either way the commit expects that card's <c>UpdatedAt</c>, so a card
/// written in between is reported as <c>card_conflict</c> and the item completes partially succeeded (D23), instead of being
/// overwritten. The commit has no phase: a card refresh moves no scheduler gate (D20).
/// </para>
/// <para>
/// A single specialist cannot partly succeed: its <see cref="DreamSpecialistException"/> propagates and the queue retries or
/// dead-letters the item, with nothing committed. Every other exception (a transient provider or store failure,
/// <see cref="LeaseLostException"/>, cancellation) propagates unchanged too.
/// </para>
/// </remarks>
public sealed partial class CardRefreshDream : IDreamRun
{
    private readonly IMemoryStore _store;
    private readonly CardRefreshSpecialist _specialist;
    private readonly TimeSpan _historyRetention;
    private readonly ILogger<CardRefreshDream> _logger;

    public CardRefreshDream(
        IMemoryStore store, CardRefreshSpecialist specialist, IOptions<ReconcilerOptions> options, ILogger<CardRefreshDream> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(specialist);
        _store = store;
        _specialist = specialist;
        _historyRetention = options.Value.DreamHistoryRetention;
        _logger = logger;
    }

    /// <exception cref="DreamSpecialistException">The specialist failed; nothing was committed.</exception>
    /// <exception cref="InvalidOperationException">The store broke its contract: the completing commit reported no outcome.</exception>
    public async Task<DreamOutcome> RunAsync(DreamRunContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (lease, request, snapshot) = context;
        var card = snapshot.Card;
        // The agent reads as the observer (M4 D8): the observer's own memory, unrestricted by any caller's policy.
        var staged = await _specialist.RunAsync(new DreamAgentContext(request, card, VisibilityPolicy.Unrestricted) 
            {
                CoversDeletion = snapshot.CoversDeletion,
                CardEntriesLostEvidence = snapshot.CardEntriesLostEvidence,
            }, ct)
            .ConfigureAwait(false);
        if (staged.InputExhausted)
        {
            LogInputExhausted(request.WorkspaceName, request.ObserverName, request.ObservedName);
        }

        var result = await _store.Dreams.CommitAsync(
            lease, request,
            staged.ToCommit(phase: null, card?.UpdatedAt, staged.InputExhausted ? [DreamPartialReason.InputBudget] : [], complete: true)
                with { HistoryRetention = _historyRetention },
            ct).ConfigureAwait(false);
        DreamCommitLog.Write(_logger, request, result, staged, card?.UpdatedAt);
        return result.Terminal
            ?? throw new InvalidOperationException("The dream store completed a dream without reporting its outcome.");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The card refresh of {Workspace} ({Observer}, {Observed}) ran out of Dream:MaxInputTokens before it was done.")]
    private partial void LogInputExhausted(string workspace, string observer, string observed);
}
