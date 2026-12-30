using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Context;
using Nachos.Core.Tokens;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class BoundDialecticToolTests
{
    private static readonly WordCounter Counter = new();

    private static int Charged(object? result) => Counter.Count(ModelInputRendering.ResultJson(result));

    private static void ShouldRecordNothing(DialecticToolContext context)
    {
        context.Evidence.CommitRound();
        var evidence = context.Evidence.ToEvidence();
        evidence.ToolCalls.ShouldBeEmpty();
        evidence.Conclusions.ShouldBeEmpty();
        evidence.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task RendersWithinBudget()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, _) => new ToolResult(
            [ToolKit.Conclusion("c1", sourceIds: ["p1"]), ToolKit.Conclusion("c2")], [ToolKit.Message("m1")]));
        var context = ToolKit.Context(budget: 10_000);
        var bound = new BoundDialecticTool(tool, context, Counter);

        bound.Name.ShouldBe(tool.Name);
        bound.Description.ShouldBe(tool.Description);
        bound.JsonSchema.GetRawText().ShouldBe(tool.ParametersSchema.GetRawText());
        context.Evidence.BeginRound();
        var result = await bound.InvokeAsync(new AIFunctionArguments
        {
            ["q"] = JsonElement.Parse("\"tea\""),
            ["n"] = 3,
        });
        context.Evidence.CommitRound();

        tool.Received.ShouldHaveSingleItem().ToJsonString().ShouldBe("""{"q":"tea","n":3}""");
        result.ShouldBeOfType<string>().ShouldNotContain("\n", customMessage: "the result is the compact JSON the adapter sends as is");
        ToolKit.Ids(result, "conclusions").ShouldBe(["c1", "c2"]);
        ToolKit.Ids(result, "messages").ShouldBe(["m1"]);
        var first = ToolKit.Parse(result)["conclusions"]![0]!.AsObject();
        first.ContainsKey("source_ids").ShouldBeFalse("only get_reasoning_chain rows carry their premises");
        context.Budget.Remaining.ShouldBe(10_000 - Charged(result));
        context.Budget.ToolResultCut.ShouldBeFalse();
        var evidence = context.Evidence.ToEvidence();
        evidence.Conclusions.Select(c => c.Id).ShouldBe(["c1", "c2"]);
        evidence.Conclusions[0].SourceIds.ShouldBe(["p1"]);
        evidence.Messages.Select(m => m.Id).ShouldBe(["m1"]);
        evidence.ToolCalls.ShouldHaveSingleItem().ToolInput.ToJsonString().ShouldBe("""{"q":"tea","n":3}""");
    }

    [Fact]
    public async Task RendersWithinRemainingInputBudget_ChargesIt_SetsCut()
    {
        var words = ContextKit.Words(100);
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, _) => new ToolResult(
            [ToolKit.Conclusion("c1", words), ToolKit.Conclusion("c2", words), ToolKit.Conclusion("c3", words)],
            [ToolKit.Message("m1")]));
        // Two large rows fit what remains of the request's budget, which is far below MaxResultTokens; three do not, and
        // the small row after them still does.
        var context = ToolKit.Context(budget: 250);
        var bound = new BoundDialecticTool(tool, context, Counter);

        context.Evidence.BeginRound();
        var result = await bound.InvokeAsync(new AIFunctionArguments { ["q"] = "tea" });
        context.Evidence.CommitRound();

        ToolKit.Ids(result, "conclusions").ShouldBe(["c1", "c2"]);
        ToolKit.Ids(result, "messages").ShouldBe(["m1"]);
        context.Budget.Remaining.ShouldBe(250 - Charged(result));
        context.Budget.ToolResultCut.ShouldBeTrue();
        context.Evidence.ToEvidence().Conclusions.Select(c => c.Id).ShouldBe(["c1", "c2"]);
        context.Evidence.ToEvidence().Messages.Select(m => m.Id).ShouldBe(["m1"]);
    }

    [Fact]
    public async Task ARowTooLongForTheResult_IsSkipped_NotTheRowsAfterIt()
    {
        var tool = new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult(
            [], [ToolKit.Message("long", ContextKit.Words(BoundDialecticTool.MaxResultTokens + 1)), ToolKit.Message("m2")]));
        var context = ToolKit.Context();

        var result = await InvokeAsync(tool, context, Counter);

        ToolKit.Ids(result, "messages").ShouldBe(["m2"]);
        ToolKit.Parse(result)["rows_left_out"]!.GetValue<int>().ShouldBe(1);
        context.Evidence.ToEvidence().Messages.Select(m => m.Id).ShouldBe(["m2"]);
        context.Budget.Remaining.ShouldBe(1_000_000 - Charged(result));
    }

    [Fact]
    public async Task WhenNoRowFitsWhole_TheFirstIsSentShortened_AndMarked()
    {
        var content = ContextKit.Words(BoundDialecticTool.MaxResultTokens * 2);
        var tool = new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult(
            [], [ToolKit.Message("first", content), ToolKit.Message("second", content)]));
        var context = ToolKit.Context();

        var result = await InvokeAsync(tool, context, Counter);

        ToolKit.Ids(result, "messages").ShouldBe(["first"]);
        var row = ToolKit.Parse(result)["messages"]![0]!;
        row["truncated"]!.GetValue<bool>().ShouldBeTrue();
        var sent = row["content"]!.GetValue<string>();
        content.ShouldStartWith(sent);
        Counter.Count(sent).ShouldBeGreaterThan(BoundDialecticTool.MaxResultTokens - 100, "as much of it as fits is sent");
        Charged(result).ShouldBeLessThanOrEqualTo(BoundDialecticTool.MaxResultTokens);
        ToolKit.Parse(result)["rows_left_out"]!.GetValue<int>().ShouldBe(1);
        context.Evidence.ToEvidence().Messages.Select(m => m.Id).ShouldBe(["first"]);
    }

    [Fact]
    public async Task AShortenedRow_NeverEndsInHalfACharacter()
    {
        var content = string.Concat(Enumerable.Repeat("\U0001F600", 400));
        var tool = new StubTool(DialecticToolNames.SearchConclusions,
            (_, _) => new ToolResult([ToolKit.Conclusion("c1", content)], []));

        for (var budget = 300; budget < 304; budget++)
        {
            var result = await InvokeAsync(tool, ToolKit.Context(budget: budget), new CharacterCounter());

            var sent = ToolKit.Parse(result)["conclusions"]![0]!["content"]!.GetValue<string>();
            sent.Length.ShouldBeGreaterThan(0);
            (sent.Length % 2).ShouldBe(0, "a surrogate pair is kept whole or left out");
        }
    }

    [Fact]
    public async Task ABudgetCutToNoRow_SaysHowManyWereLeftOut()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions,
            (_, _) => new ToolResult([ToolKit.Conclusion("c1"), ToolKit.Conclusion("c2")], []));
        var context = ToolKit.Context(budget: 80);

        var result = await InvokeAsync(tool, context, new CharacterCounter());

        result.ShouldBe("""{"conclusions":[],"messages":[],"rows_left_out":2}""");
        context.Budget.ToolResultCut.ShouldBeTrue();
        context.Budget.Remaining.ShouldBe(80 - ((string)result!).Length);
        context.Evidence.ToEvidence().Conclusions.ShouldBeEmpty();
    }

    [Fact]
    public void TheReservationForACall_CoversTheNoteThatEveryRowWasLeftOut()
    {
        // A counter for which the note costs more than the refusal does, as a tokenizer may.
        var counter = new BracketCounter();

        var reserved = counter.Count(BoundDialecticTool.LongestResultWithoutRows(counter));

        reserved.ShouldBeGreaterThanOrEqualTo(counter.Count("""{"conclusions":[],"messages":[],"rows_left_out":999}"""));
        reserved.ShouldBeGreaterThanOrEqualTo(counter.Count(BoundDialecticTool.NotRunResult));
    }

    private sealed class BracketCounter : ITokenCounter
    {
        public int Count(string text) => text.Length + 100 * text.Count(c => c == '[');
    }

    private static async Task<object?> InvokeAsync(IDialecticTool tool, DialecticToolContext context, ITokenCounter counter)
    {
        context.Evidence.BeginRound();
        var result = await new BoundDialecticTool(tool, context, counter).InvokeAsync(new AIFunctionArguments());
        context.Evidence.CommitRound();
        return result;
    }

    private sealed class CharacterCounter : ITokenCounter
    {
        public int Count(string text) => text.Length;
    }

    [Fact]
    public async Task NoRoomForTheWrapper_ChargesNothing_SetsCut()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, _) => new ToolResult([ToolKit.Conclusion("c1")], []));
        var context = ToolKit.Context(budget: 0);
        var bound = new BoundDialecticTool(tool, context, new RecordingTokenCounter());

        context.Evidence.BeginRound();
        var result = await bound.InvokeAsync(new AIFunctionArguments());
        context.Evidence.CommitRound();

        result.ShouldBe(BoundDialecticTool.EmptyResult);
        BoundDialecticTool.EmptyResult.ShouldBe("""{"conclusions":[],"messages":[]}""");
        context.Budget.Remaining.ShouldBe(0);
        context.Budget.ToolResultCut.ShouldBeTrue();
        context.Evidence.ToEvidence().Conclusions.ShouldBeEmpty();
        context.Evidence.ToEvidence().ToolCalls.ShouldHaveSingleItem("the call executed; only its rows were not read");
    }

    [Fact]
    public async Task ArgumentError_ReturnsErrorJson()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions,
            (_, _) => throw new ToolArgumentException("top_k must be from 1 to 25."));
        var context = ToolKit.Context(budget: 1_000);
        var bound = new BoundDialecticTool(tool, context, Counter);

        context.Evidence.BeginRound();
        var result = await bound.InvokeAsync(new AIFunctionArguments { ["top_k"] = 0 });

        result.ShouldBe("""{"error":"top_k must be from 1 to 25."}""");
        result.ShouldBe(BoundDialecticTool.ErrorResult("top_k must be from 1 to 25."));
        context.Budget.Remaining.ShouldBe(1_000, "the tool loop charges each error result, so the bound tool must not");
        context.Budget.ToolResultCut.ShouldBeFalse();
        ShouldRecordNothing(context);
    }

    [Fact]
    public async Task WritesToolSpan()
    {
        using var testSource = new ActivitySource($"bound-tool-test-{Guid.NewGuid():N}");
        ActivityTraceId? traceId = null;
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == testSource.Name || s.Name == DialecticTelemetry.SourceName,
            // Only this test's trace is sampled, so spans from tests running in parallel are neither created nor seen.
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Source == testSource || options.Parent.TraceId == traceId
                    ? ActivitySamplingResult.AllData
                    : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                {
                    lock (spans)
                    {
                        spans.Add(activity);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, _) => new ToolResult([ToolKit.Conclusion("c1")], []));
        var bound = new BoundDialecticTool(tool, ToolKit.Context(), Counter);

        using (var root = testSource.StartActivity("root")!)
        {
            traceId = root.TraceId;
            await bound.InvokeAsync(new AIFunctionArguments { ["query"] = "tea" });
        }

        var span = spans.Where(s => s.Source.Name == DialecticTelemetry.SourceName).ShouldHaveSingleItem();
        span.OperationName.ShouldBe("nachos.dialectic.tool");
        span.GetTagItem("gen_ai.operation.name").ShouldBe("execute_tool");
        span.GetTagItem("gen_ai.tool.name").ShouldBe(DialecticToolNames.SearchConclusions);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return new ToolResult([ToolKit.Conclusion("c1")], []);
        });
        var context = ToolKit.Context();
        var bound = new BoundDialecticTool(tool, context, Counter);

        context.Evidence.BeginRound();
        await Should.ThrowAsync<OperationCanceledException>(() => bound.InvokeAsync(new AIFunctionArguments(), cancelled.Token).AsTask());

        context.Budget.Remaining.ShouldBe(1_000_000);
        ShouldRecordNothing(context);
    }

    [Fact]
    public async Task UnexpectedException_Propagates()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, _) => throw new InvalidOperationException("store broke"));
        var context = ToolKit.Context();
        var bound = new BoundDialecticTool(tool, context, Counter);

        context.Evidence.BeginRound();
        (await Should.ThrowAsync<InvalidOperationException>(() => bound.InvokeAsync(new AIFunctionArguments()).AsTask()))
            .Message.ShouldBe("store broke");

        ShouldRecordNothing(context);
    }

    [Fact]
    public async Task ServiceUnavailable_Propagates()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions,
            (_, _) => throw new ServiceUnavailableException("No embedding generator is registered."));
        var context = ToolKit.Context();
        var bound = new BoundDialecticTool(tool, context, Counter);

        context.Evidence.BeginRound();
        await Should.ThrowAsync<ServiceUnavailableException>(() => bound.InvokeAsync(new AIFunctionArguments()).AsTask());

        ShouldRecordNothing(context);
    }
}
