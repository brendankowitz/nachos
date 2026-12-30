using Nachos.Abstractions.Domain;
using Reason = Nachos.Core.Dreaming.DreamGateResult.NotDueReason;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The automatic dream gates (spec §11.10): a collection is due for an idle dream only when no derivation for it is open, it
/// has been idle long enough, it has enough new explicit conclusions, and its last dream, or last dead-lettered dream, is
/// long enough ago. Every bound is inclusive. Manual dreams never pass through here.
/// </summary>
public static class DreamGate
{
    /// <summary>Evaluates every gate of <paramref name="candidate"/> at <paramref name="now"/> and names the first that fails.</summary>
    public static DreamGateResult Evaluate(DreamCandidate candidate, DreamOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(options);
        var thresholds = options.ToThresholds();
        if (candidate.HasPendingDerivation)
        {
            return DreamGateResult.NotDue(Reason.PendingDerivation);
        }

        // Durations, not now minus a threshold, so a long threshold cannot fall off the start of the calendar.
        if (candidate.LastActivityAt is { } activity && now - activity < thresholds.Idle)
        {
            return DreamGateResult.NotDue(Reason.NotIdle);
        }

        if (candidate.NewExplicitCount < thresholds.MinNewExplicit)
        {
            return DreamGateResult.NotDue(Reason.CountBelowThreshold);
        }

        return Latest(candidate.LastDreamAt, candidate.LastFailedOmniAt) is { } dreamt && now - dreamt < thresholds.MinInterval
            ? DreamGateResult.NotDue(Reason.WithinInterval)
            : DreamGateResult.Due;
    }

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null || (second is not null && second > first) ? second : first;
}
