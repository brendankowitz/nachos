using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Dreaming;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

public sealed class DreamAgentLoopTests
{
    [Fact]
    public async Task StopsOnFinalAnswer()
    {
        using var kit = new DreamLoopKit();
        kit.Chat.EnqueueText("no changes needed");

        var answer = await kit.RunAsync(DreamAgentLoop.InductionAgent);

        answer.ShouldBe("no changes needed");
        var request = kit.Chat.Requests.ShouldHaveSingleItem();
        request.Messages.Select(m => m.Role).ShouldBe([ChatRole.System, ChatRole.User]);
        request.Messages[0].Text.ShouldBe(DreamAgentLoop.Prompt(DreamAgentLoop.InductionAgent).Render(new Dictionary<string, string>()));
        request.Messages[1].Text.ShouldBe(kit.Context.ToUserMessage());
        request.Options!.Tools!.Select(tool => tool.Name).ShouldBe([DreamLoopKit.Echo]);
        request.Options.ToolMode.ShouldBe(ChatToolMode.Auto);
        kit.Echoed.ShouldBeEmpty();
    }

    [Fact]
    public async Task ExecutesToolCallsAndFeedsResults()
    {
        using var kit = new DreamLoopKit();
        kit.Model = new MalformedFirstCallClient(kit.Chat);
        kit.Chat.EnqueueToolCalls((DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }), ("no_such_tool", new JsonObject()))
            .EnqueueText("done");

        var answer = await kit.RunAsync();

        answer.ShouldBe("done");
        var requests = kit.Chat.Requests;
        requests.Count.ShouldBe(2);
        // Arguments the adapter could not parse are answered with an error, without running the tool (as M4 does).
        var afterMalformed = requests[0].Messages;
        afterMalformed[^2].Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().CallId.ShouldBe("bad-call");
        var malformed = afterMalformed[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem();
        malformed.CallId.ShouldBe("bad-call");
        malformed.Result.ShouldBe(BoundDialecticTool.ErrorResult("the arguments are not valid JSON"));

        // Every call of a turn is answered in order: a known tool with its result, an unknown one with an error.
        var next = requests[1].Messages;
        next[^2].Role.ShouldBe(ChatRole.Assistant);
        next[^1].Role.ShouldBe(ChatRole.Tool);
        var calls = next[^2].Contents.OfType<FunctionCallContent>().ToList();
        var results = next[^1].Contents.OfType<FunctionResultContent>().ToList();
        calls.Select(call => call.Name).ShouldBe([DreamLoopKit.Echo, "no_such_tool"]);
        results.Select(result => result.CallId).ShouldBe(calls.Select(call => call.CallId));
        results.Select(result => result.Result).ShouldBe(["found tea", BoundDialecticTool.ErrorResult("unknown tool")]);
        kit.Echoed.ShouldBe(["tea"]);
    }

    [Fact]
    public async Task RoundCapThrowsSpecialistException()
    {
        using var kit = new DreamLoopKit();
        kit.Options.MaxToolRounds = 2;
        kit.Chat.CallWhileToolsOffered(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }, "unreachable");

        var error = await Should.ThrowAsync<DreamSpecialistException>(() => kit.RunAsync());

        error.Reason.ShouldBe(DreamPartialReason.ToolRoundCap);
        FailureReasons.Of(error).ShouldBe(FailureReasons.ToolRoundCap);
        kit.Echoed.Count.ShouldBe(2, "only MaxToolRounds rounds of tool calls run");
        kit.Chat.Requests.Count.ShouldBe(3, "the call after the last round still asked for tools");
    }

    [Fact]
    public async Task TransientProviderFailurePropagates()
    {
        // A provider failure, first call or later, propagates unchanged, so the queue can release the item without
        // charging an attempt (§10.4).
        using var kit = new DreamLoopKit();
        var busy = new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable);
        kit.Chat.EnqueueFailure(busy);
        (await Should.ThrowAsync<HttpRequestException>(() => kit.RunAsync())).ShouldBeSameAs(busy);

        var later = new HttpRequestException("too many", null, HttpStatusCode.TooManyRequests);
        kit.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueFailure(later);
        (await Should.ThrowAsync<HttpRequestException>(() => kit.RunAsync())).ShouldBeSameAs(later);

        // A lost lease or a cancellation inside a tool is never turned into a tool result.
        var lost = new LeaseLostException("dream:omni:W:bob:alice");
        kit.Chat.EnqueueToolCall("lose_lease", []);
        (await Should.ThrowAsync<LeaseLostException>(() => kit.RunAsync(tools: [new TestFunction("lose_lease", _ => throw lost)])))
            .ShouldBeSameAs(lost);
        using var cts = new CancellationTokenSource();
        kit.Chat.EnqueueToolCall("cancel", []);
        await Should.ThrowAsync<OperationCanceledException>(() => kit.RunAsync(tools: [new TestFunction("cancel", _ =>
        {
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            return "never";
        })], ct: cts.Token));
    }

    /// <summary>JSON can escape half a surrogate pair, which is no string; the model is told its arguments are invalid.</summary>
    [Theory]
    [InlineData("""{"query":"tea \ud83d"}""")]
    [InlineData("""{"query":{"\ud83d":1}}""")]
    public async Task ArgumentsThatAreNoTextAreAnsweredAsInvalid(string arguments)
    {
        using var kit = new DreamLoopKit();
        var call = new FunctionCallContent("call-1", DreamLoopKit.Echo,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments));
        kit.Chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))).EnqueueText("done");

        (await kit.RunAsync()).ShouldBe("done");

        kit.Echoed.ShouldBeEmpty();
        var next = kit.Chat.Requests[1].Messages;
        next[^1].Contents.ShouldHaveSingleItem().ShouldBeOfType<FunctionResultContent>().Result
            .ShouldBe(BoundDialecticTool.ErrorResult("the arguments are not valid JSON"));
        next[^2].Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().Arguments.ShouldBeNull();
    }

    [Fact]
    public async Task ToolCallsOfAFilteredReplyRunNothingAndFailTheSpecialist()
    {
        using var kit = new DreamLoopKit();
        kit.Model = new FinishReasonClient(kit.Chat, _ => ChatFinishReason.ContentFilter);
        kit.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("unreachable");

        var error = await Should.ThrowAsync<DreamSpecialistException>(() => kit.RunAsync());

        error.Reason.ShouldBeNull();
        error.Message.ShouldStartWith(DreamSpecialistException.FinalAnswerIncomplete);
        FailureReasons.Of(error).ShouldBe(FailureReasons.ContentFiltered);
        kit.Echoed.ShouldBeEmpty();
        kit.Chat.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARowTooLongForAReadDoesNotHideTheRowsAfterIt()
    {
        using var kit = new DreamLoopKit();
        using var f = await new MemoryFixture(kit.Counter).SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);
        // The newest conclusion, so the first row of the read, is far longer than a whole result may be.
        await f.AddAsync(string.Join(' ', Enumerable.Repeat("tea", 6_000)), session: null);
        var budget = new InputBudget(100_000);
        var tools = DreamToolKit.Toolset(f).For(DreamAgentLoop.DeductionAgent, kit.Context, budget, []);
        kit.Chat.EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject { ["limit"] = 3 }).EnqueueText("done");

        await kit.RunAsync(tools: tools, budget: budget);

        var result = JsonNode.Parse(kit.Chat.Requests[^1].Messages[^1].Contents.OfType<FunctionResultContent>()
            .ShouldHaveSingleItem().Result.ShouldBeOfType<string>())!.AsObject();
        DreamToolKit.ConclusionIds(result).ShouldBe([memory.Deductive.PublicId, memory.Unattributed.PublicId]);
        result["rows_left_out"]!.GetValue<int>().ShouldBe(1);
    }

    private const string OverLimit = "at most 2 tool calls run in one round; this call was not run";
    private const string NotRun = """{"error":"this call was not run: the input budget is used up"}""";

    private static IEnumerable<object?> ResultsSent(ChatRequest request) =>
        request.Messages[^1].Contents.OfType<FunctionResultContent>().Select(result => result.Result);

    [Fact]
    public async Task CallsPastTheRoundLimitAreAnsweredWithoutRunning()
    {
        using var kit = new DreamLoopKit();
        using var f = await new MemoryFixture(kit.Counter).SeedAsync();
        var staged = new DreamStagedChanges();
        kit.Options.MaxToolCallsPerRound = 2;
        kit.Chat.EnqueueToolCalls(
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "a" }),
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "b" }),
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "c" }),
                (DreamToolNames.UpdatePeerCard, DreamArgs.Card()))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card())
            .EnqueueText("done");

        (await kit.RunAsync(tools: [kit.EchoTool(), new UpdatePeerCardTool(f.Conclusions, kit.Context, staged)])).ShouldBe("done");

        kit.Echoed.ShouldBe(["a", "b"]);
        var refused = BoundDialecticTool.ErrorResult(OverLimit);
        ResultsSent(kit.Chat.Requests[1]).ShouldBe(["found a", "found b", refused, refused]);
        // Sent again in a later round, within the limit, the staging call works.
        staged.CardEntries.ShouldNotBeNull();
        ResultsSent(kit.Chat.Requests[2]).ShouldHaveSingleItem().ShouldBeOfType<string>().ShouldContain("\"staged\":true");
    }

    [Fact]
    public async Task AStagingCallPastTheRoundLimitStagesNothing()
    {
        using var kit = new DreamLoopKit();
        using var f = await new MemoryFixture(kit.Counter).SeedAsync();
        var staged = new DreamStagedChanges();
        kit.Options.MaxToolCallsPerRound = 2;
        kit.Chat.EnqueueToolCalls(
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "a" }),
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "b" }),
                (DreamToolNames.UpdatePeerCard, DreamArgs.Card()))
            .EnqueueText("done");

        await kit.RunAsync(tools: [kit.EchoTool(), new UpdatePeerCardTool(f.Conclusions, kit.Context, staged)]);

        staged.CardEntries.ShouldBeNull();
    }

    /// <summary>
    /// The budget fits the round's reservation and not one token more: the read is cut, and every later call of the round is
    /// answered as not run, a staging one included, within what was reserved.
    /// </summary>
    [Fact]
    public async Task CallsAfterACutResultAreAnsweredWithoutRunning()
    {
        using var kit = new DreamLoopKit();
        using var f = await new MemoryFixture(kit.Counter).SeedAsync();
        await DreamToolKit.SeedAsync(f);
        var staged = new DreamStagedChanges();
        List<AIFunction> Tools(InputBudget budget) =>
        [
            .. DreamToolKit.Toolset(f).For(DreamAgentLoop.DeductionAgent, kit.Context, budget, []),
            new UpdatePeerCardTool(f.Conclusions, kit.Context, staged),
        ];
        void Calls() => kit.Chat.EnqueueToolCalls(
                (DreamToolNames.GetRecentConclusions, new JsonObject { ["limit"] = 2 }),
                (DreamToolNames.UpdatePeerCard, DreamArgs.Card()))
            .EnqueueText("done");

        // A first run shows the reply, so the reservation can be counted exactly.
        Calls();
        var roomy = new InputBudget(100_000);
        await kit.RunAsync(tools: Tools(roomy), budget: roomy);
        var reply = kit.Chat.Requests[^1].Messages[^2];
        var declarations = kit.Chat.Requests[0].Options!.Tools;
        var reserve = new ChatMessage(ChatRole.Tool,
            [.. reply.Contents.OfType<FunctionCallContent>().Select(call => new FunctionResultContent(call.CallId, NotRun))]);
        var exact = ModelInputRendering.Count(kit.Counter, kit.Chat.Requests[0].Messages, declarations)
            + ModelInputRendering.Count(kit.Counter, [reply, reserve], tools: null);

        staged = new DreamStagedChanges();
        Calls();
        var budget = new InputBudget(exact);
        var exhausted = false;
        var answer = await kit.CreateLoop().RunAsync(
            DreamAgentLoop.DeductionAgent, DreamAgentLoop.Prompt(DreamAgentLoop.DeductionAgent), kit.Context, Tools(budget), budget,
            CancellationToken.None, () => exhausted = true);

        answer.ShouldBe("done");
        exhausted.ShouldBeTrue();
        staged.CardEntries.ShouldBeNull();
        var last = kit.Chat.Requests[^1];
        ResultsSent(last).Last().ShouldBe(NotRun);
        budget.ToolResultCut.ShouldBeTrue();
        budget.Remaining.ShouldBe(exact - ModelInputRendering.Count(kit.Counter, last.Messages, declarations));
    }

    [Fact]
    public async Task AReadAndADeleteInOneReplyDoNotCountAsRead()
    {
        // The model writes both calls before it has seen either result.
        using var kit = new DreamLoopKit();
        using var f = await new MemoryFixture(kit.Counter).SeedAsync();
        var old = await f.AddAsync("alice likes tea");
        var newer = await f.AddAsync("alice likes coffee now");
        var staged = new DreamStagedChanges();
        var budget = new InputBudget(100_000);
        List<AIFunction> tools =
        [
            .. DreamToolKit.Toolset(f).For(DreamAgentLoop.DeductionAgent, kit.Context, budget, []),
            new DeleteConclusionsTool(f.Conclusions, kit.Context, staged, maxDeletions: 25),
        ];
        var deletion = DreamArgs.Deletions(DreamArgs.Deletion(old.PublicId, newer.PublicId));
        kit.Chat.EnqueueToolCalls(
                (DreamToolNames.GetRecentConclusions, new JsonObject()),
                (DreamToolNames.DeleteConclusions, deletion))
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, (JsonObject)deletion.DeepClone())
            .EnqueueText("done");

        await kit.RunAsync(tools: tools, budget: budget);

        ResultsSent(kit.Chat.Requests[1]).Last().ShouldBeOfType<string>().ShouldContain("has not been read");
        // Once the read has been sent to the model, the same deletion is staged.
        ResultsSent(kit.Chat.Requests[2]).ShouldHaveSingleItem().ShouldBeOfType<string>().ShouldNotContain("error");
        staged.TombstonedConclusionIds.ShouldBe([old.PublicId]);
    }

    [Fact]
    public async Task ACallNotRunAfterACutIsChargedOnlyItsOwnAnswer()
    {
        // The counter makes the longest answer without rows, which a call that may run is held at, longer than the answer of
        // one that is not run; with the real one they cost the same.
        using var kit = new DreamLoopKit();
        kit.LoopCounter = new LongNoteCounter();
        var budget = new InputBudget(100_000);
        var cutting = new TestFunction(DreamLoopKit.Echo, _ =>
        {
            budget.ToolResultCut = true;
            return "cut";
        });
        kit.Chat.EnqueueToolCalls(
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "a" }),
                (DreamLoopKit.Echo, new JsonObject { ["query"] = "b" }))
            .EnqueueText("done");

        await kit.RunAsync(tools: [cutting], budget: budget);

        var last = kit.Chat.Requests[^1];
        ResultsSent(last).ShouldBe(["cut", NotRun]);
        budget.Remaining.ShouldBe(
            100_000 - ModelInputRendering.Count(kit.LoopCounter, last.Messages, kit.Chat.Requests[0].Options!.Tools));
    }

    private sealed class LongNoteCounter : ITokenCounter
    {
        public int Count(string text) => text.Length + (text.Contains("rows_left_out", StringComparison.Ordinal) ? 1_000 : 0);
    }

    [Fact]
    public async Task ChargesInputBudget()
    {
        using var kit = new DreamLoopKit();
        kit.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("done");
        var budget = new InputBudget(100_000);

        await kit.RunAsync(budget: budget);

        // The budget holds exactly what the last call sent: the prompt, the context, the declarations and the round.
        kit.Chat.Requests.Count.ShouldBe(2);
        var last = kit.Chat.Requests[^1];
        budget.Remaining.ShouldBe(100_000 - ModelInputRendering.Count(kit.Counter, last.Messages, last.Options!.Tools));
        var fixedPart = kit.Chat.Requests[0];
        var fixedTokens = ModelInputRendering.Count(kit.Counter, fixedPart.Messages, fixedPart.Options!.Tools);

        // A round that does not fit is not run: the specialist answers without tools, within what was charged.
        using var tight = new DreamLoopKit();
        tight.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("out of room");
        (await tight.RunAsync(budget: new InputBudget(fixedTokens + 5))).ShouldBe("out of room");
        tight.Echoed.ShouldBeEmpty();
        tight.Chat.Requests.Count.ShouldBe(2);
        tight.Chat.Requests[1].Options!.Tools.ShouldBeNull();
        tight.Chat.Requests[1].Messages.Count.ShouldBe(2);

        // A prompt and context that do not fit end the specialist before any model call.
        using var tiny = new DreamLoopKit();
        var error = await Should.ThrowAsync<DreamSpecialistException>(() => tiny.RunAsync(budget: new InputBudget(fixedTokens - 1)));
        error.Reason.ShouldBeNull();
        FailureReasons.Of(error).ShouldBe(FailureReasons.DreamPromptTooLong);
        tiny.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChargesABoundReadToolResultOnce()
    {
        // A bound read tool charges its own result; the loop refunds the placeholder it held and must not charge it again.
        using var kit = new DreamLoopKit();
        using var f = await new MemoryFixture(kit.Counter).SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);
        var budget = new InputBudget(100_000);
        var tools = DreamToolKit.Toolset(f).For(DreamAgentLoop.DeductionAgent, kit.Context, budget, []);
        kit.Chat.EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject { ["limit"] = 2 }).EnqueueText("done");

        (await kit.RunAsync(tools: tools, budget: budget)).ShouldBe("done");

        var last = kit.Chat.Requests[^1];
        var result = last.Messages[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result.ShouldBeOfType<string>();
        DreamToolKit.ConclusionIds(JsonNode.Parse(result)!.AsObject())
            .ShouldBe([memory.Deductive.PublicId, memory.Unattributed.PublicId], "the real tool ran over the store");
        budget.Remaining.ShouldBe(100_000 - ModelInputRendering.Count(kit.Counter, last.Messages, last.Options!.Tools),
            "the budget holds exactly what the last call sent");
    }

    [Fact]
    public async Task BlankFinalAnswerFailsTheSpecialist()
    {
        // An answer with no text, or a response without an assistant message, is not a final answer: the specialist
        // fails rather than reporting success, so nothing it staged is committed.
        using var kit = new DreamLoopKit();
        kit.Chat.EnqueueText(" \n ").EnqueueText("").EnqueueStream();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var error = await Should.ThrowAsync<DreamSpecialistException>(() => kit.RunAsync(), $"attempt {attempt}");
            error.Reason.ShouldBeNull();
            FailureReasons.Of(error).ShouldBe(FailureReasons.NoFinalAnswer);
        }

        kit.Chat.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task BlankAnswerAfterBudgetExhaustionFailsTheSpecialist()
    {
        var fixedTokens = await DreamLoopKit.FixedTokensAsync();

        // The round does not fit, so the specialist is asked once more without tools and answers with nothing.
        using var blank = new DreamLoopKit();
        blank.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("  ");
        var blankError = await Should.ThrowAsync<DreamSpecialistException>(() => blank.RunAsync(budget: new InputBudget(fixedTokens + 5)));
        blankError.Reason.ShouldBeNull();
        FailureReasons.Of(blankError).ShouldBe(FailureReasons.NoFinalAnswer);
        blank.Chat.Requests.Count.ShouldBe(2);
        blank.Chat.Requests[1].Options!.Tools.ShouldBeNull();

        // A tool call where no tools were offered is not an answer either, even with text beside it.
        using var calling = new DreamLoopKit();
        calling.Model = new ToolCallWithoutToolsClient(calling.Chat);
        calling.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" });
        var callingError = await Should.ThrowAsync<DreamSpecialistException>(() => calling.RunAsync(budget: new InputBudget(fixedTokens + 5)));
        callingError.Reason.ShouldBeNull();
        FailureReasons.Of(callingError).ShouldBe(FailureReasons.NoFinalAnswer);
        calling.Echoed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("length", FailureReasons.CutAtProfileLimit)]
    [InlineData("content_filter", FailureReasons.ContentFiltered)]
    public async Task TruncatedFinalAnswerFailsTheSpecialist(string finishReason, string code)
    {
        // Text the provider marked as cut short (out of output tokens, or filtered) is an unfinished answer: the specialist
        // fails rather than reporting success, so nothing it staged is committed.
        var reason = new ChatFinishReason(finishReason);
        reason.ShouldBeOneOf(ChatFinishReason.Length, ChatFinishReason.ContentFilter);
        using var kit = new DreamLoopKit();
        kit.Model = new FinishReasonClient(kit.Chat, _ => reason);
        kit.Chat.EnqueueText("I updated the card and");

        var error = await Should.ThrowAsync<DreamSpecialistException>(() => kit.RunAsync());

        error.Reason.ShouldBeNull();
        error.Message.ShouldStartWith(DreamSpecialistException.FinalAnswerIncomplete + ":");
        error.Message.ShouldContain($"'{finishReason}'");
        FailureReasons.Of(error).ShouldBe(code);
        kit.Chat.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TruncatedAnswerAfterBudgetExhaustionFailsTheSpecialist()
    {
        var fixedTokens = await DreamLoopKit.FixedTokensAsync();

        // The round does not fit, so the specialist answers once more without tools, and that answer is cut short.
        using var kit = new DreamLoopKit();
        kit.Model = new FinishReasonClient(kit.Chat,
            options => options?.Tools is null ? ChatFinishReason.Length : ChatFinishReason.ToolCalls);
        kit.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("from what I read so far");

        var error = await Should.ThrowAsync<DreamSpecialistException>(() => kit.RunAsync(budget: new InputBudget(fixedTokens + 5)));

        error.Reason.ShouldBeNull();
        error.Message.ShouldStartWith(DreamSpecialistException.FinalAnswerIncomplete + ":");
        FailureReasons.Of(error).ShouldBe(FailureReasons.CutAtProfileLimit);
        kit.Echoed.ShouldBeEmpty();
        kit.Chat.Requests.Count.ShouldBe(2);
        kit.Chat.Requests[1].Options!.Tools.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("stop")]
    public async Task NullOrStopFinishReasonIsAccepted(string? finishReason)
    {
        // Guard: clients that report no finish reason, or a normal stop, still complete on both final-answer paths.
        ChatFinishReason? reason = finishReason is null ? null : new ChatFinishReason(finishReason);
        using var kit = new DreamLoopKit();
        kit.Model = new FinishReasonClient(kit.Chat, _ => reason);
        kit.Chat.EnqueueText("no changes needed");
        (await kit.RunAsync()).ShouldBe("no changes needed");

        var fixedTokens = await DreamLoopKit.FixedTokensAsync();
        using var tight = new DreamLoopKit();
        tight.Model = new FinishReasonClient(tight.Chat, options => options?.Tools is null ? reason : ChatFinishReason.ToolCalls);
        tight.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("out of room");
        (await tight.RunAsync(budget: new InputBudget(fixedTokens + 5))).ShouldBe("out of room");
        tight.Chat.Requests[1].Options!.Tools.ShouldBeNull();
    }

    [Fact]
    public async Task ResultThatNoLongerFitsAfterItsToolRanFailsTheSpecialist()
    {
        // Guard: the round fits with its placeholder result, the tool runs, and its real result does not fit. The tool may
        // have staged a change the agent would never see, so the specialist fails instead of answering without it.
        var fixedTokens = await DreamLoopKit.FixedTokensAsync();
        using var kit = new DreamLoopKit();
        var runs = 0;
        var large = new TestFunction(DreamLoopKit.Echo, _ =>
        {
            runs++;
            return string.Join(' ', Enumerable.Repeat("tea", 2_000));
        });
        kit.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("unreachable");

        var error = await Should.ThrowAsync<DreamSpecialistException>(() =>
            kit.RunAsync(tools: [large], budget: new InputBudget(fixedTokens + 200)));

        error.Reason.ShouldBeNull();
        FailureReasons.Of(error).ShouldBe(FailureReasons.DreamToolResultTooLong);
        runs.ShouldBe(1, "the round fit, so its tool ran");
        kit.Chat.Requests.Count.ShouldBe(1, "the result that did not fit was never sent");
    }

    [Fact]
    public async Task TagsAgentAndPromptOnEveryCall()
    {
        foreach (var agent in DreamAgentLoop.Agents)
        {
            using var kit = new DreamLoopKit();
            kit.Chat.EnqueueToolCall(DreamLoopKit.Echo, new JsonObject { ["query"] = "tea" }).EnqueueText("done");

            await kit.RunAsync(agent);

            var requests = kit.Chat.Requests;
            requests.Count.ShouldBe(2);
            var prompt = DreamAgentLoop.Prompt(agent);
            prompt.Id.ShouldBe(agent);
            prompt.Version.ShouldBe("1");
            foreach (var request in requests)
            {
                var tags = request.Options!.AdditionalProperties!;
                tags[AgentCallTags.AgentTag].ShouldBe(agent);
                tags[AgentCallTags.WorkspaceTag].ShouldBe(MemoryFixture.W);
                tags[AgentCallTags.PromptTag].ShouldBe($"{agent}@1");
            }

            // One pin per run (M4 D12): every call after the first success stays on the provider that answered it.
            requests[0].Options!.AdditionalProperties![FallbackPin.PropertyKey].ShouldBeOfType<FallbackPin>()
                .ShouldBeSameAs(requests[1].Options!.AdditionalProperties![FallbackPin.PropertyKey]);
        }

        using var unknown = new DreamLoopKit();
        await Should.ThrowAsync<ArgumentException>(() =>
            unknown.CreateLoop().RunAsync("dream", DreamAgentLoop.Prompt(DreamAgentLoop.DeductionAgent), unknown.Context, [],
                new InputBudget(100_000), CancellationToken.None));
        unknown.Chat.Requests.ShouldBeEmpty();
    }

    /// <summary>Answers its first call with a tool call whose arguments did not parse, then defers to <paramref name="then"/>.</summary>
    private sealed class MalformedFirstCallClient(IChatClient then) : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("bad-call", DreamLoopKit.Echo) { Exception = new JsonException("cut short") }])))
                : then.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Defers to <paramref name="then"/> and marks each response with the finish reason <paramref name="finish"/> picks for
    /// the call's options, as a provider reports why it stopped.
    /// </summary>
    private sealed class FinishReasonClient(IChatClient then, Func<ChatOptions?, ChatFinishReason?> finish) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await then.GetResponseAsync(messages, options, cancellationToken);
            response.FinishReason = finish(options);
            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Defers to <paramref name="then"/> while tools are offered; a call offering none gets text beside a tool call.
    /// </summary>
    private sealed class ToolCallWithoutToolsClient(IChatClient then) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            options?.Tools is { Count: > 0 }
                ? then.GetResponseAsync(messages, options, cancellationToken)
                : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new TextContent("one more look"), new FunctionCallContent("late-call", DreamLoopKit.Echo)])));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// A <see cref="DreamAgentLoop"/> over scripted chat (or <see cref="Model"/>), in which bob dreams about alice in workspace W
/// with one tool, <see cref="Echo"/>, that answers <c>found {query}</c>.
/// </summary>
internal sealed class DreamLoopKit : IDisposable
{
    public const string Echo = DreamToolNames.SearchMessages;

    private NachosChatClients? _clients;

    public ScriptedChatClient Chat { get; } = new();

    /// <summary>Answers instead of <see cref="Chat"/> when set before the first run.</summary>
    public IChatClient? Model { get; set; }

    public TiktokenTokenCounter Counter { get; } = new();

    /// <summary>Counts for the loop instead of <see cref="Counter"/> when set before the first run.</summary>
    public ITokenCounter? LoopCounter { get; set; }

    public DreamOptions Options { get; } = new();

    public List<string> Echoed { get; } = [];

    public DreamAgentContext Context { get; } = new(
        new DreamRequest(MemoryFixture.W, DreamType.Omni, "bob", "alice", false, null, DreamTrigger.Idle), null,
        VisibilityPolicy.Unrestricted);

    public DreamAgentLoop CreateLoop()
    {
        _clients ??= new NachosChatClients(
            new LlmOptions { Profiles = { [LlmOptions.DefaultProfileName] = new ModelProfile() } }, _ => Model ?? Chat,
            NullLogger.Instance);
        return new DreamAgentLoop(_clients, LoopCounter ?? Counter, Microsoft.Extensions.Options.Options.Create(Options));
    }

    public AIFunction EchoTool() => new TestFunction(Echo, arguments =>
    {
        var query = ((JsonElement)arguments["query"]!).GetString()!;
        Echoed.Add(query);
        return $"found {query}";
    });

    public Task<string> RunAsync(
        string agent = DreamAgentLoop.DeductionAgent,
        IReadOnlyList<AIFunction>? tools = null,
        InputBudget? budget = null,
        CancellationToken ct = default) =>
        CreateLoop().RunAsync(agent, DreamAgentLoop.Prompt(agent), Context, tools ?? [EchoTool()],
            budget ?? new InputBudget(Options.MaxInputTokens), ct);

    /// <summary>
    /// What a run charges before its first call with <see cref="EchoTool"/> offered: the prompt, the context and the
    /// declarations. A budget a few tokens above it fits no round, so the run reaches the answer without tools.
    /// </summary>
    public static async Task<int> FixedTokensAsync()
    {
        using var probe = new DreamLoopKit();
        probe.Chat.EnqueueText("done");
        await probe.RunAsync();
        var fixedPart = probe.Chat.Requests[0];
        return ModelInputRendering.Count(probe.Counter, fixedPart.Messages, fixedPart.Options!.Tools);
    }

    public void Dispose() => _clients?.Dispose();
}

/// <summary>A tool whose result is the text <paramref name="invoke"/> returns; its exceptions propagate unchanged.</summary>
internal sealed class TestFunction(string name, Func<AIFunctionArguments, string> invoke) : AIFunction
{
    private static readonly JsonElement Schema =
        JsonElement.Parse("""{"type":"object","properties":{"query":{"type":"string"}},"additionalProperties":false}""");

    public override string Name => name;

    public override string Description => $"The {name} test tool.";

    public override JsonElement JsonSchema => Schema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        ValueTask.FromResult<object?>(invoke(arguments));
}
