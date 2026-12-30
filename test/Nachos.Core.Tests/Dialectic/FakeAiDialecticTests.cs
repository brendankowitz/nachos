using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Deriver;
using Nachos.Core.Dialectic;
using Nachos.Core.Llm;
using Nachos.Core.Summarizer;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class FakeAiDialecticTests
{
    [Fact]
    public async Task AnswersFromPrefetchedConclusions()
    {
        using var f = UsingFake(new DialecticFixture());
        await f.SeedAsync();

        // Explicit conclusions win over higher-level ones, and at most five are quoted.
        var added = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            added.Add((await f.Memory.AddAsync($"explicit fact {i}")).Content);
        }

        await f.Memory.InsertAsync("deduced fact");

        var quoted = (await f.AnswerAsync()).Content!.Split("; ");

        quoted.Length.ShouldBe(5);
        quoted.Distinct().Count().ShouldBe(5);
        quoted.ShouldBeSubsetOf(added);
    }

    [Fact]
    public async Task AnswersNoConclusionsYet_WhenTheDocumentHasNone()
    {
        using var chat = new FakeChatClient();

        var response = await chat.GetResponseAsync(Messages(Document()), Options());

        response.Text.ShouldBe("No conclusions about alice yet.");
    }

    [Fact]
    public async Task AnswersFromHigherLevelConclusions_WhenThereAreNoExplicitOnes()
    {
        using var f = UsingFake(new DialecticFixture());
        await f.SeedAsync();
        await f.Memory.InsertAsync("deduced fact");

        (await f.AnswerAsync()).Content.ShouldBe("deduced fact");
    }

    [Fact]
    public async Task StructuredAnswer_FromSchemaProperty_Validates()
    {
        using var f = UsingFake(new DialecticFixture());
        await f.SeedAsync();
        await f.Memory.AddAsync("likes tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(responseFormat: DialecticFixture.DrinkSchema()));

        // The service validated the minimal instance against the schema before returning it.
        JsonNode.Parse(answer.Content!)!["drink"]!.GetValueKind().ShouldBe(JsonValueKind.String);
    }

    [Fact]
    public async Task StructuredAnswer_Streamed_Validates()
    {
        using var f = UsingFake(new DialecticFixture());
        await f.SeedAsync();
        await f.Memory.AddAsync("likes tea");

        var frames = await f.StreamAsync(DialecticFixture.Ask(responseFormat: DialecticFixture.DrinkSchema()));

        var content = string.Concat(frames.Select(frame => frame.Delta?.Content));
        JsonNode.Parse(content)!["drink"]!.GetValueKind().ShouldBe(JsonValueKind.String);
    }

    [Fact]
    public async Task SchemaPropertyAbsentOrNull_TextAnswer()
    {
        using var chat = new FakeChatClient();

        var absent = await chat.GetResponseAsync(Messages(Document("likes tea")), Options());
        var nullValue = await chat.GetResponseAsync(Messages(Document("likes tea")), Options(schema: null, withSchemaKey: true));

        absent.Text.ShouldBe("likes tea");
        nullValue.Text.ShouldBe("likes tea");
    }

    [Fact]
    public async Task SchemaPropertyOfAnotherKind_IsACallerBug()
    {
        using var chat = new FakeChatClient();

        await Should.ThrowAsync<InvalidOperationException>(
            () => chat.GetResponseAsync(Messages(Document("likes tea")), Options(schema: "not a schema", withSchemaKey: true)));
        await Should.ThrowAsync<InvalidOperationException>(
            () => chat.GetResponseAsync(Messages(Document("likes tea")), Options(schema: JsonSerializer.Deserialize<JsonElement>("[1]"), withSchemaKey: true)));
    }

    [Fact]
    public async Task NeverCallsTools()
    {
        using var chat = new FakeChatClient();
        var options = Options();
        options.Tools = [AIFunctionFactory.Create(() => "never", "search_messages")];
        options.ToolMode = ChatToolMode.RequireAny;

        var response = await chat.GetResponseAsync(Messages(Document("likes tea")), options);
        var updates = await chat.GetStreamingResponseAsync(Messages(Document("likes tea")), options).ToListAsync();

        response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();
        updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();
        response.Text.ShouldBe("likes tea");
    }

    [Theory]
    [InlineData(DeriverService.AgentName, false)]
    [InlineData(DeriverService.AgentName, true)]
    [InlineData(SummarizerService.AgentName, false)]
    [InlineData(SummarizerService.AgentName, true)]
    [InlineData(DialecticService.AgentName, false)]
    [InlineData(DialecticService.AgentName, true)]
    public async Task Responses_CarryDeterministicUsageAndModelId(string agent, bool streamed)
    {
        using var chat = new FakeChatClient();
        var document = agent switch
        {
            DeriverService.AgentName => """{"messages":[{"role":"target","id":"m1","content":"likes tea"}]}""",
            SummarizerService.AgentName => """{"summary_kind":"short","messages":[{"content":"likes tea"}]}""",
            _ => Document("likes tea"),
        };
        List<ChatMessage> messages = [new(ChatRole.System, "be brief"), new(ChatRole.User, document)];
        var options = AgentCallTags.CreateOptions(agent, "W");

        var response = streamed
            ? (await chat.GetStreamingResponseAsync(messages, options).ToListAsync()).ToChatResponse()
            : await chat.GetResponseAsync(messages, options);

        response.ModelId.ShouldBe(FakeChatClient.ModelId);
        FakeChatClient.ModelId.ShouldBe("nachos-fake-chat");
        var input = "be brief".Length + document.Length;
        response.Usage.ShouldNotBeNull();
        response.Usage.InputTokenCount.ShouldBe(input);
        response.Usage.OutputTokenCount.ShouldBe(response.Text.Length);
        response.Usage.TotalTokenCount.ShouldBe(input + response.Text.Length);
    }

    [Fact]
    public async Task UnansweredAgent_ThrowsNamingTheThreeAnsweredAgents()
    {
        using var chat = new FakeChatClient();

        var error = await Should.ThrowAsync<NotSupportedException>(
            () => chat.GetResponseAsync(Messages("{}"), AgentCallTags.CreateOptions("dream", "W")));

        error.Message.ShouldContain(DeriverService.AgentName);
        error.Message.ShouldContain(SummarizerService.AgentName);
        error.Message.ShouldContain(DialecticService.AgentName);
    }

    /// <summary>Routes the fixture's default profile to the real fake chat client.</summary>
    private static DialecticFixture UsingFake(DialecticFixture fixture)
    {
        fixture.Llm.Profiles[LlmOptions.DefaultProfileName] = new() { Model = "fake" };
        fixture.Models["fake"] = new FakeChatClient();
        return fixture;
    }

    private static string Document(params string[] explicitConclusions) =>
        new JsonObject
        {
            ["query"] = "What does alice drink?",
            ["observer"] = "bob",
            ["observed"] = "alice",
            ["reasoning_level"] = "low",
            ["explicit_conclusions"] = new JsonArray([.. explicitConclusions.Select(content => (JsonNode)new JsonObject { ["content"] = content })]),
            ["higher_level_conclusions"] = new JsonArray(),
            ["peer_card"] = null,
            ["session"] = null,
        }.ToJsonString();

    private static List<ChatMessage> Messages(string document) => [new(ChatRole.System, "system"), new(ChatRole.User, document)];

    private static ChatOptions Options(object? schema = null, bool withSchemaKey = false)
    {
        var options = AgentCallTags.CreateOptions(DialecticService.AgentName, "W");
        if (withSchemaKey)
        {
            options.AdditionalProperties![DialecticService.ResponseSchemaKey] = schema;
        }

        return options;
    }
}
