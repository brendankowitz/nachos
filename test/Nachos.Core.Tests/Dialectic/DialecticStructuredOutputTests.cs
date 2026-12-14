using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.StructuredOutput;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>The structured synthesis (D3, D5, D7, D20; Review Focus 4).</summary>
public sealed class DialecticStructuredOutputTests
{
    private const string Valid = """{"drink":"tea"}""";
    private const string Invalid = """{"other":1}""";
    private const string NotMatched = "The model's answer did not match response_format.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaRejected_NoModelCall(bool stream)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var recursive = JsonNode.Parse(
            """{"type":"object","properties":{"n":{"$ref":"#/$defs/Node"}},"$defs":{"Node":{"type":"object","properties":{"next":{"$ref":"#/$defs/Node"}}}}}""")!
            .AsObject();
        var service = f.CreateNachosService();
        var ask = DialecticFixture.Ask(responseFormat: recursive);

        var error = await Should.ThrowAsync<RequestValidationException>(async () =>
        {
            if (stream)
            {
                await foreach (var _ in service.StreamChatAsync(MemoryFixture.W, "bob", ask))
                {
                }
            }
            else
            {
                await service.ChatAsync(MemoryFixture.W, "bob", ask);
            }
        });

        error.Errors.ShouldHaveSingleItem().Msg.ShouldContain("#/$defs/Node -> #/$defs/Node");
        f.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task InvalidTwice_Returns422()
    {
        using var f = await ToolFixtureAsync();
        f.Chat.EnqueueText("early").EnqueueText(Invalid).EnqueueText(Invalid);

        var error = await Should.ThrowAsync<NachosValidationException>(() => f.AnswerAsync(Structured()));

        error.Detail.ShouldBe(NotMatched);
        f.Chat.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task InvalidOnce_RetriesAndSucceeds()
    {
        using var f = await ToolFixtureAsync();
        f.Chat.EnqueueText("early").EnqueueText(Invalid).EnqueueText(Valid);

        var answer = await f.AnswerAsync(Structured());

        answer.Content.ShouldBe(Valid);
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(3);
        var (synthesis, retry) = (requests[1], requests[2]);
        retry.Options!.Tools.ShouldBeNull();
        retry.Messages.Take(synthesis.Messages.Count).ShouldBe(synthesis.Messages);
        retry.Messages.Count.ShouldBe(synthesis.Messages.Count + 2);
        retry.Messages[^2].Role.ShouldBe(ChatRole.Assistant);
        retry.Messages[^2].Text.ShouldBe(Invalid);
        retry.Messages[^1].Role.ShouldBe(ChatRole.User);
        retry.Messages[^1].Text.ShouldContain(Reason(Invalid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamedStructured_ValidatedBeforeFirstFrame(bool invalidTwice)
    {
        using var f = await ToolFixtureAsync();
        f.Chat.EnqueueText("early").EnqueueText(Invalid).EnqueueText(invalidTwice ? Invalid : Valid);
        var (request, format) = DialecticFixture.Read(Structured());
        var frames = new List<DialecticStreamFrame>();
        var callsAtFirstFrame = -1;

        async Task ReadAsync()
        {
            await foreach (var frame in f.CreateService().StreamAsync(request, format, CancellationToken.None))
            {
                if (frames.Count == 0)
                {
                    callsAtFirstFrame = f.Chat.Requests.Count;
                }

                frames.Add(frame);
            }
        }

        if (invalidTwice)
        {
            await Should.ThrowAsync<NachosValidationException>(ReadAsync);
            frames.ShouldBeEmpty();
            return;
        }

        await ReadAsync();
        // The retry, and so the validation of its answer, completed before the first frame.
        callsAtFirstFrame.ShouldBe(3);
        frames.Select(frame => frame.Delta?.Content).ShouldBe([Valid, null]);
        frames[^1].Done.ShouldBeTrue();
    }

    [Fact]
    public async Task EarlyAnswerWithSchema_StillSynthesizedAndValidated()
    {
        using var f = await ToolFixtureAsync();
        f.Chat.EnqueueText("alice drinks tea").EnqueueText(Valid);

        var answer = await f.AnswerAsync(Structured());

        answer.Content.ShouldBe(Valid);
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(2);
        var synthesis = requests[1];
        synthesis.Options!.Tools.ShouldBeNull();
        synthesis.Options.ResponseFormat.ShouldBeOfType<ChatResponseFormatJson>();
        synthesis.Messages[^2].Role.ShouldBe(ChatRole.Assistant);
        synthesis.Messages[^2].Text.ShouldBe("alice drinks tea");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NothingRead_NullBeatsSchema(bool structured, bool stream)
    {
        using var f = await new DialecticFixture().SeedAsync();
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueText("I know nothing about alice");
        var ask = DialecticFixture.Ask(responseFormat: structured ? DialecticFixture.DrinkSchema() : null);

        if (stream)
        {
            var terminal = (await f.StreamAsync(ask)).ShouldHaveSingleItem();
            terminal.Done.ShouldBeTrue();
            terminal.Delta.ShouldBeNull();
        }
        else
        {
            (await f.AnswerAsync(ask)).Content.ShouldBeNull();
        }

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        DialecticFixture.PromptOf(request).ShouldBe("dialectic@1");
        request.Options!.ResponseFormat.ShouldBeNull();
    }

    [Fact]
    public async Task SynthesisRequest_JsonModeSchemaInPromptAndProperty()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueText(Valid);
        var format = ResponseFormatSchema.Parse(DialecticFixture.DrinkSchema());

        await f.AnswerAsync(Structured());

        var synthesis = f.Chat.Requests.ShouldHaveSingleItem();
        var options = synthesis.Options!;
        options.Tools.ShouldBeNull();
        options.ToolMode.ShouldBeNull();
        options.ResponseFormat.ShouldBeOfType<ChatResponseFormatJson>().Schema.ShouldBeNull();
        options.AdditionalProperties![DialecticService.ResponseSchemaKey].ShouldBeOfType<JsonElement>().GetRawText()
            .ShouldBe(format.ModelSchema.GetRawText());
        var schemaText = JsonSerializer.Serialize(format.ModelSchema, DialecticPrompts.ModelText);
        synthesis.Messages[^1].Text.ShouldContain($"```json\n{schemaText}\n```");
    }

    [Fact]
    public async Task DefaultsApplied_InContent()
    {
        var schema = JsonNode.Parse(
            """{"type":"object","properties":{"drink":{"type":"string"},"size":{"type":"string","default":"small"}},"required":["drink"]}""")!
            .AsObject();
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueText(Valid);

        var answer = await f.AnswerAsync(DialecticFixture.Ask(responseFormat: schema));

        var content = answer.Content.ShouldNotBeNull();
        JsonNode.Parse(content)!["size"]!.GetValue<string>().ShouldBe("small");
        content.ShouldBe(ValidContent(schema, Valid));
    }

    [Fact]
    public async Task OptionalNonNullable_OmittedNotNull()
    {
        var schema = JsonNode.Parse(
            """{"type":"object","properties":{"drink":{"type":"string"},"size":{"type":"string"}},"required":["drink"]}""")!
            .AsObject();
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        // Formatted as a model might write it, so the validated (normalized) string differs from the raw answer.
        const string Answer = """{ "drink": "tea" }""";
        f.Chat.EnqueueText(Answer);

        var answer = await f.AnswerAsync(DialecticFixture.Ask(responseFormat: schema));

        var content = answer.Content.ShouldNotBeNull();
        JsonNode.Parse(content)!.AsObject().ContainsKey("size").ShouldBeFalse();
        content.ShouldNotContain("null");
        content.ShouldBe(ValidContent(schema, Answer));
    }

    [Fact]
    public async Task RetryAtExactFit_Retried() => await RetryAtBudget(overBy: 0);

    [Fact]
    public async Task RetryOneTokenOver_422_NoRetry() => await RetryAtBudget(overBy: 1);

    /// <summary>
    /// Sets <c>MaxInputTokens</c> to the complete retry candidate's count with no tools, less <paramref name="overBy"/>.
    /// The candidate is measured from a first run at the default budget, in which the same request's retry ran.
    /// </summary>
    private static async Task RetryAtBudget(int overBy)
    {
        var counter = new CharTokenCounter();
        using var f = await new DialecticFixture(counter).SeedAsync();
        var row = await f.Memory.AddAsync("likes tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        // Long enough that both budgets are valid settings (at least 10,000) and admit the fixed part and the row, the
        // row within its prefetch share.
        var invalid = $$"""{"other":"{{new string('x', 8_000)}}"}""";
        var ask = Structured();
        f.Chat.EnqueueText("early").EnqueueText(invalid).EnqueueText(Valid);
        (await f.AnswerAsync(ask)).Content.ShouldBe(Valid);
        var measured = f.Chat.Requests[2];
        measured.Options!.Tools.ShouldBeNull();
        var candidate = DialecticPrompts.Measure(counter, measured);

        f.Nachos.Dialectic.MaxInputTokens = candidate - overBy;
        f.Chat.EnqueueText("early").EnqueueText(invalid);
        if (overBy > 0)
        {
            (await Should.ThrowAsync<NachosValidationException>(() => f.AnswerAsync(ask))).Detail.ShouldBe(NotMatched);
            f.Chat.Requests.Count.ShouldBe(5);
            DialecticFixture.Ids(DialecticFixture.Document(f.Chat.Requests[4])["explicit_conclusions"]).ShouldBe([row.PublicId]);
            return;
        }

        f.Chat.EnqueueText(Valid);
        var answer = await f.AnswerAsync(ask);

        answer.Content.ShouldBe(Valid);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([row.PublicId]);
        var requests = f.Chat.Requests;
        requests.Count.ShouldBe(6);
        var retry = requests[5];
        retry.Options!.Tools.ShouldBeNull();
        DialecticFixture.PromptOf(retry).ShouldBe("dialectic-synthesis@1");
        DialecticPrompts.Measure(counter, retry).ShouldBe(f.Nachos.Dialectic.MaxInputTokens);
        retry.Messages.Select(m => m.Text).ShouldBe(measured.Messages.Select(m => m.Text));
    }

    /// <summary>A fixture with a prefetched row and a tool, so the loop runs before the synthesis.</summary>
    private static async Task<DialecticFixture> ToolFixtureAsync()
    {
        var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        return f;
    }

    private static DialecticOptions Structured() => DialecticFixture.Ask(responseFormat: DialecticFixture.DrinkSchema());

    private static string Reason(string output) =>
        ResponseFormatSchema.Parse(DialecticFixture.DrinkSchema()).Validate(output)
            .ShouldBeOfType<StructuredOutputResult.Invalid>().Reason;

    private static string ValidContent(JsonObject schema, string output) =>
        ResponseFormatSchema.Parse(schema).Validate(output).ShouldBeOfType<StructuredOutputResult.Valid>().Content;
}
