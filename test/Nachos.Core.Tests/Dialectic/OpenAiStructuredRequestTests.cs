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
        using var handler = new CapturingHandler(
            """{"id":"c1","object":"chat.completion","created":0,"model":"model","choices":[{"index":0,"message":{"role":"assistant","content":"{\"drink\":\"tea\"}"},"finish_reason":"stop"}]}""");
        using var http = new HttpClient(handler);
        f.Models["openai"] = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("http://localhost/v1/"),
            Transport = new HttpClientPipelineTransport(http),
        }).GetChatClient("model").AsIChatClient();
        f.Llm.Profiles["default"].Model = "openai";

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

    /// <summary>Records each request body and answers with the canned completion.</summary>
    private sealed class CapturingHandler(string completion) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(completion, Encoding.UTF8, "application/json"),
            };
        }
    }
}
