using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using OpenAI;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class ModelInputRenderingTests
{
    private const string Schema = """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""";

    private static readonly TiktokenTokenCounter Tiktoken = new();

    private static readonly AITool[] Tools =
        [AIFunctionFactory.CreateDeclaration("search_conclusions", "Searches what bob knows about alice.", JsonElement.Parse(Schema))];

    private static readonly Dictionary<string, object?> CallArguments = new() { ["query"] = "tea" };

    private static ChatMessage[] Request() =>
    [
        new(ChatRole.System, "Answer from memory."),
        new(ChatRole.User, "What does alice drink?"),
        new(ChatRole.Assistant, [new FunctionCallContent("call-1", "search_conclusions", CallArguments)]),
        new(ChatRole.Tool,
        [
            new FunctionResultContent("call-1", BoundDialecticTool.EmptyResult),
            new FunctionResultContent("call-2", BoundDialecticTool.ErrorResult("top_k must be from 1 to 25.")),
        ]),
    ];

    [Fact]
    public void CountsEveryPart()
    {
        string[] parts =
        [
            "search_conclusions", "Searches what bob knows about alice.", Schema,
            "system", "Answer from memory.",
            "user", "What does alice drink?",
            // Arguments are measured as the adapter serializes them (AdapterRequest_CarriesExactlyTheMeasuredText).
            "assistant", "call-1", "search_conclusions", JsonSerializer.Serialize(CallArguments, AIJsonUtilities.DefaultOptions),
            "tool", "call-1", """{"conclusions":[],"messages":[]}""", "call-2", """{"error":"top_k must be from 1 to 25."}""",
        ];
        var counter = new RecordingTokenCounter();

        var count = ModelInputRendering.Count(counter, Request(), Tools);

        counter.Inputs.ShouldBe(parts, ignoreOrder: true);
        count.ShouldBe(parts.Sum(Tiktoken.Count));
        // Every part costs at least one token, so leaving any one of them out would lower the count.
        parts.ShouldAllBe(part => Tiktoken.Count(part) > 0);
    }

    [Fact]
    public async Task AdapterRequest_CarriesExactlyTheMeasuredText()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions,
            (_, _) => new ToolResult([ToolKit.Conclusion("c1", "alice drinks thé 🍵 <hot> & sweet")], []));
        var rows = (await new BoundDialecticTool(tool, ToolKit.Context(), Tiktoken).InvokeAsync(new AIFunctionArguments { ["q"] = "thé" }))
            .ShouldBeOfType<string>();
        var error = BoundDialecticTool.ErrorResult("No conclusion 'thé <x> & y' is available.");
        // The model's arguments as the adapter hands them back: parsed into JsonElement values.
        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            """{"query":"thé 🍵 <hot>","top_k":3}""", AIJsonUtilities.DefaultOptions)!;
        ChatMessage[] messages =
        [
            new(ChatRole.User, "What does alice drink?"),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", "search_conclusions", arguments),
                new FunctionCallContent("call-2", "search_conclusions", arguments),
                new FunctionCallContent("call-3", "search_conclusions", arguments),
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("call-1", rows),
                new FunctionResultContent("call-2", error),
                // Nachos sends only strings; any other result is measured as the adapter serializes it.
                new FunctionResultContent("call-3", new JsonObject { ["note"] = "thé 🍵", ["n"] = 1 }),
            ]),
        ];
        var counter = new RecordingTokenCounter();
        ModelInputRendering.Count(counter, messages, null);
        using var handler = new CapturingHandler();
        using var http = new HttpClient(handler);
        var client = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("http://localhost/v1/"),
            Transport = new HttpClientPipelineTransport(http),
        }).GetChatClient("model").AsIChatClient();

        await client.GetResponseAsync(messages);

        var sent = JsonNode.Parse(handler.Body.ShouldNotBeNull())!["messages"]!.AsArray();
        var sentArguments = sent.SelectMany(m => m!["tool_calls"]?.AsArray() ?? [])
            .Select(call => call!["function"]!["arguments"]!.GetValue<string>()).ToArray();
        var sentResults = sent.Where(m => m!["role"]!.GetValue<string>() == "tool").Select(m => Text(m!["content"]!)).ToArray();
        string[] measuredArguments = [counter.Inputs[5], counter.Inputs[8], counter.Inputs[11]];
        string[] measuredResults = [counter.Inputs[14], counter.Inputs[16], counter.Inputs[18]];
        sentArguments.ShouldBe(measuredArguments);
        sentResults.ShouldBe(measuredResults);
        sentResults[..2].ShouldBe([rows, error]);
        // Model-bound text spends no budget on escapes for characters the encoder can write literally.
        sentResults[0].ShouldContain("alice drinks thé ");
        sentResults[0].ShouldContain("<hot> & sweet");
        sentResults[1].ShouldBe("""{"error":"No conclusion 'thé <x> & y' is available."}""");

        static string Text(JsonNode content) => content is JsonArray parts
            ? string.Concat(parts.Select(part => part!["text"]!.GetValue<string>()))
            : content.GetValue<string>();
    }

    [Fact]
    public void UnparsedArguments_CountedAsNull()
    {
        var counter = new RecordingTokenCounter();
        ChatMessage call = new(ChatRole.Assistant, [new FunctionCallContent("call-1", "search_conclusions", arguments: null)]);

        ModelInputRendering.Count(counter, [call], null);

        counter.Inputs.ShouldBe(["assistant", "call-1", "search_conclusions", "null"]);
    }

    [Fact]
    public void OtherContentKind_Throws()
    {
        ChatMessage image = new(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3 }, "image/png")]);

        Should.Throw<NotSupportedException>(() => ModelInputRendering.Count(Tiktoken, [image], null))
            .Message.ShouldContain(nameof(DataContent));
        Should.Throw<NotSupportedException>(() => ModelInputRendering.Count(Tiktoken, [], [new HostedWebSearchTool()]));
    }

    [Fact]
    public void RequestCount_IsSumOfParts()
    {
        var messages = Request();

        var whole = ModelInputRendering.Count(Tiktoken, messages, Tools);

        whole.ShouldBe(messages.Sum(m => ModelInputRendering.Count(Tiktoken, [m], null)) + ModelInputRendering.Count(Tiktoken, [], Tools));
        ModelInputRendering.Count(Tiktoken, [], null).ShouldBe(0);
    }

    [Fact]
    public void Declaration_SameFromToolAndBoundFunction()
    {
        using var fixture = new MemoryFixture();
        IDialecticTool[] tools =
        [
            new SearchConclusionsTool(fixture.Conclusions),
            new GetReasoningChainTool(fixture.Conclusions),
            new StubTool(DialecticToolNames.SearchMessages),
        ];

        foreach (var tool in tools)
        {
            var counter = new RecordingTokenCounter();
            var bound = new BoundDialecticTool(tool, ToolKit.Context(), Tiktoken);

            var count = ModelInputRendering.Count(counter, [], [bound]);

            var parts = ModelInputRendering.Declaration(tool.Name, tool.Description, tool.ParametersSchema);
            counter.Inputs.ShouldBe(parts);
            parts.ShouldBe([tool.Name, tool.Description, tool.ParametersSchema.GetRawText()]);
            count.ShouldBe(parts.Sum(Tiktoken.Count));
        }
    }

    /// <summary>Records the request body the OpenAI adapter sends and answers with a canned completion.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private const string Completion =
            """{"id":"c","object":"chat.completion","created":0,"model":"model","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Completion, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
