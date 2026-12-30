using Nachos.Core.Llm;
using Nachos.Abstractions;
using Microsoft.Extensions.Logging;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>What the pinned OpenAI adapter sends for a structured synthesis (D20; Review Focus 4). No network.</summary>
public sealed class OpenAiStructuredRequestTests
{
    [Fact]
    public async Task Synthesis_SendsJsonObjectNotJsonSchema()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        await f.Memory.AddAsync("likes tea");
        using var handler = new CapturingHandler(
            """{"id":"c1","object":"chat.completion","created":0,"model":"model","choices":[{"index":0,"message":{"role":"assistant","content":"{\"drink\":\"tea\"}"},"finish_reason":"stop"}]}""");
        using var http = new HttpClient(handler);
        UseOpenAi(f, http);

        // No tool is registered, so the only call is the synthesis.
        var answer = await f.AnswerAsync(DialecticFixture.Ask(responseFormat: DialecticFixture.DrinkSchema()));

        answer.Content.ShouldBe("""{"drink":"tea"}""");
        var body = handler.Bodies.ShouldHaveSingleItem();
        var request = JsonNode.Parse(body)!.AsObject();
        var responseFormat = request["response_format"].ShouldNotBeNull().AsObject();
        responseFormat["type"]!.GetValue<string>().ShouldBe("json_object");
        responseFormat.ContainsKey("json_schema").ShouldBeFalse();
        body.ShouldNotContain("json_schema");
        request.ContainsKey("tools").ShouldBeFalse();
    }

    /// <summary>
    /// The 400 Azure OpenAI answers a prompt its content filter blocks, told apart by its documented error code:
    /// https://learn.microsoft.com/azure/foundry/openai/how-to/troubleshoot-errors ("Content filtering returns HTTP 400
    /// with the <c>content_filter</c> code") and, for the body's shape,
    /// https://learn.microsoft.com/azure/foundry/openai/how-to/responses#handle-guardrails-and-content-filtering.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APromptTheContentFilterBlocks_IsTheCallersError_AndLoggedWithoutTheProvidersText(bool streaming)
    {
        const string body = """{"error":{"code":"content_filter","message":"canary-provider-text","param":"prompt","status":400}}""";
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        using var handler = new CapturingHandler(body, HttpStatusCode.BadRequest);
        using var http = new HttpClient(handler);
        UseOpenAi(f, http);

        var error = await Should.ThrowAsync<NachosValidationException>(
            async () => _ = streaming ? (object)await f.StreamAsync() : await f.AnswerAsync());

        error.Detail.ShouldBe("The model provider's content filter refused this request.");
        handler.Bodies.ShouldHaveSingleItem("a refusal is not retried");
        f.Memory.Logs.At(LogLevel.Warning).ShouldHaveSingleItem().ShouldNotContain("canary");
        f.Memory.Logs.Exceptions.ShouldBeEmpty();
    }

    [Fact]
    public async Task AContentFilterRefusalIsRecognisedThroughInnerExceptions()
    {
        using var handler = new CapturingHandler("""{"error":{"code":"content_filter"}}""", HttpStatusCode.BadRequest);
        using var http = new HttpClient(handler);
        using var f = await new DialecticFixture().SeedAsync();
        UseOpenAi(f, http);
        var refused = await Should.ThrowAsync<ClientResultException>(
            () => f.Models["openai"].GetResponseAsync("q"));

        ProviderFailure.IsContentFilterRejection(new InvalidOperationException("wrapped", new AggregateException(refused)))
            .ShouldBeTrue();
    }

    [Theory]
    [InlineData("""{"error":{"code":"invalid_request_error","message":"bad parameter"}}""")]
    [InlineData("""{"error":{"message":"content_filter"}}""")]
    [InlineData("""{"error":"content_filter"}""")]
    [InlineData("not json: content_filter")]
    public async Task AnyOtherRefusalFromTheProvider_StaysAServerError(string body)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        using var handler = new CapturingHandler(body, HttpStatusCode.BadRequest);
        using var http = new HttpClient(handler);
        UseOpenAi(f, http);

        (await Should.ThrowAsync<ClientResultException>(() => f.AnswerAsync())).Status.ShouldBe(400);
    }

    private static void UseOpenAi(DialecticFixture f, HttpClient http)
    {
        f.Models["openai"] = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("http://localhost/v1/"),
            Transport = new HttpClientPipelineTransport(http),
        }).GetChatClient("model").AsIChatClient();
        f.Llm.Profiles["default"].Model = "openai";
    }

    /// <summary>Records each request body and answers with the canned completion.</summary>
    private sealed class CapturingHandler(string completion, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(completion, Encoding.UTF8, "application/json"),
            };
        }
    }
}
