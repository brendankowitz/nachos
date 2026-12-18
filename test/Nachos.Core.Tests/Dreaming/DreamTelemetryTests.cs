using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>D12: the <c>Nachos.Dream</c> source and meter hold one span and one counter, and nothing else.</summary>
public sealed class DreamTelemetryTests
{
    [Fact]
    public async Task SourceExposesOnlyTheDreamSpanAndOutcomeCounter()
    {
        // The source is process-wide, so tests running in parallel emit dream spans too; only spans stopped within this
        // test's execution context are its own.
        var ownContext = new AsyncLocal<bool> { Value = true };
        var spans = new List<Activity>();
        var instruments = new HashSet<string>(StringComparer.Ordinal);
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DreamTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (!ownContext.Value)
                {
                    return;
                }

                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(activities);
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == DreamTelemetry.SourceName)
                {
                    lock (instruments)
                    {
                        instruments.Add(instrument.Name);
                    }

                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.Start();

        using (DreamTelemetry.StartDream(DreamType.CardRefresh, DreamTrigger.Deletion))
        {
            DreamTelemetry.RecordOutcome(DreamType.CardRefresh, DreamOutcome.Succeeded);
        }

        // A specialist run with a tool round adds nothing to the dream source: its model calls carry the agent and prompt
        // tags of the LLM pipeline instead.
        using var loop = new DreamLoopKit();
        loop.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("done");
        await loop.RunAsync();

        instruments.ShouldBe([DreamTelemetry.OutcomeCounterName], ignoreOrder: true);
        Activity[] ours;
        lock (spans)
        {
            spans.Select(span => span.OperationName).Distinct().ShouldBe([DreamTelemetry.DreamSpanName]);
            ours = [.. spans.Where(span => (string?)span.GetTagItem("trigger") == "deletion")];
        }

        var span = ours.ShouldHaveSingleItem();
        span.GetTagItem("type").ShouldBe("card_refresh");
    }

    [Fact]
    public void OutcomeCounterIsTaggedByTypeAndOutcome()
    {
        var measured = new List<(long Value, string? Type, string? Outcome)>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == DreamTelemetry.SourceName && instrument.Name == DreamTelemetry.OutcomeCounterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var copied = tags.ToArray();
            string? Tag(string key) => copied.Where(tag => tag.Key == key).Select(tag => tag.Value as string).SingleOrDefault();
            lock (measured)
            {
                measured.Add((value, Tag("type"), Tag("outcome")));
            }
        });
        meters.Start();

        DreamTelemetry.RecordOutcome(DreamType.Omni, DreamOutcome.PartiallySucceeded);
        foreach (var outcome in Enum.GetValues<DreamOutcome>())
        {
            DreamTelemetry.RecordOutcome(DreamType.CardRefresh, outcome);
        }

        lock (measured)
        {
            measured.ShouldContain((1L, "omni", "partially_succeeded"));
            foreach (var outcome in new[] { "succeeded", "partially_succeeded", "cancelled", "deleted", "failed", "unknown" })
            {
                measured.ShouldContain((1L, "card_refresh", outcome));
            }
        }
    }
}
