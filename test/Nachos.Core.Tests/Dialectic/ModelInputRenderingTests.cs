using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class ModelInputRenderingTests
{
    private const string Schema = """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""";

    private static readonly TiktokenTokenCounter Tiktoken = new();

    private static readonly AITool[] Tools =
        [AIFunctionFactory.CreateDeclaration("search_conclusions", "Searches what bob knows about alice.", JsonElement.Parse(Schema))];

    private static ChatMessage[] Request() =>
    [
        new(ChatRole.System, "Answer from memory."),
        new(ChatRole.User, "What does alice drink?"),
        new(ChatRole.Assistant, [new FunctionCallContent("call-1", "search_conclusions", new Dictionary<string, object?> { ["query"] = "tea" })]),
        new(ChatRole.Tool,
        [
            new FunctionResultContent("call-1", new JsonObject { ["conclusions"] = new JsonArray(), ["messages"] = new JsonArray() }),
            new FunctionResultContent("call-2", new JsonObject { ["error"] = "top_k must be from 1 to 25." }),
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
            "assistant", "call-1", "search_conclusions", """{"query":"tea"}""",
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
}
