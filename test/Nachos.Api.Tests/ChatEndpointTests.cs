using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tokens;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary><c>POST P/chat</c> as JSON (<c>stream: false</c>): outcomes, locations and what reaches the model.</summary>
public sealed class ChatEndpointTests : ChatApiTest
{
    [Fact]
    public async Task Json_ReturnsContentAndOptionalEvidence()
    {
        Model = new ScriptedChatClient().EnqueueText("Alice likes tea.").EnqueueText("Alice likes tea.");
        await SeedPeers();
        await Conclude("Alice likes tea");

        var plain = await ChatRaw("""{"query":"what does alice drink?"}""");
        plain.Status.ShouldBe(HttpStatusCode.OK);
        plain.ContentType.ShouldBe("application/json");
        plain.Text.ShouldBe("""{"content":"Alice likes tea."}""");

        var withEvidence = await Post(Chat, """{"query":"what does alice drink?","include_evidence":true}""");
        withEvidence.GetProperty("content").GetString().ShouldBe("Alice likes tea.");
        var evidence = withEvidence.GetProperty("evidence");
        evidence.GetProperty("conclusions").EnumerateArray().Select(c => c.GetProperty("content").GetString())
            .ShouldContain("Alice likes tea");
        evidence.GetProperty("messages").ValueKind.ShouldBe(JsonValueKind.Array);
        evidence.GetProperty("tool_calls").ValueKind.ShouldBe(JsonValueKind.Array);
    }

    [Theory]
    [InlineData("""{"query":"anything?"}""")]
    [InlineData("""{"query":"anything?","response_format":{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}}""")]
    public async Task NothingRead_ContentNullPresent(string body)
    {
        await SeedPeers();

        var response = await ChatRaw(body);

        response.Status.ShouldBe(HttpStatusCode.OK);
        response.Text.ShouldBe("""{"content":null}""");
    }

    [Theory]
    [InlineData(0, HttpStatusCode.OK)]
    [InlineData(1, HttpStatusCode.UnprocessableEntity)]
    public async Task SchemaSource_EnforcesRawUtf8LimitOnIgnoredTitle(int extraBytes, HttpStatusCode status)
    {
        const string prefix = "{\"type\":\"object\",\"title\":\"";
        const string suffix = "\"}";
        var remaining = 256 * 1024 - prefix.Length - suffix.Length + extraBytes;
        var schema = prefix + new string('é', remaining / 2) + new string('a', remaining % 2) + suffix;
        await SeedPeers();

        var response = await ChatRaw("{\"query\":\"q\",\"response_format\":" + schema + "}");

        response.Status.ShouldBe(status);
        if (status == HttpStatusCode.UnprocessableEntity)
        {
            using var error = JsonDocument.Parse(response.Text);
            error.RootElement.GetProperty("detail")[0].GetProperty("loc").EnumerateArray()
                .Select(segment => segment.GetString()).ShouldBe(["body", "response_format"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatBody_EnforcesTwoMiBLimit(bool knownLength)
    {
        await SeedPeers();
        const string chat = """{"query":"q"}""";
        var atLimit = chat.PadRight(2 * 1024 * 1024);

        (await Post(atLimit)).ShouldBe(HttpStatusCode.OK);
        (await Post(atLimit + " ")).ShouldBe(HttpStatusCode.RequestEntityTooLarge);

        async Task<HttpStatusCode> Post(string body)
        {
            using HttpContent content = knownLength
                ? new StringContent(body, Encoding.UTF8, "application/json")
                : new UnknownLengthJson(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await Client.PostAsync(Chat, content);
            return response.StatusCode;
        }
    }

    private sealed class UnknownLengthJson(string text) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();
    }

    [Theory]
    [InlineData("""{"query":""}""", new object[] { "body", "query" })]
    [InlineData("""{"query":null}""", new object[] { "body", "query" })]
    [InlineData("""{"query":"q","reasoning_level":"extreme"}""", new object[] { "body", "reasoning_level" })]
    [InlineData("""{"query":"q","reasoning_level":"LOW"}""", new object[] { "body", "reasoning_level" })]
    [InlineData("""{"query":"q","session_id":"s3","filters":{"session_id":["s1","s2"]}}""", new object[] { "body", "session_id" })]
    [InlineData("""{"query":"q","response_format":{"type":"string"}}""", new object[] { "body", "response_format", "type" })]
    [InlineData("""{"query":"q","stream":null}""", new object[] { "body", "stream" })]
    [InlineData("""{"query":"q","include_evidence":null}""", new object[] { "body", "include_evidence" })]
    [InlineData("""{"query":"q","filters":{"session_id":"s","peer_id":"alice"}}""", new object[] { "body", "filters", "peer_id" })]
    [InlineData("""{"query":"q","filters":5}""", new object[] { "body", "filters" })]
    [InlineData("""{"query":"q","query":"r"}""", new object[] { "body", "query" })]
    [InlineData("""{"query":"q","response_format":{"type":"object","type":"object"}}""", new object[] { "body", "response_format" })]
    [InlineData("[]", new object[] { "body" })]
    [InlineData("{", new object[] { "body" })]
    public async Task Validation422_Locations(string body, object[] location)
    {
        await SeedPeers();

        Location(await Post(Chat, body, 422), location);
    }

    // A lone surrogate escape is valid JSON syntax but no string, so a nested name holding one cannot be decoded.
    [Theory]
    [InlineData("""{"query":"q","response_format":{"\uD800":1}}""", "response_format")]
    [InlineData("""{"query":"q","response_format":{"type":"object","properties":{"\uDC00a":{}}}}""", "response_format")]
    [InlineData("""{"query":"q","filters":{"\uD800":"s1"}}""", "filters")]
    [InlineData("""{"query":"q","filters":{"session_id":{"\uD800":["s1"]}}}""", "filters")]
    [InlineData("""{"query":"q","filters":[{"\uD800":1}]}""", "filters")]
    public async Task Validation422_MalformedNestedPropertyName_JsonInvalidAtMember(string body, string field)
    {
        await SeedPeers();

        var error = await Post(Chat, body, 422);

        Location(error, "body", field);
        var detail = error.GetProperty("detail")[0];
        detail.GetProperty("type").GetString().ShouldBe("json_invalid");
        detail.GetProperty("msg").GetString().ShouldBe("Invalid JSON property name.");
    }

    [Theory]
    [InlineData("""{"query":"q","response_format":{"type":"object","type":"object"}}""", "response_format")]
    [InlineData("""{"query":"q","response_format":{"type":"object","\u0074ype":"object"}}""", "response_format")]
    [InlineData("""{"query":"q","filters":[{"a":1,"a":2}]}""", "filters")]
    public async Task Validation422_NestedDuplicateName_ValueErrorAtMember(string body, string field)
    {
        await SeedPeers();

        var error = await Post(Chat, body, 422);

        Location(error, "body", field);
        var detail = error.GetProperty("detail")[0];
        detail.GetProperty("type").GetString().ShouldBe("value_error");
        detail.GetProperty("msg").GetString().ShouldBe("Duplicate property name.");
    }

    // An unknown member may be a restriction that would not be applied, so it is refused, not ignored.
    [Theory]
    [InlineData("""{"query":"q","sessionId":"s1"}""", "sessionId")]
    [InlineData("""{"query":"q","Session_Id":"s1"}""", "Session_Id")]
    [InlineData("""{"query":"q","sesion_id":"s1"}""", "sesion_id")]
    [InlineData("""{"query":"q","session_id":"s1","only":true}""", "only")]
    [InlineData("""{"query":"q","stream":true,"filter":{}}""", "filter")]
    [InlineData("""{"query":"q","extra":null}""", "extra")]
    public async Task Validation422_UnknownRootMember(string body, string member)
    {
        await SeedPeers();

        var error = await Post(Chat, body, 422);

        Location(error, "body", member);
        var detail = error.GetProperty("detail")[0];
        detail.GetProperty("type").GetString().ShouldBe("extra_forbidden");
        detail.GetProperty("msg").GetString().ShouldBe("Unknown member.");
    }

    [Theory]
    [InlineData("a", 100, 64)]
    // A cut that would split a surrogate pair keeps neither half.
    [InlineData("\ud83d\ude00", 40, 63)]
    public async Task Validation422_UnknownRootMember_NameIsCut(string unit, int count, int length)
    {
        await SeedPeers();
        var name = (length == 63 ? "a" : "") + string.Concat(Enumerable.Repeat(unit, count));

        var error = await Post(Chat, $$"""{"query":"q","{{name}}":1}""", 422);

        error.GetProperty("detail")[0].GetProperty("loc")[1].GetString()!.Length.ShouldBe(length);
    }

    [Fact]
    public async Task Validation422_QueryOverTenThousandCharacters()
    {
        await SeedPeers();

        Location(await Post(Chat, $$"""{"query":"{{new string('a', 10_001)}}"}""", 422), "body", "query");
        (await ChatRaw($$"""{"query":"{{new string('a', 10_000)}}"}""")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("\"s\"")]
    [InlineData("[\"s\"]")]
    [InlineData("[]")]
    public async Task Scope_NonNull_422NotSupported(string scope)
    {
        await SeedPeers();

        var error = await Post(Chat, $$"""{"query":"q","scope":{{scope}}}""", 422);

        Problem(error, 422, JsonValueKind.String);
        error.GetProperty("detail").GetString().ShouldBe(VisibilityPolicy.ScopeNotSupported);
    }

    [Theory]
    [InlineData("""{"query":"q"}""")]
    [InlineData("""{"query":"q","scope":null}""")]
    public async Task Scope_OmittedOrNull_200(string body)
    {
        await SeedPeers();

        (await ChatRaw(body)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingWorkspace_404(bool stream)
    {
        var response = await ChatRaw($$"""{"query":"q","stream":{{(stream ? "true" : "false")}}}""",
            "/v3/workspaces/nope/peers/alice/chat");

        response.Status.ShouldBe(HttpStatusCode.NotFound);
        response.ContentType.ShouldBe("application/json");
    }

    [Fact]
    public async Task UnexpectedToolException_500()
    {
        Model = new ScriptedChatClient().EnqueueToolCall("search_messages", new JsonObject { ["query"] = "tea" });
        Services = services =>
        {
            var real = services.Single(d => d.ServiceType == typeof(IDialecticTool) && d.ImplementationType == typeof(SearchMessagesTool));
            services.Remove(real);
            services.AddScoped<IDialecticTool>(provider =>
                new FailingTool(ActivatorUtilities.CreateInstance<SearchMessagesTool>(provider)));
        };
        await SeedPeers();
        await Conclude("Alice likes tea");

        var response = await ChatRaw("""{"query":"what does alice drink?"}""");

        response.Status.ShouldBe(HttpStatusCode.InternalServerError);
        response.ContentType.ShouldBe("application/json");
        response.Text.ShouldNotContain("tool exploded");
    }

    [Theory]
    [InlineData("unreachable", false, 503, "30")]
    [InlineData("unreachable", true, 503, "30")]
    [InlineData("filtered", false, 502, null)]
    [InlineData("filtered", true, 502, null)]
    [InlineData("refused", false, 500, null)]
    [InlineData("refused", true, 500, null)]
    public async Task ModelFailure_Status(string failure, bool stream, int status, string? retryAfter)
    {
        Model = new ScriptedChatClient();
        if (failure == "filtered")
        {
            Model.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, ""))
            {
                FinishReason = ChatFinishReason.ContentFilter,
            });
        }
        else
        {
            Model.EnqueueFailure(new HttpRequestException(
                "canary", null, failure == "refused" ? HttpStatusCode.BadRequest : null));
        }

        var logs = new CapturedLogs();
        Services = services => services.AddSingleton<ILoggerProvider>(logs);

        await SeedPeers();
        await Conclude("Alice likes tea");
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent($$"""{"query":"q","stream":{{(stream ? "true" : "false")}}}""", Encoding.UTF8, "application/json"),
        };

        using var response = await Client.SendAsync(request);

        ((int)response.StatusCode).ShouldBe(status);
        (response.Headers.TryGetValues("Retry-After", out var values) ? values.Single() : null).ShouldBe(retryAfter);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
        var text = await response.Content.ReadAsStringAsync();
        text.ShouldNotContain("canary");
        if (status == 502)
        {
            JsonNode.Parse(text)!["detail"]!.GetValue<string>().ShouldBe("The model returned no usable answer.");
        }

        // A permanent failure is an unexpected one; its log too names types and the provider's status only.
        logs.Text.ShouldNotContain("canary");
        logs.Text.ShouldContain($"Failure: {status switch
        {
            502 => "Nachos.Abstractions.ModelAnswerException",
            503 => "Nachos.Abstractions.ServiceUnavailableException",
            _ => "System.Net.Http.HttpRequestException",
        }}");
        if (status == 500)
        {
            logs.Text.ShouldContain("provider status: 400");
        }
    }

    [Fact]
    public async Task AnUnusableAnswersCauseIsLoggedByTypeAndStatusOnly()
    {
        var logs = new CapturedLogs();
        Services = services => services.AddSingleton<ILoggerProvider>(logs);
        Model = new ScriptedChatClient().EnqueueFailure(new ModelAnswerException(
            "no answer", new HttpRequestException("canary", null, HttpStatusCode.OK)));
        await SeedPeers();

        var response = await ChatRaw("""{"query":"q"}""");

        response.Status.ShouldBe(HttpStatusCode.BadGateway);
        logs.Text.ShouldNotContain("canary");
        logs.Text.ShouldContain("Nachos.Abstractions.ModelAnswerException <- System.Net.Http.HttpRequestException; provider status: 200.");
    }

    [Fact]
    public void TheApiRegistersTheCheckOfDialecticProfiles() =>
        // What the check does is proved in Core, on a host the test starts itself.
        Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .Select(service => service.GetType().Name).ShouldContain("DialecticProfileCheck");

    /// <summary>Every log entry of the host as text, with any exception passed along.</summary>
    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

        public string Text => string.Join('\n', _entries);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("filtered")]
    public async Task ModelFailureAfterTheFirstFrame_AbortsWithoutATerminalFrame(string failure)
    {
        var logs = new CapturedLogs();
        Services = services =>
        {
            UseChatClient(services, new FailsMidStream(failure));
            services.AddSingleton<ILoggerProvider>(logs);
        };
        await SeedPeers();
        await Conclude("Alice likes tea");
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent("""{"query":"q","stream":true,"reasoning_level":"minimal"}""", Encoding.UTF8, "application/json"),
        };
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = await response.Content.ReadAsStreamAsync();
        using var read = new MemoryStream();

        var error = await Record.ExceptionAsync(() => body.CopyToAsync(read));

        error.ShouldNotBeNull("a stream that failed must never end cleanly");
        var text = Encoding.UTF8.GetString(read.ToArray());
        text.ShouldNotContain("\"done\":true");
        text.ShouldNotContain("canary");
        // The server logs the failure as it aborts, which the client can see first.
        SpinWait.SpinUntil(() => logs.Text.Contains("A chat stream failed", StringComparison.Ordinal), TimeSpan.FromSeconds(10))
            .ShouldBeTrue("the failure was not logged");
        logs.Text.ShouldNotContain("canary");
    }

    /// <summary>Streams one piece of an answer, then fails: the connection drops, or the provider filters the rest.</summary>
    private sealed class FailsMidStream(string failure) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            // The one tool round of this level; the answer is then streamed.
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", "search_messages", new Dictionary<string, object?> { ["query"] = "tea" })])));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "part");
            // Lets the first frame reach the client before the failure.
            await Task.Delay(200, cancellationToken);
            if (failure == "unreachable")
            {
                throw new HttpRequestException("canary");
            }

            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ContentFilter };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoChatModel_503(bool stream)
    {
        NoModel = true;
        await SeedPeers();

        var response = await ChatRaw($$"""{"query":"q","stream":{{(stream ? "true" : "false")}}}""");

        response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.ContentType.ShouldBe("application/json");
        JsonDocument.Parse(response.Text).RootElement.GetProperty("detail").GetString().ShouldNotBeNull()
            .ShouldContain("no chat model");
    }

    /// <summary>
    /// D22 through HTTP, on a host whose token counter counts characters, with a 5,000-token instruction limit and
    /// <c>MaxInputTokens</c> at the floor that limit gives.
    /// </summary>
    [Theory]
    [InlineData(false, "query")]
    [InlineData(true, "query")]
    [InlineData(false, "response_format")]
    [InlineData(true, "response_format")]
    [InlineData(false, "stored")]
    [InlineData(true, "stored")]
    public async Task InputBudgetOverflow_422Or500_NoModelCall(bool stream, string overflow)
    {
        const int limit = 5_000;
        Model = new ScriptedChatClient();
        Settings["Nachos:Deriver:MaxCustomInstructionsTokens"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Services = services => services.Replace(ServiceDescriptor.Singleton<ITokenCounter>(new CharacterCounter()));
        Settings["Nachos:Dialectic:MaxInputTokens"] = "1000000";
        long floor;
        using (var probe = CreateFactory())
        await using (var scope = probe.Services.CreateAsyncScope())
        {
            floor = DialecticService.MinimumInputTokens(new CharacterCounter(),
                [.. scope.ServiceProvider.GetServices<IDialecticTool>()],
                probe.Services.GetRequiredService<IOptions<NachosOptions>>().Value);
        }

        Settings["Nachos:Dialectic:MaxInputTokens"] = floor.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await SeedPeers();
        var workspaceInstruction = overflow == "stored" ? new string('i', limit + 2_000) : new string('i', limit);
        await Host!.Services.GetRequiredService<IMemoryStore>().Workspaces.UpdateAsync("w", null, new JsonObject
        {
            ["custom_instructions"] = workspaceInstruction,
            ["dialectic"] = new JsonObject { ["custom_instructions"] = new string('d', limit) },
        }, CancellationToken.None);

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["a"] = new JsonObject { ["type"] = "string", ["description"] = new string('x', 3_000) } },
            ["required"] = new JsonArray("a"),
            ["additionalProperties"] = false,
        };
        var request = new JsonObject { ["query"] = overflow == "query" ? new string('q', 9_000) : "q", ["stream"] = stream };
        if (overflow == "response_format")
        {
            request["response_format"] = schema;
        }

        var body = request.ToJsonString();

        var response = await ChatRaw(body);

        response.ContentType.ShouldBe("application/json");
        response.Text.ShouldNotStartWith("data:");
        if (overflow == "stored")
        {
            response.Status.ShouldBe(HttpStatusCode.InternalServerError);
        }
        else
        {
            response.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, response.Text);
            Location(JsonDocument.Parse(response.Text).RootElement, "body", overflow);
        }

        Model.Requests.Count.ShouldBe(0);
    }

    /// <summary>Review Focus 4: an optional non-nullable member the fake model omits stays omitted, and the answer validates.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Structured_OptionalNonNullable_OmittedAndValid(bool stream)
    {
        await SeedPeers();
        await Conclude("Alice likes tea");
        const string Schema = """{"type":"object","properties":{"name":{"type":"string"},"age":{"type":"integer"}},"required":["name"],"additionalProperties":false}""";

        var response = await ChatRaw($$"""{"query":"who is alice?","response_format":{{Schema}},"stream":{{(stream ? "true" : "false")}}}""");

        response.Status.ShouldBe(HttpStatusCode.OK, response.Text);
        var content = stream
            ? string.Concat(Frames(response.Text).Select(frame => frame["delta"]?["content"]?.GetValue<string>()))
            : JsonNode.Parse(response.Text)!["content"]!.GetValue<string>();
        var answer = JsonNode.Parse(content).ShouldBeOfType<JsonObject>();
        answer["name"].ShouldNotBeNull().GetValueKind().ShouldBe(JsonValueKind.String);
        answer.ContainsKey("age").ShouldBeFalse();
        answer.Count.ShouldBe(1);
    }

    [Fact]
    public async Task History_ExcludesPreJoinMessages()
    {
        Model = new ScriptedChatClient().EnqueueText("ok");
        await SeedPeers();
        await Post(S + "/peers", """{"bob":{}}""");
        await Post(M, """{"messages":[{"content":"pre-join-marker","peer_id":"bob"}]}""", 201);
        await Post(S + "/peers", """{"alice":{}}""");
        await Post(M, """{"messages":[{"content":"post-join-marker","peer_id":"bob"}]}""", 201);

        await Post(Chat, """{"query":"what happened?","session_id":"s"}""");

        var sent = Sent(Model);
        sent.ShouldContain("post-join-marker");
        sent.ShouldNotContain("pre-join-marker");
    }

    [Fact]
    public async Task History_ExcludesMessagesAfterLeave()
    {
        Model = new ScriptedChatClient().EnqueueText("ok");
        await SeedPeers();
        await Post(S + "/peers", """{"alice":{},"bob":{}}""");
        await Post(M, """{"messages":[{"content":"while-present-marker","peer_id":"bob"}]}""", 201);
        await Send(HttpMethod.Delete, S + "/peers", """["alice"]""");
        await Post(M, """{"messages":[{"content":"after-leave-marker","peer_id":"bob"}]}""", 201);

        await Post(Chat, """{"query":"what happened?","session_id":"s"}""");

        var sent = Sent(Model);
        sent.ShouldContain("while-present-marker");
        sent.ShouldNotContain("after-leave-marker");
    }

    [Fact]
    public async Task History_ConfinedByAllowlist()
    {
        Model = new ScriptedChatClient()
            .EnqueueToolCall("grep_messages", new JsonObject { ["text"] = "tea-marker" })
            .EnqueueText("ok");
        await SeedPeers();
        await Post(S + "/peers", """{"alice":{},"bob":{}}""");
        await Post(W + "/sessions", """{"id":"s2","peers":{"alice":{},"bob":{}}}""");
        await Post(M, """{"messages":[{"content":"allowed tea-marker","peer_id":"bob"}]}""", 201);
        await Post(W + "/sessions/s2/messages", """{"messages":[{"content":"denied tea-marker","peer_id":"bob"}]}""", 201);

        var answer = await Post(Chat, """{"query":"tea?","filters":{"session_id":["s"]},"include_evidence":true}""");

        var sent = Sent(Model);
        sent.ShouldContain("allowed tea-marker");
        sent.ShouldNotContain("denied tea-marker");
        var messages = answer.GetProperty("evidence").GetProperty("messages").EnumerateArray().ToArray();
        messages.ShouldNotBeEmpty();
        messages.ShouldAllBe(message => message.GetProperty("session_id").GetString() == "s");
    }

    private sealed class FailingTool(IDialecticTool inner) : IDialecticTool
    {
        public string Name => inner.Name;

        public string Description => inner.Description;

        public JsonElement ParametersSchema => inner.ParametersSchema;

        public Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct) =>
            throw new InvalidOperationException("tool exploded");
    }

    private sealed class CharacterCounter : ITokenCounter
    {
        public int Count(string text) => text.Length;
    }
}

/// <summary>
/// A memory host for chat tests. Set <see cref="Model"/>, <see cref="NoModel"/>, <see cref="Settings"/> or
/// <see cref="Services"/> before the first request: the host is built then.
/// </summary>
public abstract class ChatApiTest : MemoryApiTest
{
    protected const string Chat = Alice + "/chat";

    /// <summary>The chat model; <see langword="null"/> keeps the host's fake model.</summary>
    protected ScriptedChatClient? Model { get; set; }

    /// <summary>Removes the chat model (and the Deriver, which needs one).</summary>
    protected bool NoModel { get; set; }

    protected Dictionary<string, string?> Settings { get; } = [];

    protected Action<IServiceCollection>? Services { get; set; }

    /// <summary>The host behind <see cref="ApiTest.Client"/>, once it is built.</summary>
    protected WebApplicationFactory<Program>? Host { get; private set; }

    protected override HttpClient CreateClient() => (Host = CreateFactory()).CreateClient();

    protected WebApplicationFactory<Program> CreateFactory()
    {
        var settings = new Dictionary<string, string?>(Settings);
        return Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new DeterministicEmbeddingGenerator());
                if (NoModel)
                {
                    services.RemoveAll<NachosChatClients>();
                    services.RemoveAll<IWorkHandler>();
                }
                else if (Model is { } model)
                {
                    UseChatClient(services, model);
                }

                Services?.Invoke(services);
            });
        });
    }

    internal static void UseChatClient(IServiceCollection services, IChatClient client)
    {
        services.RemoveAll<NachosChatClients>();
        services.AddSingleton(new NachosChatClients(
            new LlmOptions { Profiles = { [LlmOptions.DefaultProfileName] = new ModelProfile() } }, _ => client,
            NullLogger.Instance));
    }

    protected async Task<ChatResponseText> ChatRaw(string body, string path = Chat)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var response = await Client.SendAsync(request);
        return new ChatResponseText(response.StatusCode, response.Content.Headers.ContentType?.MediaType,
            response.Headers.CacheControl?.ToString(), await response.Content.ReadAsStringAsync());
    }

    /// <summary>The JSON payloads of a complete SSE body's <c>data:</c> frames, in order.</summary>
    protected static JsonObject[] Frames(string body)
    {
        body.ShouldEndWith("\n\n");
        return body[..^2].Split("\n\n").Select(frame =>
        {
            frame.ShouldStartWith("data: ");
            return JsonNode.Parse(frame["data: ".Length..]).ShouldBeOfType<JsonObject>();
        }).ToArray();
    }

    /// <summary>Everything sent to the model: message text and tool results.</summary>
    protected static string Sent(ScriptedChatClient model) => string.Join("\n", model.Requests
        .SelectMany(request => request.Messages)
        .SelectMany(message => message.Contents)
        .Select(content => content switch
        {
            TextContent text => text.Text,
            FunctionResultContent result => result.Result?.ToString(),
            _ => null,
        }));

    protected sealed record ChatResponseText(HttpStatusCode Status, string? ContentType, string? CacheControl, string Text);
}
