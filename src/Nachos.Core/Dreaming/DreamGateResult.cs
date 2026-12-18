namespace Nachos.Core.Dreaming;

/// <summary>The outcome of <see cref="DreamGate.Evaluate"/>: due, or not due with the first gate that failed.</summary>
public sealed record DreamGateResult
{
    private DreamGateResult(NotDueReason? reason) => Reason = reason;

    /// <summary>Every gate holds.</summary>
    public static DreamGateResult Due { get; } = new((NotDueReason?)null);

    /// <summary>True when every gate holds.</summary>
    public bool IsDue => Reason is null;

    /// <summary>The first gate that failed, in the order of <see cref="NotDueReason"/>; null when due.</summary>
    public NotDueReason? Reason { get; }

    /// <summary>A result naming the first gate that failed.</summary>
    public static DreamGateResult NotDue(NotDueReason reason) => new(reason);

    /// <summary>
    /// A failed gate. Gates are checked in this order and the first failure is named, so the activity-type gates come first, as
    /// they do when the store cancels an unstarted idle dream (D7).
    /// </summary>
    public enum NotDueReason
    {
        /// <summary>A derivation of the observed peer's messages for the observer is still open (D21).</summary>
        PendingDerivation,

        /// <summary>The last activity is more recent than <see cref="DreamOptions.IdleMinutes"/>.</summary>
        NotIdle,

        /// <summary>Fewer than <see cref="DreamOptions.MinNewExplicit"/> new explicit conclusions.</summary>
        CountBelowThreshold,

        /// <summary>
        /// The later of the last dream and the last dead-lettered omni dream (D34) is more recent than
        /// <see cref="DreamOptions.MinIntervalHours"/>.
        /// </summary>
        WithinInterval,
    }
}
