using System.Diagnostics;
using System.Diagnostics.Metrics;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The <c>Nachos.Dream</c> activity source and meter (D12). They hold exactly one span, <see cref="DreamSpanName"/> (one per
/// handled dream, tagged <c>type</c> and <c>trigger</c>), and one counter, <see cref="OutcomeCounterName"/> (tagged
/// <c>type</c> and <c>outcome</c>), and nothing else: each model call already carries the <c>nachos.agent</c> and
/// <c>nachos.prompt</c> tags of the LLM pipeline.
/// </summary>
public static class DreamTelemetry
{
    public const string SourceName = "Nachos.Dream";

    /// <summary>The span of one handled dream.</summary>
    public const string DreamSpanName = "nachos.dream";

    /// <summary>The counter of finished dreams, by <c>type</c> and <c>outcome</c>.</summary>
    public const string OutcomeCounterName = "nachos.dream.outcome";

    internal static ActivitySource Source { get; } = new(SourceName);

    internal static Meter Meter { get; } = new(SourceName);

    private static Counter<long> Outcomes { get; } = Meter.CreateCounter<long>(
        OutcomeCounterName, "{dream}", "Finished dreams, by dream type and outcome.");

    /// <summary>Starts the span of one handled dream, or returns null when nothing listens.</summary>
    internal static Activity? StartDream(DreamType type, DreamTrigger trigger)
    {
        var activity = Source.StartActivity(DreamSpanName);
        activity?.SetTag("type", TypeName(type));
        activity?.SetTag("trigger", TriggerName(trigger));
        return activity;
    }

    /// <summary>Counts one finished dream.</summary>
    internal static void RecordOutcome(DreamType type, DreamOutcome outcome) =>
        Outcomes.Add(1,
            new KeyValuePair<string, object?>("type", TypeName(type)),
            new KeyValuePair<string, object?>("outcome", OutcomeName(outcome)));

    private static string TypeName(DreamType type) => type switch
    {
        DreamType.Omni => "omni",
        DreamType.CardRefresh => "card_refresh",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown dream type."),
    };

    private static string TriggerName(DreamTrigger trigger) => trigger switch
    {
        DreamTrigger.Manual => "manual",
        DreamTrigger.Idle => "idle",
        DreamTrigger.Deletion => "deletion",
        _ => throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "Unknown dream trigger."),
    };

    private static string OutcomeName(DreamOutcome outcome) => outcome switch
    {
        DreamOutcome.Succeeded => "succeeded",
        DreamOutcome.PartiallySucceeded => "partially_succeeded",
        DreamOutcome.Cancelled => "cancelled",
        DreamOutcome.Deleted => "deleted",
        DreamOutcome.Failed => "failed",
        DreamOutcome.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown dream outcome."),
    };
}
