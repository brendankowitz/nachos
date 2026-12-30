using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using Nachos.Core.Validation;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>The model-input budget (D22; Review Focus 2 and 8), measured with the service's own measure.</summary>
public sealed class DialecticBudgetTests
{
    private static readonly JsonObject Tea = new() { ["q"] = "tea" };
    // Over today's token limit (one token a character here) and within the character limit, so it is counted.
    private static readonly string StoredInstruction = new('i', 15_000);

    [Fact]
    public void EmptyResult_IsTheRenderedEmptyWrapper()
    {
        // Rendered as BoundDialecticTool renders every result: the two row lists, compact, model-text encoder.
        var rendered = new JsonObject { ["conclusions"] = new JsonArray(), ["messages"] = new JsonArray() }
            .ToJsonString(DialecticPrompts.ModelText);

        BoundDialecticTool.EmptyResult.ShouldBe(rendered);
    }

    [Fact]
    public async Task OversizedPrefetch_Bounded()
    {
        var counter = new CharTokenCounter();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var oldest = await f.Memory.AddAsync("likes tea");
        var large = await f.Memory.AddAsync(new string('z', 65_535));
        var newest = await f.Memory.AddAsync("lives in Paris");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("answer");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("answer");
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(2);
        foreach (var request in requests)
        {
            DialecticPrompts.Measure(counter, request).ShouldBeLessThanOrEqualTo(f.Nachos.Dialectic.MaxInputTokens);
            request.Messages.ShouldAllBe(message => !message.Text.Contains("zzzz"));
        }

        DialecticFixture.Ids(DialecticFixture.Document(requests[0])["explicit_conclusions"])
            .ShouldBe([newest.PublicId, oldest.PublicId]);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldNotContain(large.PublicId);
    }

    [Fact]
    public async Task Evidence_ExcludesUnsuppliedRows()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var large = await f.Memory.AddAsync(new string('z', 65_535));
        var small = await f.Memory.AddAsync("likes tea");
        // Within the card's own limits, so it is the budget that leaves it out.
        await f.SetCardAsync([.. Enumerable.Repeat(new string('c', 1_000), 20)]);
        var messages = Enumerable.Range(0, 40).Select(i => ToolKit.Message($"m{i}", new string('m', 100))).ToList();
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], messages)));
        // The row fills well under half of what remains after the fixed part; then less than one result's cap is left.
        var fixedTokens = prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools, PadFixedPart(f));
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + 2 * DialecticPrompts.RowTokens(counter, small) + 2_000;
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("answer");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("answer");
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(2);
        requests.ShouldAllBe(request => DialecticFixture.Document(request)["peer_card"] == null);
        var sent = DialecticPrompts.ResultIds(requests[^1].Messages.Single(m => m.Role == ChatRole.Tool), "messages");
        sent.Length.ShouldBeGreaterThan(0);
        sent.Length.ShouldBeLessThan(messages.Count);
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe(sent);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([small.PublicId]);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldNotContain(large.PublicId);
    }

    [Fact]
    public async Task BudgetExhaustion_EndsLoop()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter).SeedAsync();
        var next = 0;
        var tool = new StubTool(DialecticToolNames.SearchMessages, (_, _) =>
            new ToolResult([], [.. Enumerable.Range(0, 3).Select(_ => ToolKit.Message($"m{next++}", new string('m', 1_000)))]));
        f.Tools.Add(tool);
        f.Nachos.Dialectic.MaxInputTokens =
            prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "max", null), f.Tools) + 7_000;
        f.Chat.CallWhileToolsOffered(DialecticToolNames.SearchMessages, Tea, "final");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "max"));

        answer.Content.ShouldBe("final");
        var requests = f.Chat.Requests;
        var synthesis = requests[^1];
        synthesis.Options!.Tools.ShouldBeNull();
        DialecticFixture.PromptOf(synthesis).ShouldBe("dialectic-synthesis@1");
        var rounds = requests.Count - 1;
        rounds.ShouldBeLessThan(10);
        tool.Received.Count.ShouldBe(rounds);
        // The loop ends right after the first round whose rows the budget cut.
        var rows = synthesis.Messages.Where(m => m.Role == ChatRole.Tool)
            .Select(m => DialecticPrompts.ResultIds(m, "messages").Length).ToList();
        rows.Count.ShouldBe(rounds);
        rows.Take(rounds - 1).ShouldAllBe(count => count == 3);
        rows[^1].ShouldBeLessThan(3);
        requests.ShouldAllBe(request => DialecticPrompts.Measure(counter, request) <= f.Nachos.Dialectic.MaxInputTokens);
    }

    [Theory]
    [InlineData("reserve")]
    [InlineData("argument_error")]
    public async Task RoundNotFitting_DroppedWhole(string overflow)
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var row = await f.Memory.AddAsync("likes tea");
        // A small, known first result; the second call's argument error is long.
        MessageRecord[] firstRows = [ToolKit.Message("m0", "likes tea"), ToolKit.Message("m1", "drinks tea")];
        var errorMessage = new string('e', 500);
        var search = new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], firstRows));
        var grep = new StubTool(DialecticToolNames.GrepMessages, (_, _) => throw new ToolArgumentException(errorMessage));
        f.Tools.AddRange([search, grep]);
        // Long arguments make the round's reserve larger than the prefetched row, so the row still fits its share.
        var arguments = new JsonObject { ["q"] = new string('a', 300) };
        var reserve = DialecticPrompts.Measure(counter,
            DialecticPrompts.Round([(DialecticToolNames.SearchMessages, arguments), (DialecticToolNames.GrepMessages, arguments)],
                BoundDialecticTool.NotRunResult));
        // Each call is reserved at its "not run" text; running a call replaces it with its actual result.
        var held = counter.Count(BoundDialecticTool.NotRunResult);
        var firstGrowth = counter.Count(new JsonObject
        {
            ["conclusions"] = new JsonArray(),
            ["messages"] = new JsonArray([.. firstRows.Select(JsonNode (m) => ToolProjection.Message(m))]),
        }.ToJsonString(DialecticPrompts.ModelText)) - held;
        var errorGrowth = counter.Count(BoundDialecticTool.ErrorResult(errorMessage)) - held;
        // Above the reserve: room for every row of the first result, and one token less than the error then needs.
        var spare = firstGrowth + errorGrowth - 1;
        firstGrowth.ShouldBeGreaterThan(0);
        firstGrowth.ShouldBeLessThanOrEqualTo(spare);
        (firstGrowth + errorGrowth).ShouldBeGreaterThan(spare);
        var remaining = overflow == "reserve" ? reserve - 1 : reserve + spare;
        var rowTokens = DialecticPrompts.RowTokens(counter, row);
        rowTokens.ShouldBeLessThanOrEqualTo(remaining);
        f.Nachos.Dialectic.MaxInputTokens =
            prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools, PadFixedPart(f))
            + rowTokens + remaining;
        f.Chat.EnqueueToolCalls((DialecticToolNames.SearchMessages, arguments), (DialecticToolNames.GrepMessages, arguments))
            .EnqueueText("final");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("final");
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(2);
        var synthesis = requests[^1];
        synthesis.Options!.Tools.ShouldBeNull();
        synthesis.Messages.SelectMany(m => m.Contents).ShouldAllBe(c => c is TextContent);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([row.PublicId]);
        answer.Evidence.Messages.ShouldBeEmpty();
        if (overflow == "reserve")
        {
            search.Received.ShouldBeEmpty();
            grep.Received.ShouldBeEmpty();
            answer.Evidence.ToolCalls.ShouldBeEmpty();
        }
        else
        {
            search.Received.ShouldHaveSingleItem();
            grep.Received.ShouldHaveSingleItem();
            answer.Evidence.ToolCalls.ShouldHaveSingleItem().ToolName.ShouldBe(DialecticToolNames.SearchMessages);
        }
    }

    [Fact]
    public async Task DroppedRound_NoPrefetch_ToolCallsInCallOrder_ContentNull()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        MessageRecord[] searchRows = [ToolKit.Message("m0", "likes tea")];
        MessageRecord[] rangeRows = [ToolKit.Message("m1", "drinks tea")];
        var errorMessage = new string('e', 500);
        var search = new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], searchRows));
        var range = new StubTool(DialecticToolNames.GetMessagesByDateRange, (_, _) => new ToolResult([], rangeRows));
        var grep = new StubTool(DialecticToolNames.GrepMessages, (_, _) => throw new ToolArgumentException(errorMessage));
        f.Tools.AddRange([search, range, grep]);
        var arguments = new JsonObject { ["q"] = new string('a', 300) };
        (string, JsonObject)[] calls =
        [
            (DialecticToolNames.SearchMessages, arguments),
            (DialecticToolNames.GetMessagesByDateRange, arguments),
            (DialecticToolNames.GrepMessages, arguments),
        ];
        var reserve = DialecticPrompts.Measure(counter, DialecticPrompts.Round(calls, BoundDialecticTool.NotRunResult));
        var held = counter.Count(BoundDialecticTool.NotRunResult);
        int Growth(MessageRecord[] rows) => counter.Count(new JsonObject
        {
            ["conclusions"] = new JsonArray(),
            ["messages"] = new JsonArray([.. rows.Select(JsonNode (m) => ToolProjection.Message(m))]),
        }.ToJsonString(DialecticPrompts.ModelText)) - held;
        var errorGrowth = counter.Count(BoundDialecticTool.ErrorResult(errorMessage)) - held;
        // Both successful calls return every row; the third call's argument error is one token over what is left.
        f.Nachos.Dialectic.MaxInputTokens =
            prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools, PadFixedPart(f))
            + reserve + Growth(searchRows) + Growth(rangeRows) + errorGrowth - 1;
        f.Chat.EnqueueToolCalls(calls);

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBeNull();
        f.Chat.Requests.ShouldHaveSingleItem();
        search.Received.ShouldHaveSingleItem();
        range.Received.ShouldHaveSingleItem();
        grep.Received.ShouldHaveSingleItem();
        answer.Evidence.ToolCalls.Select(c => c.ToolName)
            .ShouldBe([DialecticToolNames.SearchMessages, DialecticToolNames.GetMessagesByDateRange]);
        answer.Evidence.Messages.ShouldBeEmpty();
        answer.Evidence.Conclusions.ShouldBeEmpty();
    }

    [Fact]
    public async Task RoundFitsAsJsonNotAsMessages_DroppedWhole()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var row = await f.Memory.AddAsync("likes tea");
        var search = new StubTool(DialecticToolNames.SearchMessages);
        var grep = new StubTool(DialecticToolNames.GrepMessages);
        f.Tools.AddRange([search, grep]);
        var arguments = new JsonObject { ["q"] = new string('a', 300) };
        (string, JsonObject)[] calls = [(DialecticToolNames.SearchMessages, arguments), (DialecticToolNames.GrepMessages, arguments)];
        var round = DialecticPrompts.Round(calls, BoundDialecticTool.NotRunResult);
        var jsonAlone = DialecticPrompts.Measure(counter, [round[0]]) + 2 * counter.Count(BoundDialecticTool.NotRunResult);
        var asMessages = DialecticPrompts.Measure(counter, round);
        var remaining = asMessages - 1;
        jsonAlone.ShouldBeLessThanOrEqualTo(remaining);
        var rowTokens = DialecticPrompts.RowTokens(counter, row);
        rowTokens.ShouldBeLessThanOrEqualTo(remaining);
        f.Nachos.Dialectic.MaxInputTokens =
            prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools, PadFixedPart(f))
            + rowTokens + remaining;
        f.Chat.EnqueueToolCalls(calls).EnqueueText("final");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("final");
        search.Received.ShouldBeEmpty();
        grep.Received.ShouldBeEmpty();
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(2);
        requests[^1].Messages.SelectMany(m => m.Contents).ShouldAllBe(c => c is TextContent);
        answer.Evidence.ToolCalls.ShouldBeEmpty();
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([row.PublicId]);
    }

    [Fact]
    public async Task CardOverShare_Dropped_NotRead()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter).SeedAsync();
        var card = new string('c', 20_000);
        await f.SetCardAsync(card);
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        var share = (f.Nachos.Dialectic.MaxInputTokens
                     - prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools)) / 2;
        card.Length.ShouldBeGreaterThan(share);
        f.Chat.EnqueueText("from what I know");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBeNull();
        var request = f.Chat.Requests.ShouldHaveSingleItem();
        request.Options!.Tools.ShouldNotBeNull();
        DialecticFixture.Document(request)["peer_card"].ShouldBeNull();
    }

    [Theory]
    [InlineData("query")]
    [InlineData("response_format")]
    public async Task FixedPartTooLarge_422_NoModelCall(string field)
    {
        using var f = await new DialecticFixture(new CharTokenCounter()).SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Nachos.Dialectic.MaxInputTokens = 10_000;
        var ask = field == "query"
            ? DialecticFixture.Ask(query: new string('q', 10_000))
            : DialecticFixture.Ask(responseFormat: DialecticPrompts.SchemaWithDescription(9_000));

        var error = await Should.ThrowAsync<RequestValidationException>(() => f.AnswerAsync(ask));

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(["body", field]);
        f.Chat.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullRequestReserve_MaxInstructions_AtComputedFloor_ContentNull(bool withSession)
    {
        var counter = new RecordingCharCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter).SeedAsync();
        var floor = AtComputedFloor(f, counter, prompts, out var level, out var instructions);
        var sessionId = withSession ? "S1" : null;
        var offered = DialecticPrompts.Offered(f.Tools, level);
        int FixedPart(string query) =>
            prompts.Fixed(counter, DialecticPrompts.Document(query, level, sessionId), offered, instructions);
        var query = new string('q', floor - FixedPart(string.Empty));
        FixedPart(query).ShouldBe(floor);
        if (withSession)
        {
            // A floor that ignored the session envelope would not admit this request.
            FixedPart(query).ShouldBeGreaterThan(
                prompts.Fixed(counter, DialecticPrompts.Document(string.Empty, string.Empty, string.Empty, level, null), offered)
                + 2 * f.Nachos.Deriver.MaxCustomInstructionsTokens + 1_000);
        }

        f.Chat.EnqueueText("memory does not say");
        var countedBefore = counter.Counted.Length;

        var answer = await f.AnswerAsync(DialecticFixture.Ask(query: query, level: level, sessionId: sessionId));

        // Taken before this test recounts anything: what the service itself counted for the request.
        var counted = counter.Counted[countedBefore..];
        answer.Content.ShouldBeNull();
        // The fixed part is charged with the system prompt and each instruction as separate inputs, as they are sent.
        RecordingCharCounter.ContainsRun(counted,
        [
            ChatRole.System.Value, prompts.System, .. instructions,
            ChatRole.User.Value, DialecticPrompts.Document(query, level, sessionId),
            ChatRole.User.Value, prompts.Synthesis,
        ]).ShouldBeTrue();
        var request = f.Chat.Requests.ShouldHaveSingleItem();
        DialecticFixture.ToolNames(request).ShouldBe(offered.Select(t => t.Name));
        DialecticFixture.PromptOf(request).ShouldBe("dialectic@1");
        request.Messages.Count.ShouldBe(2);
        // The system prompt and each instruction are sent as their own parts, as the fixed part charged them.
        request.Messages[0].Role.ShouldBe(ChatRole.System);
        request.Messages[0].Contents.Select(c => c.ShouldBeOfType<TextContent>().Text).ShouldBe([prompts.System, .. instructions]);
        request.Messages[1].Contents.ShouldHaveSingleItem().ShouldBeOfType<TextContent>()
            .Text.ShouldBe(DialecticPrompts.Document(query, level, sessionId));
        // The request sent, with the synthesis instruction it reserved, is the fixed part: exactly the floor.
        ModelInputRendering.Count(counter,
            [.. request.Messages, new ChatMessage(ChatRole.User, prompts.Synthesis)], request.Options!.Tools).ShouldBe(floor);

        // One more letter is one token over: the fixed part no longer fits, before any model call.
        var over = await Should.ThrowAsync<RequestValidationException>(() =>
            f.AnswerAsync(DialecticFixture.Ask(query: query + "q", level: level, sessionId: sessionId)));
        over.Errors.ShouldHaveSingleItem().Loc.ShouldBe(["body", "query"]);
        f.Chat.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AtComputedFloor_AdmittedMemory_ReachesSynthesis()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter).SeedAsync();
        var row = await f.Memory.AddAsync("likes tea");
        var floor = AtComputedFloor(f, counter, prompts, out var level, out var instructions);
        var offered = DialecticPrompts.Offered(f.Tools, level);
        var rowTokens = DialecticPrompts.RowTokens(counter, row);
        // What remains after the fixed part is twice the row, so the row fills the prefetch share exactly.
        var padding = floor - 2 * rowTokens
                      - prompts.Fixed(counter, DialecticPrompts.Document(string.Empty, level, null), offered, instructions);
        padding.ShouldBeGreaterThan(0);
        var query = new string('q', padding);
        f.Chat.CallWhileToolsOffered(DialecticToolNames.SearchMessages, Tea, "synthesized");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(query: query, level: level));

        answer.Content.ShouldBe("synthesized");
        var requests = f.Chat.Requests;
        // The loop ran: every call before the synthesis offered the floor level's declarations.
        requests.Count.ShouldBeGreaterThan(1);
        foreach (var loopCall in requests.Take(requests.Count - 1))
        {
            DialecticFixture.ToolNames(loopCall).ShouldBe(offered.Select(t => t.Name));
            DialecticFixture.PromptOf(loopCall).ShouldBe("dialectic@1");
        }

        requests[^1].Options!.Tools.ShouldBeNull();
        DialecticFixture.PromptOf(requests[^1]).ShouldBe("dialectic-synthesis@1");
        requests.ShouldAllBe(request => DialecticPrompts.Measure(counter, request) <= floor);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([row.PublicId]);
    }

    [Fact]
    public async Task StoredInstructionOverLimit_500_Logged_NoModelCall()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter).SeedAsync();
        await StoreOversizedInstructionAsync(f);
        var limit = f.Nachos.Deriver.MaxCustomInstructionsTokens;
        var document = DialecticPrompts.Document("drink?", "low", null);
        prompts.Fixed(counter, document, [], new string('i', limit)).ShouldBeLessThanOrEqualTo(f.Nachos.Dialectic.MaxInputTokens);
        prompts.Fixed(counter, document, [], StoredInstruction).ShouldBeGreaterThan(f.Nachos.Dialectic.MaxInputTokens);

        await Should.ThrowAsync<InvalidOperationException>(() => f.AnswerAsync(DialecticFixture.Ask(query: "drink?")));

        f.Chat.Requests.ShouldBeEmpty();
        var logged = f.Memory.Logs.At(LogLevel.Error).ShouldHaveSingleItem();
        logged.ShouldContain("custom_instructions");
        logged.ShouldContain("workspace");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterTheBudgetCutsAResult_NoFurtherCallOfTheRoundRuns(bool streaming)
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var messages = Enumerable.Range(0, 40).Select(i => ToolKit.Message($"m{i}", new string('m', 100))).ToList();
        var search = new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], messages));
        f.Tools.Add(search);
        var fixedTokens = prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools, PadFixedPart(f));
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + 2_500;
        f.Chat.EnqueueToolCalls([.. Enumerable.Repeat((DialecticToolNames.SearchMessages, Tea), 3)]).EnqueueText("answer");

        if (streaming)
        {
            await f.StreamAsync();
        }
        else
        {
            await f.AnswerAsync();
        }

        search.Received.ShouldHaveSingleItem();
        // Not an empty result, which the model could read as "nothing is stored".
        var results = f.Chat.Requests[^1].Messages.Single(m => m.Role == ChatRole.Tool)
            .Contents.OfType<FunctionResultContent>().Select(r => (string)r.Result!).ToList();
        results.Count.ShouldBe(3);
        results.Skip(1).ShouldAllBe(r => r == """{"error":"this call was not run: the input budget is used up"}""");
    }

    /// <summary>Every call of a round is reserved at its "not run" text, the longer of the two it can be answered with unrun.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 0)]
    public async Task RoundReservesEveryCallAtTheNotRunText(int slack, int executed)
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        // A prefetched row, so that there is evidence to synthesize from whether or not the round is admitted.
        var row = await f.Memory.AddAsync("likes tea");
        var messages = Enumerable.Range(0, 40).Select(i => ToolKit.Message($"m{i}", new string('m', 100))).ToList();
        var search = new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], messages));
        f.Tools.Add(search);
        var fixedTokens = prompts.Fixed(counter, DialecticPrompts.Document(DialecticFixture.Query, "low", null), f.Tools, PadFixedPart(f))
            + DialecticPrompts.RowTokens(counter, row);
        (string, JsonObject)[] calls = [.. Enumerable.Repeat((DialecticToolNames.SearchMessages, Tea), 3)];
        var reserve = DialecticPrompts.Measure(counter, DialecticPrompts.Round(calls, BoundDialecticTool.NotRunResult));
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + reserve + slack;
        f.Chat.EnqueueToolCalls(calls).EnqueueText("answer");

        await f.AnswerAsync();

        search.Received.Count.ShouldBe(executed);
        f.Chat.Requests.ShouldAllBe(request => DialecticPrompts.Measure(counter, request) <= f.Nachos.Dialectic.MaxInputTokens);
        f.Chat.Requests[^1].Messages.Count(m => m.Role == ChatRole.Tool).ShouldBe(executed);
    }

    /// <summary>
    /// The round's last check, on the whole round as it will be sent: it holds even when a result counts for more than
    /// the running charges took for it.
    /// </summary>
    [Fact]
    public async Task RoundOverItsStartingBalanceAtTheEnd_IsDropped()
    {
        var counter = new GrowingCounter("canary-row");
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var row = await f.Memory.AddAsync("likes tea");
        var search = new StubTool(DialecticToolNames.SearchMessages,
            (_, _) => new ToolResult([], [ToolKit.Message("m0", "canary-row")]));
        f.Tools.Add(search);
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("answer");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("answer");
        search.Received.ShouldHaveSingleItem();
        f.Chat.Requests[^1].Messages.ShouldNotContain(m => m.Role == ChatRole.Tool);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([row.PublicId]);
        answer.Evidence.Messages.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldHaveSingleItem();
    }

    /// <summary>Counts a text holding <paramref name="marker"/> once as its length, and as far over any budget after that.</summary>
    private sealed class GrowingCounter(string marker) : ITokenCounter
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        public int Count(string text) =>
            !text.Contains(marker, StringComparison.Ordinal) || _seen.Add(text) ? text.Length : 1_000_000;
    }

    [Fact]
    public async Task StoredCardOverTheLimits_OnlyItsLeadingEntriesAreSentOrCounted()
    {
        var counter = new RecordingCharCounter();
        using var f = await new DialecticFixture(counter).SeedAsync();
        var oversized = new string('c', InputLimits.MaxPeerCardEntryCharacters + 1);
        await f.SetCardAsync("drinks tea", oversized, "likes rain");
        f.Chat.EnqueueText("answer");

        await f.AnswerAsync();

        var card = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem())["peer_card"].ShouldNotBeNull();
        card.AsArray().Select(entry => entry!.GetValue<string>()).ShouldBe(["drinks tea"]);
        counter.Counted.ShouldNotContain(text => text.Contains(oversized, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("custom_instructions")]
    [InlineData("dialectic")]
    public async Task StoredInstructionOverTheCharacterLimit_IsRefusedUncounted(string setting)
    {
        var counter = new RecordingCharCounter();
        using var f = await new DialecticFixture(counter).SeedAsync();
        // Within any token budget, so only the character limit can refuse it.
        var instruction = new string('i',
            f.Nachos.Deriver.MaxCustomInstructionsTokens * InputLimits.MaxInstructionCharactersPerToken + 1);
        f.Nachos.Dialectic.MaxInputTokens = 200_000;
        await f.Memory.Store.Workspaces.UpdateAsync(MemoryFixture.W, null, setting == "dialectic"
            ? new JsonObject { ["dialectic"] = new JsonObject { ["custom_instructions"] = instruction } }
            : new JsonObject { ["custom_instructions"] = instruction }, CancellationToken.None);

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => f.AnswerAsync());

        thrown.Message.ShouldContain("Nachos:Deriver:MaxCustomInstructionsTokens");
        f.Chat.Requests.ShouldBeEmpty();
        counter.Counted.ShouldNotContain(text => text.Contains(instruction, StringComparison.Ordinal));
        var logged = f.Memory.Logs.At(LogLevel.Error).ShouldHaveSingleItem();
        logged.ShouldContain("custom_instructions");
        logged.ShouldContain("workspace");
    }

    [Theory]
    [InlineData("query")]
    [InlineData("response_format")]
    public async Task StoredInstructionOverLimit_OversizedQueryOrSchema_422(string field)
    {
        using var f = await new DialecticFixture(new CharTokenCounter()).SeedAsync();
        await StoreOversizedInstructionAsync(f);
        var ask = field == "query"
            ? DialecticFixture.Ask(query: new string('q', 10_000))
            : DialecticFixture.Ask(query: "drink?", responseFormat: DialecticPrompts.SchemaWithDescription(9_000));

        var error = await Should.ThrowAsync<RequestValidationException>(() => f.AnswerAsync(ask));

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(["body", field]);
        f.Chat.Requests.ShouldBeEmpty();
        f.Memory.Logs.At(LogLevel.Error).ShouldBeEmpty();
    }

    [Fact]
    public async Task DocumentCountedWhole_WithinBudget()
    {
        var counter = new DocumentWeightingCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var oldest = await f.Memory.AddAsync("likes tea");
        var middle = await f.Memory.AddAsync("lives in Paris");
        var newest = await f.Memory.AddAsync("has a cat");
        // Each row fits by its own count and together they fill the prefetch share exactly; the whole document, which
        // this counter weighs double, exceeds the share until the last-admitted rows are removed.
        var rows = new[] { oldest, middle, newest }.Sum(row => DialecticPrompts.RowTokens(counter, row));
        var emptyDocument = DialecticPrompts.Document(DialecticFixture.Query, "low", null);
        var trimmedDocument = DocumentWith(emptyDocument, newest);
        // After the recount the tools keep what remains past the fixed part and the trimmed document's rendered share.
        var balance = 2 * rows - (counter.Count(trimmedDocument) - counter.Count(emptyDocument));
        var (tool, message) = ToolRoundSpending(counter, balance);
        f.Tools.Add(tool);
        var fixedTokens = prompts.Fixed(counter, emptyDocument, f.Tools, PadFixedPart(f));
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + 2 * rows;
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("answer");

        var answer = await f.AnswerAsync();

        var requests = f.Chat.Requests;
        var limit = f.Nachos.Dialectic.MaxInputTokens;
        var share = (limit - fixedTokens) / 2;
        share.ShouldBe(rows);
        DialecticPrompts.RenderedShare(counter, requests[0], emptyDocument).ShouldBeLessThanOrEqualTo(share);
        requests[0].Messages.First(m => m.Role == ChatRole.User).Text.ShouldBe(trimmedDocument);
        DialecticFixture.Ids(DialecticFixture.Document(requests[0])["explicit_conclusions"]).ShouldBe([newest.PublicId]);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([newest.PublicId]);
        ShouldAdmitRoundSpendingBalance(counter, limit, requests, answer, tool, message, balance);
    }

    [Fact]
    public async Task RenderedShareOverHalf_TrimsHigherLevelThenExplicitFromTheEnd_KeepsCard()
    {
        var counter = new DocumentWeightingCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var older = await f.Memory.AddAsync(new string('o', 800));
        var newer = await f.Memory.AddAsync(new string('n', 800));
        var deduced = await f.Memory.AddAsync(new string('h', 800), level: ConclusionLevel.Deductive);
        var card = new string('c', 300);
        await f.SetCardAsync(card);
        // Every entry fits the share by its own count, so the provisional pass admits all four; this counter weighs the
        // assembled document double, so its rendered share stays over half of what remains until the higher-level row
        // and then the worse-ranked explicit row are removed; the card and the best explicit row then fit.
        var entries = counter.Count(DialecticPrompts.CardJson(card))
                      + DialecticPrompts.RowTokens(counter, older) + DialecticPrompts.RowTokens(counter, newer)
                      + DialecticPrompts.RowTokens(counter, deduced, includeSourceIds: true);
        var emptyDocument = DialecticPrompts.Document(DialecticFixture.Query, "low", null);
        var trimmedDocument = DocumentWith(emptyDocument, newer, card);
        var balance = 2 * entries - (counter.Count(trimmedDocument) - counter.Count(emptyDocument));
        var (tool, message) = ToolRoundSpending(counter, balance);
        f.Tools.Add(tool);
        var fixedTokens = prompts.Fixed(counter, emptyDocument, f.Tools, PadFixedPart(f));
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + 2 * entries;
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("answer");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("answer");
        var requests = f.Chat.Requests;
        var limit = f.Nachos.Dialectic.MaxInputTokens;
        var share = (limit - fixedTokens) / 2;
        DialecticPrompts.RenderedShare(counter, requests[0], emptyDocument).ShouldBeLessThanOrEqualTo(share);
        requests[0].Messages.First(m => m.Role == ChatRole.User).Text.ShouldBe(trimmedDocument);
        var document = DialecticFixture.Document(requests[0]);
        document["peer_card"]!.AsArray().Select(e => e!.GetValue<string>()).ShouldBe([card]);
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([newer.PublicId]);
        document["higher_level_conclusions"]!.AsArray().ShouldBeEmpty();
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([newer.PublicId]);
        ShouldAdmitRoundSpendingBalance(counter, limit, requests, answer, tool, message, balance);
    }

    /// <summary>
    /// <paramref name="emptyDocument"/> as the service renders it holding <paramref name="explicitRow"/> (without premises)
    /// and, when given, the one-entry <paramref name="card"/>.
    /// </summary>
    private static string DocumentWith(string emptyDocument, ConclusionRecord explicitRow, string? card = null)
    {
        var document = JsonNode.Parse(emptyDocument)!.AsObject();
        document["explicit_conclusions"] =
            new JsonArray(ToolProjection.Conclusion(new ProjectedConclusion(explicitRow, []), includeSourceIds: false));
        if (card is not null)
        {
            document["peer_card"] = new JsonArray(JsonValue.Create(card));
        }

        return document.ToJsonString(DialecticPrompts.ModelText);
    }

    /// <summary>
    /// A <c>search_messages</c> double returning one row, padded so that the round a fresh scripted client sends for one
    /// call with <see cref="Tea"/>, answered with that row, counts exactly <paramref name="balance"/> tokens.
    /// </summary>
    private static (StubTool Tool, MessageRecord Row) ToolRoundSpending(ITokenCounter counter, int balance)
    {
        static MessageRecord Row(int length) => ToolKit.Message("m0", new string('m', length));
        int RoundTokens(MessageRecord row) => DialecticPrompts.Measure(counter,
            DialecticPrompts.Round([(DialecticToolNames.SearchMessages, Tea)], ResultText(row)));
        var padding = balance - RoundTokens(Row(0));
        padding.ShouldBeGreaterThan(0);
        var row = Row(padding);
        RoundTokens(row).ShouldBe(balance);
        return (new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], [row])), row);
    }

    /// <summary>
    /// The one round, sized to the balance the recount left, was admitted whole with its row; it spent that balance to
    /// zero, so the loop ended and the next call was the synthesis, carrying the round.
    /// </summary>
    private static void ShouldAdmitRoundSpendingBalance(
        ITokenCounter counter,
        int limit,
        IReadOnlyList<ChatRequest> requests,
        DialecticAnswer answer,
        StubTool tool,
        MessageRecord row,
        int balance)
    {
        requests.Count.ShouldBe(2);
        requests.ShouldAllBe(request => DialecticPrompts.Measure(counter, request) <= limit);
        DialecticFixture.ToolNames(requests[0]).ShouldBe([DialecticToolNames.SearchMessages]);
        tool.Received.ShouldHaveSingleItem();
        var synthesis = requests[^1];
        synthesis.Options!.Tools.ShouldBeNull();
        DialecticFixture.PromptOf(synthesis).ShouldBe("dialectic-synthesis@1");
        var reply = synthesis.Messages.Single(m => m.Role == ChatRole.Assistant);
        var toolMessage = synthesis.Messages.Single(m => m.Role == ChatRole.Tool);
        DialecticPrompts.Measure(counter, [reply, toolMessage]).ShouldBe(balance);
        toolMessage.Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result.ShouldBe(ResultText(row));
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe([row.PublicId]);
    }

    private static string ResultText(MessageRecord row) => new JsonObject
    {
        ["conclusions"] = new JsonArray(),
        ["messages"] = new JsonArray(ToolProjection.Message(row)),
    }.ToJsonString(DialecticPrompts.ModelText);

    /// <summary>
    /// Pads the fixed part with a 6,000-token deployment instruction, so a budget only a few hundred tokens above the
    /// fixed part is still a valid <c>MaxInputTokens</c> (at least 10,000).
    /// </summary>
    private static string PadFixedPart(DialecticFixture f)
    {
        f.Nachos.Deriver.MaxCustomInstructionsTokens = 6_000;
        f.Nachos.CustomInstructions = new string('g', 6_000);
        return f.Nachos.CustomInstructions;
    }

    /// <summary>
    /// The floor fixture: the scripted prompts, the one registered tool double (whose declarations no session policy
    /// changes), both instructions at a 5,000-token limit and <c>MaxInputTokens</c> at the computed floor.
    /// </summary>
    /// <returns>The floor; <paramref name="level"/> is the level whose baseline sets it.</returns>
    private static int AtComputedFloor(
        DialecticFixture f, ITokenCounter counter, DialecticPrompts prompts, out string level, out string[] instructions)
    {
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Nachos.Deriver.MaxCustomInstructionsTokens = 5_000;
        f.Nachos.CustomInstructions = new string('g', 5_000);
        f.Nachos.Dialectic.CustomInstructions = new string('d', 5_000);
        instructions = [f.Nachos.CustomInstructions, f.Nachos.Dialectic.CustomInstructions];
        var floor = checked((int)DialecticService.MinimumInputTokens(counter, f.Tools, f.Nachos));
        f.Nachos.Dialectic.MaxInputTokens = floor;

        int Baseline(ReasoningLevel l) => prompts.Fixed(counter,
            DialecticPrompts.Document(string.Empty, string.Empty, string.Empty, ReasoningLevels.Name(l), string.Empty),
            DialecticPrompts.Offered(f.Tools, ReasoningLevels.Name(l)));
        var costliest = Enum.GetValues<ReasoningLevel>().MaxBy(Baseline);
        floor.ShouldBe(Baseline(costliest) + 2 * 5_000 + 1_000);
        level = ReasoningLevels.Name(costliest);
        return floor;
    }

    /// <summary>
    /// Stores a workspace instruction written under a larger limit than today's 2,000 tokens, at a budget the request
    /// fits only with that instruction counted at the limit.
    /// </summary>
    private static async Task StoreOversizedInstructionAsync(DialecticFixture f)
    {
        f.Nachos.Dialectic.MaxInputTokens = 10_000;
        await f.Memory.Store.Workspaces.UpdateAsync(MemoryFixture.W, null,
            new JsonObject { ["custom_instructions"] = StoredInstruction }, CancellationToken.None);
    }
}

/// <summary>One token per character, so a test can compute every count the service makes exactly.</summary>
internal sealed class CharTokenCounter : ITokenCounter
{
    public int Count(string text) => text.Length;
}

/// <summary>One token per character, recording every text it counts, in order.</summary>
internal sealed class RecordingCharCounter : ITokenCounter
{
    private readonly List<string> _counted = [];

    public string[] Counted => [.. _counted];

    public int Count(string text)
    {
        _counted.Add(text);
        return text.Length;
    }

    public static bool ContainsRun(string[] counted, string[] run) =>
        Enumerable.Range(0, Math.Max(0, counted.Length - run.Length + 1))
            .Any(start => Enumerable.Range(0, run.Length).All(i => counted[start + i] == run[i]));
}

/// <summary>One token per character, except that the input document weighs double.</summary>
internal sealed class DocumentWeightingCounter : ITokenCounter
{
    public int Count(string text) => text.StartsWith("{\"query\":", StringComparison.Ordinal) ? 2 * text.Length : text.Length;
}

/// <summary>
/// The dialectic's fixed prompts as one recorded request carries them, with the input document rendered independently,
/// so a test can compute the fixed part (budget item 1) of any request.
/// </summary>
internal sealed record DialecticPrompts(string System, string Synthesis)
{
    public static readonly JsonSerializerOptions ModelText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Records one request that goes straight to synthesis: the system prompt alone, then the synthesis instruction.</summary>
    public static async Task<DialecticPrompts> CaptureAsync()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueText("answer");
        await f.AnswerAsync();
        var request = f.Chat.Requests.ShouldHaveSingleItem();
        request.Options!.Tools.ShouldBeNull();
        request.Messages[0].Contents.ShouldHaveSingleItem();
        return new(request.Messages[0].Text, request.Messages[^1].Text);
    }

    /// <summary>The input document bob sends about alice, with no entry.</summary>
    public static string Document(string query, string level, string? session) => Document(query, "bob", "alice", level, session);

    public static string Document(string query, string observer, string observed, string level, string? session) =>
        new JsonObject
        {
            ["query"] = query,
            ["observer"] = observer,
            ["observed"] = observed,
            ["reasoning_level"] = level,
            ["explicit_conclusions"] = new JsonArray(),
            ["higher_level_conclusions"] = new JsonArray(),
            ["peer_card"] = null,
            ["session"] = session is null ? null : new JsonObject { ["id"] = session, ["messages"] = new JsonArray() },
        }.ToJsonString(ModelText);

    /// <summary>
    /// Budget item 1: the system message with <paramref name="instructions"/>, <paramref name="document"/>, the synthesis
    /// instruction without a schema, and <paramref name="tools"/>' declarations.
    /// </summary>
    public int Fixed(ITokenCounter counter, string document, IEnumerable<IDialecticTool> tools, params string[] instructions) =>
        ModelInputRendering.Count(counter,
        [
            new ChatMessage(ChatRole.System, [new TextContent(System), .. instructions.Select(i => new TextContent(i))]),
            new ChatMessage(ChatRole.User, document),
            new ChatMessage(ChatRole.User, Synthesis),
        ], null)
        + tools.Sum(t => ModelInputRendering.Declaration(t.Name, t.Description, t.ParametersSchema).Sum(counter.Count));

    /// <summary>The registered tools a level offers with its default tool names, as the service selects them.</summary>
    public static IReadOnlyList<IDialecticTool> Offered(IEnumerable<IDialecticTool> registered, string level)
    {
        var names = level == "minimal" ? DialecticToolNames.Minimal : DialecticToolNames.All;
        return [.. names.Select(name => registered.FirstOrDefault(t => t.Name == name)).OfType<IDialecticTool>()];
    }

    /// <summary>A prefetched row without premises as the document renders it: explicit, or higher-level with <paramref name="includeSourceIds"/>.</summary>
    public static int RowTokens(ITokenCounter counter, ConclusionRecord row, bool includeSourceIds = false) =>
        counter.Count(ToolProjection.Conclusion(new ProjectedConclusion(row, []), includeSourceIds).ToJsonString(ModelText));

    /// <summary>A peer card as the document renders it.</summary>
    public static string CardJson(params string[] entries) =>
        new JsonArray([.. entries.Select(e => JsonValue.Create(e))]).ToJsonString(ModelText);

    /// <summary>
    /// Budget item 2's rendered share: the request's input document counted as a message, less
    /// <paramref name="emptyDocument"/> (the same document with no entry) counted the same way.
    /// </summary>
    public static int RenderedShare(ITokenCounter counter, ChatRequest request, string emptyDocument) =>
        Measure(counter, [request.Messages.First(m => m.Role == ChatRole.User)])
        - Measure(counter, [new ChatMessage(ChatRole.User, emptyDocument)]);

    /// <summary>A recorded request as the service measures it: its messages and the tools it offers.</summary>
    public static int Measure(ITokenCounter counter, ChatRequest request) =>
        ModelInputRendering.Count(counter, request.Messages, request.Options?.Tools);

    public static int Measure(ITokenCounter counter, IEnumerable<ChatMessage> messages) =>
        ModelInputRendering.Count(counter, messages, null);

    /// <summary>
    /// The first round a fresh scripted client sends for <paramref name="calls"/> (call ids <c>call-1</c>, <c>call-2</c>,
    /// ...), answered with <paramref name="result"/> for every call.
    /// </summary>
    public static ChatMessage[] Round((string Name, JsonObject Arguments)[] calls, string result)
    {
        var contents = calls.Select((call, i) => new FunctionCallContent(
            $"call-{i + 1}", call.Name, JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments.ToJsonString())));
        return
        [
            new ChatMessage(ChatRole.Assistant, [.. contents]),
            new ChatMessage(ChatRole.Tool, [.. calls.Select((_, i) => new FunctionResultContent($"call-{i + 1}", result))]),
        ];
    }

    /// <summary>The ids of the rows under <paramref name="key"/> in every result of a tool message.</summary>
    public static string[] ResultIds(ChatMessage toolMessage, string key) =>
    [
        .. toolMessage.Contents.OfType<FunctionResultContent>()
            .SelectMany(result => JsonNode.Parse((string)result.Result!)![key]!.AsArray())
            .Select(row => row!["id"]!.GetValue<string>()),
    ];

    /// <summary>A valid schema whose description alone holds <paramref name="characters"/> characters.</summary>
    public static JsonObject SchemaWithDescription(int characters) => new()
    {
        ["type"] = "object",
        ["description"] = new string('s', characters),
        ["properties"] = new JsonObject { ["drink"] = new JsonObject { ["type"] = "string" } },
        ["required"] = new JsonArray("drink"),
    };
}
