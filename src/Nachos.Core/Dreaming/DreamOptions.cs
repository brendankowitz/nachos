using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// Deployment settings of the dreamer, bound from <c>Dream</c> and validated at start-up. Every number must be positive, and
/// those with a stated maximum must not exceed it; the maxima keep every derived duration and scheduler wait representable.
/// The per-resource <c>dream</c> configuration only switches dreaming on or off; these values apply to every resource.
/// </summary>
public sealed class DreamOptions
{
    /// <summary>The largest <see cref="CandidateBatchSize"/>.</summary>
    public const int MaxCandidateBatchSize = 1000;

    /// <summary>The largest <see cref="MaxToolRounds"/>.</summary>
    public const int ToolRoundsLimit = 50;

    /// <summary>The largest <see cref="IdleMinutes"/>: 525,600, which is 365 days.</summary>
    public const int IdleMinutesLimit = 525_600;

    /// <summary>The largest <see cref="MinIntervalHours"/>: 8,760, which is 365 days.</summary>
    public const int MinIntervalHoursLimit = 8_760;

    /// <summary>
    /// The largest <see cref="ScanIntervalSeconds"/>: 86,400, which is one day. Its longest failure wait,
    /// <see cref="DreamDefaults.MaxTickBackoffFactor"/> times it, stays well within the longest timer wait (about 49 days).
    /// </summary>
    public const int ScanIntervalSecondsLimit = 86_400;

    /// <summary>
    /// New explicit conclusions a collection needs since its last dream before an idle dream is scheduled for it; default 50.
    /// Only conclusions the deriver commits count.
    /// </summary>
    public int MinNewExplicit { get; set; } = 50;

    /// <summary>
    /// How long a collection must have had no new derived activity before an idle dream; from 1 to 525,600 minutes (365 days,
    /// <see cref="IdleMinutesLimit"/>); default 60 minutes.
    /// </summary>
    public int IdleMinutes { get; set; } = 60;

    /// <summary>
    /// The least time between two automatic dreams of a collection, measured from the later of its last dream and its last
    /// dead-lettered dream; from 1 to 8,760 hours (365 days, <see cref="MinIntervalHoursLimit"/>); default 8 hours. Manual
    /// dreams ignore it.
    /// </summary>
    public int MinIntervalHours { get; set; } = 8;

    /// <summary>
    /// The scheduler's wait between scans, unless a deriver commit asks for one sooner; from 1 to 86,400 seconds (one day,
    /// <see cref="ScanIntervalSecondsLimit"/>); default 60 seconds. After a failed scan the wait doubles from this, up to
    /// <see cref="DreamDefaults.MaxTickBackoffFactor"/> times it.
    /// </summary>
    public int ScanIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// How many candidate collections one store query returns; a scan pages through all of them. From 1 to 1,000
    /// (<see cref="MaxCandidateBatchSize"/>); default 200.
    /// </summary>
    public int CandidateBatchSize { get; set; } = 200;

    /// <summary>The most model rounds with tool calls one dream specialist may take; from 1 to 50 (<see cref="ToolRoundsLimit"/>); default 12.</summary>
    public int MaxToolRounds { get; set; } = 12;

    /// <summary>The most input tokens one dream specialist's model call may send; default 32,000.</summary>
    public int MaxInputTokens { get; set; } = 32000;

    /// <summary>The most conclusions one dream specialist may delete in one run; default 25.</summary>
    public int MaxDeletionsPerSpecialist { get; set; } = 25;

    /// <summary>
    /// The automatic gates as the store rechecks them when it begins an unstarted idle dream (D33); <see cref="DreamGate"/>
    /// applies the same values.
    /// </summary>
    public DreamGateThresholds ToThresholds() =>
        new(MinNewExplicit, TimeSpan.FromMinutes(IdleMinutes), TimeSpan.FromHours(MinIntervalHours));
}
