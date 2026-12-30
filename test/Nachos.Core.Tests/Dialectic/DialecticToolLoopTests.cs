using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic.Tools;
using Nachos.Testing;
using OpenAI;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class DialecticToolLoopTests
{
    private static readonly JsonObject Tea = new() { ["q"] = "tea" };

    [Theory]
    [InlineData("minimal", 1)]
    [InlineData("low", 5)]
    [InlineData("medium", 2)]
    [InlineData("high", 4)]
    [InlineData("max", 10)]
    public async Task ToolLoop_StopsAtLevelCap(string level, int rounds)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var tool = new StubTool(DialecticToolNames.SearchMessages);
        f.Tools.Add(tool);
        f.Chat.CallWhileToolsOffered(DialecticToolNames.SearchMessages, Tea, "final answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: level));

        answer.Content.ShouldBe("final answer");
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(rounds + 1);
        foreach (var loop in requests.Take(rounds))
        {
            DialecticFixture.ToolNames(loop).ShouldBe([DialecticToolNames.SearchMessages]);
        }

        requests[^1].Options!.Tools.ShouldBeNull();
        tool.Received.Count.ShouldBe(rounds);
    }

    [Fact]
    public async Task Minimal_OffersOnlyTwoTools()
    {
        using var f = await new DialecticFixture().SeedAsync();
        f.Tools.AddRange([
            new StubTool(DialecticToolNames.SearchConclusions),
            new StubTool(DialecticToolNames.SearchMessages),
            new StubTool(DialecticToolNames.GrepMessages),
        ]);
        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(level: "minimal"));

        DialecticFixture.ToolNames(f.Chat.Requests.ShouldHaveSingleItem())
            .ShouldBe([DialecticToolNames.SearchConclusions, DialecticToolNames.SearchMessages]);
    }

    [Fact]
    public async Task AnswerBeforeCap_NoSynthesisCall()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("early answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "low"));

        answer.Content.ShouldBe("early answer");
        f.Chat.Requests.Count.ShouldBe(2);
        f.Chat.Requests.ShouldAllBe(r => r.Options!.Tools != null);
    }

    [Theory]
    [InlineData(false, null, 16)]
    [InlineData(true, null, 16)]
    [InlineData(false, 2, 2)]
    public async Task CallsOverTheRoundLimit_AreAnsweredWithAnErrorAndNotRun(bool streaming, int? configured, int limit)
    {
        using var f = await new DialecticFixture().SeedAsync();
        if (configured is int value)
        {
            f.Nachos.Dialectic.MaxToolCallsPerRound = value;
        }

        var search = new StubTool(DialecticToolNames.SearchMessages);
        f.Tools.Add(search);
        // Identical calls count like any others.
        var call = (DialecticToolNames.SearchMessages, new JsonObject { ["q"] = "tea" });
        f.Chat.EnqueueToolCalls([.. Enumerable.Repeat(call, 40)]).EnqueueText("done");

        if (streaming)
        {
            await f.StreamAsync(DialecticFixture.Ask(level: "medium"));
        }
        else
        {
            await f.AnswerAsync(DialecticFixture.Ask(level: "medium"));
        }

        search.Received.Count.ShouldBe(limit);
        var next = f.Chat.Requests[1].Messages;
        var results = next[^1].Contents.OfType<FunctionResultContent>().ToList();
        results.Select(r => r.CallId).ShouldBe(next[^2].Contents.OfType<FunctionCallContent>().Select(c => c.CallId));
        results.Count.ShouldBe(40);
        results.Take(limit).ShouldAllBe(r => (string)r.Result! == BoundDialecticTool.EmptyResult);
        results.Skip(limit).ShouldAllBe(r => (string)r.Result! == BoundDialecticTool.ErrorResult(
            $"at most {limit} tool calls run in one round; this call was not run"));
    }

    /// <summary>JSON can escape half a surrogate pair, which is no string; the model is told its arguments are invalid.</summary>
    [Theory]
    [InlineData("""{"q":"tea \ud83d"}""")]
    [InlineData("""{"q":["\udc00"]}""")]
    [InlineData("""{"q":{"\ud83d":1}}""")]
    [InlineData("""{"q":[{"a":"\ud83d"}]}""")]
    public async Task ArgumentsThatAreNoText_AreAnsweredAsInvalid(string arguments)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var search = new StubTool(DialecticToolNames.SearchMessages);
        f.Tools.Add(search);
        var call = new FunctionCallContent("call-1", DialecticToolNames.SearchMessages,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments));
        f.Chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))).EnqueueText("done");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "medium"));

        answer.Content.ShouldBe("done");
        search.Received.ShouldBeEmpty();
        var next = f.Chat.Requests[1].Messages;
        next[^1].Contents.ShouldHaveSingleItem().ShouldBeOfType<FunctionResultContent>().Result
            .ShouldBe(BoundDialecticTool.ErrorResult("the arguments are not valid JSON"));
        // The call goes back to the provider without what could not be written.
        next[^2].Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().Arguments.ShouldBeNull();
    }

    [Fact]
    public async Task EveryCallOfATurnAnswered()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var search = new StubTool(DialecticToolNames.SearchMessages);
        var grep = new StubTool(DialecticToolNames.GrepMessages);
        f.Tools.AddRange([search, grep]);
        f.Chat.EnqueueToolCalls(
                (DialecticToolNames.SearchMessages, new JsonObject { ["q"] = "a" }),
                (DialecticToolNames.GrepMessages, new JsonObject { ["q"] = "b" }))
            .EnqueueText("done");

        await f.AnswerAsync(DialecticFixture.Ask(level: "medium"));

        var next = f.Chat.Requests[1].Messages;
        var calls = next[^2].Contents.OfType<FunctionCallContent>().ToList();
        var results = next[^1].Contents.OfType<FunctionResultContent>().ToList();
        next[^2].Role.ShouldBe(ChatRole.Assistant);
        next[^1].Role.ShouldBe(ChatRole.Tool);
        calls.Select(c => c.Name).ShouldBe([DialecticToolNames.SearchMessages, DialecticToolNames.GrepMessages]);
        results.Select(r => r.CallId).ShouldBe(calls.Select(c => c.CallId));
        results.ShouldAllBe(r => (string)r.Result! == BoundDialecticTool.EmptyResult);
        search.Received.ShouldHaveSingleItem()["q"]!.GetValue<string>().ShouldBe("a");
        grep.Received.ShouldHaveSingleItem()["q"]!.GetValue<string>().ShouldBe("b");
    }

    [Fact]
    public async Task ArgumentError_ReturnedToModel_CountsAsRound_NotEvidence()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages, (_, _) => throw new ToolArgumentException("q is required.")));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, new JsonObject())
            .EnqueueToolCall(DialecticToolNames.SearchMessages, new JsonObject())
            .EnqueueText("final");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "medium"));

        answer.Content.ShouldBe("final");
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(3);
        ResultOf(requests[1]).ShouldBe(BoundDialecticTool.ErrorResult("q is required."));
        requests[2].Options!.Tools.ShouldBeNull();
        answer.Evidence.ToolCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task MalformedArguments_FromOpenAiAdapter_ErrorResultWithoutInvocation()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var tool = new StubTool(DialecticToolNames.SearchMessages);
        f.Tools.Add(tool);
        using var handler = new CannedCompletions(
            """{"id":"c1","object":"chat.completion","created":0,"model":"model","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_bad","type":"function","function":{"name":"search_messages","arguments":"{\"query\":"}}]},"finish_reason":"tool_calls"}]}""",
            """{"id":"c2","object":"chat.completion","created":0,"model":"model","choices":[{"index":0,"message":{"role":"assistant","content":"alice drinks tea"},"finish_reason":"stop"}]}""");
        using var http = new HttpClient(handler);
        f.Models["openai"] = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("http://localhost/v1/"),
            Transport = new HttpClientPipelineTransport(http),
        }).GetChatClient("model").AsIChatClient();
        f.Llm.Profiles["default"].Model = "openai";

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "low"));

        answer.Content.ShouldBe("alice drinks tea");
        tool.Received.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldBeEmpty();
        handler.Bodies.Count.ShouldBe(2);
        var toolMessage = JsonNode.Parse(handler.Bodies[1])!["messages"]!.AsArray()
            .Single(m => m!["role"]!.GetValue<string>() == "tool")!;
        toolMessage["tool_call_id"]!.GetValue<string>().ShouldBe("call_bad");
        Text(toolMessage["content"]!).ShouldBe(BoundDialecticTool.ErrorResult("the arguments are not valid JSON"));

        static string Text(JsonNode content) => content is JsonArray parts
            ? string.Concat(parts.Select(part => part!["text"]!.GetValue<string>()))
            : content.GetValue<string>();
    }

    [Fact]
    public async Task UnknownTool_ReturnedAsError()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var tool = new StubTool(DialecticToolNames.SearchMessages);
        f.Tools.Add(tool);
        f.Chat.EnqueueToolCall(DialecticToolNames.GrepMessages, Tea).EnqueueText("ok");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "low"));

        answer.Content.ShouldBe("ok");
        ResultOf(f.Chat.Requests[1]).ShouldBe(BoundDialecticTool.ErrorResult("unknown tool"));
        tool.Received.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task UnexpectedToolException_Propagates()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages, (_, _) => throw new InvalidOperationException("store broke")));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea);

        (await Should.ThrowAsync<InvalidOperationException>(() => f.AnswerAsync())).Message.ShouldBe("store broke");
        f.Chat.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ToolCancellation_Propagates()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        using var cts = new CancellationTokenSource();
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages, (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new ToolResult([], []);
        }));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea);

        await Should.ThrowAsync<OperationCanceledException>(() => f.AnswerAsync(ct: cts.Token));
        f.Chat.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Synthesis_GetsMatchedPairsOnly()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.AddRange([new StubTool(DialecticToolNames.SearchMessages), new StubTool(DialecticToolNames.SearchConclusions)]);
        f.Chat.EnqueueToolCalls(
                (DialecticToolNames.SearchMessages, Tea),
                (DialecticToolNames.SearchConclusions, Tea))
            .EnqueueText("final");

        await f.AnswerAsync(DialecticFixture.Ask(level: "minimal"));

        var synthesis = f.Chat.Requests[^1];
        synthesis.Options!.Tools.ShouldBeNull();
        synthesis.Messages.Select(m => m.Role).ShouldBe([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.User]);
        var calls = synthesis.Messages[2].Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
        calls.Count.ShouldBe(2);
        synthesis.Messages[2].Contents.ShouldAllBe(c => c is FunctionCallContent || c is TextContent);
        synthesis.Messages[3].Contents.Cast<FunctionResultContent>().Select(r => r.CallId).ShouldBe(calls);
    }

    [Theory]
    [InlineData("allowlisted_reasoning_chain", true)]
    [InlineData("allowlisted_reasoning_chain", false)]
    [InlineData("search_conclusions_without_embeddings", true)]
    [InlineData("search_conclusions_without_embeddings", false)]
    public async Task EmptyToolList_SkipsLoop_GoesToSynthesis(string toolset, bool prefetched)
    {
        var allowlisted = toolset == "allowlisted_reasoning_chain";
        using var f = await new DialecticFixture { WithEmbeddings = allowlisted }.SeedAsync();
        var only = allowlisted ? DialecticToolNames.GetReasoningChain : DialecticToolNames.SearchConclusions;
        f.Tools.Add(new StubTool(only));
        f.Nachos.Dialectic.Levels.Low.Tools = [only];
        if (prefetched)
        {
            await f.Memory.AddAsync("likes tea");
            f.Chat.EnqueueText("synthesized");
        }

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "low",
            filters: allowlisted ? DialecticFixture.Allowlist("S1") : null));

        if (!prefetched)
        {
            answer.Content.ShouldBeNull();
            f.Chat.Requests.ShouldBeEmpty();
            return;
        }

        answer.Content.ShouldBe("synthesized");
        var request = f.Chat.Requests.ShouldHaveSingleItem();
        request.Options!.Tools.ShouldBeNull();
        DialecticFixture.PromptOf(request).ShouldBe("dialectic-synthesis@1");
    }

    private static string ResultOf(ChatRequest request) =>
        (string)request.Messages[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!;

    /// <summary>Answers each OpenAI request with the next canned completion and records the request bodies.</summary>
    private sealed class CannedCompletions(params string[] completions) : HttpMessageHandler
    {
        private readonly Queue<string> _completions = new(completions);

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_completions.Dequeue(), Encoding.UTF8, "application/json"),
            };
        }
    }
}
