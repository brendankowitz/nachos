using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Llm;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The omni dream (spec §11.10): the Deduction specialist, then the Induction specialist, each followed by one fenced commit
/// of what it staged, which also records its phase as done (D22). Keyed by <see cref="DreamType.Omni"/>.
/// </summary>
/// <remarks>
/// <para>
/// A phase already in <see cref="DreamSnapshot.PhasesDone"/> is skipped, so a retry after a transient failure or a lost
/// lease never reruns a committed phase. Each specialist reads the live card: Deduction the one Begin returned, Induction
/// the one the Deduction commit returned, and each commit expects the <c>UpdatedAt</c> of the card its specialist read, so a
/// card written in between is reported as <c>card_conflict</c> instead of being overwritten. Each specialist is offered
/// <c>update_peer_card</c> only when <see cref="DreamRunContext.MayWriteCard"/>; without it the phases run and commit as
/// otherwise, and the card is left as it is.
/// </para>
/// <para>
/// A specialist that throws <see cref="DreamSpecialistException"/> fails its phase: nothing it staged is committed, the phase
/// is not recorded as done (it reruns on a retry, bounded by the queue's attempts), and it adds
/// <see cref="DreamPartialReason.DeductionFailed"/> or <see cref="DreamPartialReason.InductionFailed"/>, plus the
/// exception's own reason, such as <see cref="DreamPartialReason.ToolRoundCap"/>. The other phase still runs, and the
/// reasons go to the store with the next commit, which persists their union with the earlier ones (D23). When both phases
/// fail, the run throws an <see cref="AggregateException"/> of the two failures and the queue retries or dead-letters the
/// item. Every other exception (a transient provider failure, <see cref="LeaseLostException"/>, cancellation) propagates
/// unchanged.
/// </para>
/// </remarks>
public sealed partial class OmniDream : IDreamRun
{
    private static readonly DreamPhase[] Phases = [DreamPhase.Deduction, DreamPhase.Induction];

    private readonly IMemoryStore _store;
    private readonly DeductionSpecialist _deduction;
    private readonly InductionSpecialist _induction;
    private readonly ILogger<OmniDream> _logger;

    public OmniDream(IMemoryStore store, DeductionSpecialist deduction, InductionSpecialist induction, ILogger<OmniDream> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(deduction);
        ArgumentNullException.ThrowIfNull(induction);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _deduction = deduction;
        _induction = induction;
        _logger = logger;
    }

    /// <exception cref="AggregateException">Both specialists failed; nothing was committed by this run.</exception>
    public async Task<DreamOutcome> RunAsync(DreamRunContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (lease, request, snapshot) = context;
        DreamPhase[] pending = [.. Phases.Where(phase => !snapshot.PhasesDone.Contains(phase))];
        var card = snapshot.Card;
        // Reasons of this run that no commit has carried to the store yet.
        var reasons = new List<DreamPartialReason>();
        var failures = new List<DreamSpecialistException>();
        // Shared by both specialists: the caps on what may be removed from the card are per run.
        var cardRemovals = new CardRemovalTally();
        foreach (var phase in pending)
        {
            DreamStagedChanges staged;
            try
            {
                // The agents read as the observer (M4 D8): the observer's own memory, unrestricted by any caller's policy.
                staged = await RunSpecialistAsync(
                    phase,
                    new DreamAgentContext(request, card, VisibilityPolicy.Unrestricted) 
                    {
                        MayWriteCard = context.MayWriteCard,
                        CardRemovals = cardRemovals,
                    },
                    ct).ConfigureAwait(false);
            }
            catch (DreamSpecialistException ex)
            {
                LogSpecialistFailed(
                    phase, request.WorkspaceName, request.ObserverName, request.ObservedName, ReasonOf(ex), FailureTypes.Describe(ex));
                failures.Add(ex);
                reasons.Add(phase == DreamPhase.Deduction ? DreamPartialReason.DeductionFailed : DreamPartialReason.InductionFailed);
                if (ex.Reason is { } reason)
                {
                    reasons.Add(reason);
                }

                continue;
            }

            if (staged.InputExhausted)
            {
                LogInputExhausted(phase, request.WorkspaceName, request.ObserverName, request.ObservedName);
                reasons.Add(DreamPartialReason.InputBudget);
            }

            var last = phase == pending[^1];
            var result = await _store.Dreams.CommitAsync(
                lease, request, staged.ToCommit(phase, card?.UpdatedAt, reasons, complete: last), ct).ConfigureAwait(false);
            DreamCommitLog.Write(_logger, request, result, staged, card?.UpdatedAt);
            reasons.Clear();
            if (last)
            {
                return Terminal(result);
            }

            // An intermediate commit ends the run only when the store discarded it: the resource is being deleted.
            if (result.Terminal is { } discarded)
            {
                return discarded;
            }

            card = result.Card;
        }

        if (failures.Count == Phases.Length)
        {
            throw new AggregateException("Both omni dream specialists failed; nothing was committed.", failures);
        }

        // The last phase failed, or every phase was committed before a lease was lost: complete the item, with the reasons
        // not yet persisted.
        var completion = await _store.Dreams.CommitAsync(
            lease, request, new DreamCommit([], [], null, null, null, [.. reasons], Complete: true), ct).ConfigureAwait(false);
        return Terminal(completion);
    }

    private Task<DreamStagedChanges> RunSpecialistAsync(DreamPhase phase, DreamAgentContext context, CancellationToken ct) =>
        phase == DreamPhase.Deduction ? _deduction.RunAsync(context, ct) : _induction.RunAsync(context, ct);

    /// <summary>The failure's reason for the log, from fixed codes only: the message itself is never logged.</summary>
    private static string ReasonOf(DreamSpecialistException failure) =>
        failure.Reason?.ToString()
        ?? (failure.Message.StartsWith(DreamSpecialistException.FinalAnswerIncomplete, StringComparison.Ordinal)
            ? DreamSpecialistException.FinalAnswerIncomplete
            : "none");

    /// <exception cref="InvalidOperationException">The store broke its contract: a completing commit reported no outcome.</exception>
    private static DreamOutcome Terminal(DreamCommitResult completion) =>
        completion.Terminal ?? throw new InvalidOperationException("The dream store completed a dream without reporting its outcome.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Phase} specialist of the omni dream of {Workspace} ({Observer}, {Observed}) ran out of Dream:MaxInputTokens before it was done.")]
    private partial void LogInputExhausted(DreamPhase phase, string workspace, string observer, string observed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Phase} specialist of the omni dream of {Workspace} ({Observer}, {Observed}) failed; its phase commits nothing. Reason: {Reason}. Failure: {Failure}")]
    private partial void LogSpecialistFailed(
        DreamPhase phase, string workspace, string observer, string observed, string reason, string failure);
}
