using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// Deployment settings of the dreamer, bound from <c>Dream</c> and validated at start-up. Every number must be positive.
/// <see cref="CandidateBatchSize"/> and <see cref="MaxToolRounds"/> have fixed maxima; the intervals are bounded only by what
/// they must convert to: <see cref="MinIntervalHours"/> by the longest <see cref="TimeSpan"/>, and
/// <see cref="ScanIntervalSeconds"/> by the longest wait the scheduler's timer accepts.
/// The per-resource <c>dream</c> configuration only switches dreaming on or off; these values apply to every resource.
/// </summary>
public sealed class DreamOptions
{
    /// <summary>The largest <see cref="CandidateBatchSize"/>.</summary>
    public const int MaxCandidateBatchSize = 1000;

    /// <summary>The largest <see cref="MaxToolRounds"/>.</summary>
    public const int ToolRoundsLimit = 50;

    /// <summary>The largest <see cref="MaxToolCallsPerRound"/>.</summary>
    public const int ToolCallsPerRoundLimit = 64;

    /// <summary>
    /// The longest wait, in milliseconds, the scheduler's timer accepts: <see cref="uint.MaxValue"/> − 1 (about 49.7 days),
    /// the longest timeout of <see cref="System.Threading.Timer"/>. Measured on .NET 10: <c>Task.Delay(TimeSpan, TimeProvider, CancellationToken)</c>
    /// and <see cref="TimeProvider.CreateTimer"/> accept it and reject one millisecond more, with the system clock and with
    /// <c>FakeTimeProvider</c> alike.
    /// </summary>
    public const long MaxTimerWaitMilliseconds = uint.MaxValue - 1L;

    /// <summary>
    /// The largest <see cref="ScanIntervalSeconds"/>, 536,870 (about 6.2 days): the largest whose longest failure wait,
    /// <see cref="DreamDefaults.MaxTickBackoffFactor"/> times it, is within <see cref="MaxTimerWaitMilliseconds"/>.
    /// </summary>
    public const int MaxScanIntervalSeconds = (int)(MaxTimerWaitMilliseconds / (1000L * DreamDefaults.MaxTickBackoffFactor));

    /// <summary>
    /// New explicit conclusions a collection needs since its last dream before an idle dream is scheduled for it; default 50.
    /// Only conclusions the deriver commits count.
    /// </summary>
    public int MinNewExplicit { get; set; } = 50;

    /// <summary>
    /// How long a collection must have had no new derived activity before an idle dream; any positive number of minutes (every
    /// one is a valid <see cref="TimeSpan"/>); default 60 minutes.
    /// </summary>
    public int IdleMinutes { get; set; } = 60;

    /// <summary>
    /// The least time between two automatic dreams of a collection, measured from the later of its last dream and its last
    /// dead-lettered dream; from 1 hour to the longest <see cref="TimeSpan"/> in whole hours (256,204,778); default 8 hours.
    /// Manual dreams ignore it.
    /// </summary>
    public int MinIntervalHours { get; set; } = 8;

    /// <summary>
    /// The scheduler's wait between scans, unless a deriver commit asks for one sooner; from 1 to
    /// <see cref="MaxScanIntervalSeconds"/> seconds; default 60 seconds. After a failed scan the wait doubles from this, up to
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

    /// <summary>
    /// The most tool calls of one model reply that run, from 1 to 64 (<see cref="ToolCallsPerRoundLimit"/>); default 16.
    /// Further calls of that reply are answered with an error.
    /// </summary>
    public int MaxToolCallsPerRound { get; set; } = 16;

    /// <summary>
    /// The input-token budget of one dream specialist run, not of each model call: the prompt, context, tool declarations
    /// and every round's calls and results are charged against it as they are added to the transcript; default 32,000.
    /// </summary>
    public int MaxInputTokens { get; set; } = 32000;

    /// <summary>The most conclusions one dream specialist may delete in one run; default 25.</summary>
    public int MaxDeletionsPerSpecialist { get; set; } = 25;

    /// <summary>The default <see cref="MaxTargetsPerReplacement"/>.</summary>
    public const int DefaultMaxTargetsPerReplacement = 3;

    /// <summary>The default <see cref="MaxCardRemovalsPerRun"/>.</summary>
    public const int DefaultMaxCardRemovalsPerRun = 10;

    /// <summary>
    /// The most entries of the peer card one dream run may remove or change, both <c>omni</c> specialists together; default 10.
    /// A card refresh that covers a deletion, and a rebuild, are not held to it.
    /// </summary>
    public int MaxCardRemovalsPerRun { get; set; } = DefaultMaxCardRemovalsPerRun;

    /// <summary>
    /// The most conclusions one replacement may supersede, and the most card entries one conclusion may justify removing,
    /// in one dream run; default 3.
    /// </summary>
    public int MaxTargetsPerReplacement { get; set; } = DefaultMaxTargetsPerReplacement;

    /// <summary>
    /// The automatic gates as the store rechecks them when it begins an unstarted idle dream (D33); <see cref="DreamGate"/>
    /// applies the same values.
    /// </summary>
    public DreamGateThresholds ToThresholds() =>
        new(MinNewExplicit, TimeSpan.FromMinutes(IdleMinutes), TimeSpan.FromHours(MinIntervalHours));
}
