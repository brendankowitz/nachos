using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>A chat's spans and logs name what happened, never what was said: no argument, message or exception text.</summary>
[Collection("Nachos.Llm activity source")]
public sealed class DialecticRedactionTests
{
    private const string Canary = "canary";

    [Theory]
    [InlineData("answered")]
    [InlineData("truncated")]
    [InlineData("unexpected tool failure")]
    [InlineData("provider failure")]
    public async Task SpansAndLogs_CarryNoContent(string scenario)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync($"{Canary}-conclusion");
        f.Tools.AddRange(
        [
            new StubTool(DialecticToolNames.SearchMessages, (_, _) => scenario == "unexpected tool failure"
                ? throw new InvalidOperationException($"{Canary}-tool-exception")
                : new ToolResult([], [ToolKit.Message("m0", $"{Canary}-message")])),
            new StubTool(DialecticToolNames.GrepMessages,
                (_, _) => throw new ToolArgumentException($"{Canary}-argument-error")),
        ]);
        f.Chat.EnqueueToolCalls(
            (DialecticToolNames.SearchMessages, new JsonObject { ["q"] = $"{Canary}-argument" }),
            (DialecticToolNames.GrepMessages, new JsonObject { ["q"] = $"{Canary}-argument" }));
        if (scenario == "provider failure")
        {
            f.Chat.EnqueueFailure(new HttpRequestException($"{Canary}-provider-exception"));
        }
        else
        {
            f.Chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"{Canary}-answer"))
            {
                FinishReason = scenario == "truncated" ? ChatFinishReason.Length : ChatFinishReason.Stop,
            });
        }

        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("test-request").SetIdFormat(ActivityIdFormat.W3C).Start();

        var error = await Record.ExceptionAsync(() => f.AnswerAsync(DialecticFixture.Ask(query: $"{Canary}-query", level: "medium")));

        (error is null).ShouldBe(scenario is "answered" or "truncated", error?.ToString());
        string[] written;
        lock (spans)
        {
            var mine = spans.Where(span => span.TraceId == parent.TraceId).ToList();
            mine.Select(span => span.Source.Name).ShouldContain(DialecticTelemetry.SourceName);
            written =
            [
                .. mine.SelectMany(span => span.TagObjects
                    .Concat(span.Events.SelectMany(e => e.Tags))
                    .Select(tag => $"{span.OperationName} {tag.Key}={tag.Value}")),
                .. mine.SelectMany(span => span.Events.Select(e => e.Name).Append(span.DisplayName).Append(span.StatusDescription ?? "")),
            ];
        }

        written.ShouldAllBe(text => !text.Contains(Canary, StringComparison.Ordinal));
        f.Memory.Logs.Entries.ShouldAllBe(entry => !entry.Message.Contains(Canary, StringComparison.Ordinal));
    }
}
