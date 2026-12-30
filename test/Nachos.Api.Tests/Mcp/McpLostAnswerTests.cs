using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Client;
using Nachos.Core.Llm;
using Nachos.Core.Validation;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>
/// A tool that changes something is answered once the change is made. So the answer must not fail for its size, and where it
/// can still be lost the error must not read as if nothing had happened.
/// </summary>
public sealed class McpLostAnswerTests
{
    private static readonly string Large = new('x', 3_000_000);

    private static async Task<JsonElement> Call(AuthHost host, string tool, JsonObject arguments, CancellationToken ct = default)
    {
        var (_, _, body) = await host.Post(AuthHost.Key("admin"),
            McpHost.Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() }), ct: ct);
        return JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]).GetProperty("result");
    }

    private static JsonArray Many(int count, Func<int, JsonObject> entry) => [.. Enumerable.Range(0, count).Select(entry)];

    // As large as REST accepts: its limit counts characters, and these take twelve bytes each in its answer.
    private static JsonArray LargestCard() => [.. Enumerable.Range(0, InputLimits.MaxPeerCardEntries).Select(_ =>
        JsonValue.Create(string.Concat(Enumerable.Repeat("\U0001F600", InputLimits.MaxPeerCardCharacters / InputLimits.MaxPeerCardEntries))))];

    // Each answer over REST, which holds what is stored with the resource and what was sent, is larger than a call may keep on
    // its own.
    private static readonly Dictionary<string, JsonObject> LargeAnswers = new()
    {
        ["peer_create"] = new() { ["peer_id"] = "p1" },
        ["peer_set_card"] = new() { ["peer_id"] = "p1", ["peer_card"] = LargestCard() },
        ["session_create"] = new() { ["session_id"] = "s1", ["peers"] = new JsonArray(new JsonObject { ["peer_id"] = "n1" }) },
        ["session_add_peers"] = new() { ["session_id"] = "s1", ["peers"] = new JsonArray(new JsonObject { ["peer_id"] = "n2" }) },
        ["session_remove_peers"] = new() { ["session_id"] = "s1", ["peer_ids"] = new JsonArray("n1") },
        ["message_add"] = new()
        {
            ["session_id"] = "s1",
            ["messages"] = Many(100, i => new() { ["peer_id"] = "p1", ["content"] = $"{i} {Large[..3_000]}", ["metadata"] = new JsonObject { ["{\"content\":["] = Large[..3_000] } }),
        },
        ["conclusion_create"] = new()
        {
            ["conclusions"] = Many(100, i => new() { ["observer_id"] = "p1", ["observed_id"] = "p1", ["content"] = $"{i} {Large[..5_000]}" }),
        },
    };

    public static TheoryData<string> ToolsWithLargeAnswers => new(LargeAnswers.Keys);

    [Theory]
    [MemberData(nameof(ToolsWithLargeAnswers))]
    public async Task AWrite_IsAnsweredWhateverTheSizeOfWhatIsStored_AndWithoutTheSharedBytes(string tool)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var admin = host.Rest(AuthHost.Key("admin"));
        await admin.UpdatePeerAsync("A", "p1", new() { ["large"] = Large });
        await admin.UpdateSessionAsync("A", "s1", new() { ["large"] = Large });
        // Other calls hold all of them.
        host.Services.GetRequiredService<ResponseBudget>().TryTake(ResponseBudget.TotalBytes).ShouldBeTrue();
        var arguments = (JsonObject)LargeAnswers[tool].DeepClone();
        arguments["workspace_id"] = "A";

        var result = await Call(host, tool, arguments);

        result.GetProperty("isError").GetBoolean().ShouldBeFalse(result.ToString());
        result.GetProperty("structuredContent").TryGetProperty("truncated", out _).ShouldBeFalse();
        // A tool that reads still needs them.
        (await Call(host, "peer_list", new() { ["workspace_id"] = "A" })).GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("unavailable");
    }

    [Fact]
    public async Task TheAnswerToTheLargestCard_IsMoreThanACallMayKeepOnItsOwn()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/v3/workspaces/A/peers/p1/card")
        {
            Content = new StringContent(new JsonObject { ["peer_card"] = LargestCard() }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", AuthHost.Key("admin"));

        using var response = await host.Http.SendAsync(request);

        response.IsSuccessStatusCode.ShouldBeTrue();
        (await response.Content.ReadAsByteArrayAsync()).Length.ShouldBeGreaterThan(ResponseBudget.FreeBytes);
    }

    [Fact]
    public void EveryToolThatChangesSomething_HasALargeAnswer()
    {
        using var host = McpHost.Create();
        // The others are answered without a body.
        LargeAnswers.Keys.Concat(["session_delete", "conclusion_delete", "workspace_schedule_dream"])
            .ShouldBe(Changing(host).Select(tool => tool.ProtocolTool.Name), ignoreOrder: true);
    }

    private static IEnumerable<McpServerTool> Changing(AuthHost host) =>
        host.Tools().Where(tool => tool.ChangesSomething());

    // Ids are what is left of the answer, and those have a length too.
    [Fact]
    public async Task TheLargestBatch_WithTheLongestIds_NeedsNoSharedBytes()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var admin = host.Rest(AuthHost.Key("admin"));
        string workspace = new('w', 512), session = new('s', 512), peer = new('p', 512);
        await admin.GetOrCreateWorkspaceAsync(workspace);
        await admin.GetOrCreateSessionAsync(workspace, session, peers: new Dictionary<string, SessionPeerConfig> { [peer] = new() });
        host.Services.GetRequiredService<ResponseBudget>().TryTake(ResponseBudget.TotalBytes).ShouldBeTrue();

        var messages = await Call(host, "message_add", new()
        {
            ["workspace_id"] = workspace, ["session_id"] = session,
            ["messages"] = Many(100, i => new() { ["peer_id"] = peer, ["content"] = "x" }),
        });
        var conclusions = await Call(host, "conclusion_create", new()
        {
            ["workspace_id"] = workspace,
            ["conclusions"] = Many(100, i => new() { ["observer_id"] = peer, ["observed_id"] = peer, ["session_id"] = session, ["content"] = $"{i}" }),
        });

        messages.GetProperty("isError").GetBoolean().ShouldBeFalse(messages.ToString());
        // INV-11: with such ids the result itself is too long, and says so.
        var kept = messages.GetProperty("structuredContent");
        (kept.GetProperty("messages").GetArrayLength() + kept.GetProperty("omitted").GetProperty("messages").GetInt32()).ShouldBe(100);
        conclusions.GetProperty("structuredContent").GetProperty("conclusions").GetArrayLength().ShouldBe(100);
    }

    public static TheoryData<string, string> Failures => new()
    {
        { "busy", "unavailable" }, { "too large", "too_large" }, { "503", "unavailable" }, { "502", "unavailable" }, { "service", "unavailable" },
        { "429", "unavailable" }, { "408", "unavailable" }, { "504", "unavailable" }, { "attempt timeout", "unavailable" }, { "call timeout", "unavailable" },
        { "timeout after a status", "unavailable" }, { "no connection", "unavailable" }, { "broken after a status", "unavailable" },
        { "redirect", "unavailable" }, { "refusal without its reason", "unavailable" },
        { "500", "internal" }, { "unreadable", "internal" }, { "unexpected", "internal" },
    };

    private static Exception Failure(string kind) => kind switch
    {
        "busy" => new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "secret", statusCode: System.Net.HttpStatusCode.ServiceUnavailable),
        "too large" => new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "secret"),
        "503" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.ServiceUnavailable),
        "502" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.BadGateway),
        "service" => new ServiceUnavailableException("secret"),
        "429" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.TooManyRequests),
        "408" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.RequestTimeout),
        "504" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.GatewayTimeout),
        "attempt timeout" => new HttpRequestException(HttpRequestError.Unknown, "secret", new TimeoutException("secret")),
        "call timeout" => new TaskCanceledException("secret", new TimeoutException("secret")),
        "timeout after a status" => new HttpRequestException(HttpRequestError.Unknown, "secret", new TimeoutException("secret"), System.Net.HttpStatusCode.OK),
        "no connection" => new HttpRequestException(HttpRequestError.ConnectionError, "secret"),
        "broken after a status" => new HttpRequestException(HttpRequestError.ResponseEnded, "secret", statusCode: System.Net.HttpStatusCode.OK),
        "redirect" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.MovedPermanently),
        "refusal without its reason" => new HttpRequestException(HttpRequestError.ResponseEnded, "secret", statusCode: System.Net.HttpStatusCode.NotFound),
        "500" => new HttpRequestException("secret", null, System.Net.HttpStatusCode.InternalServerError),
        "unreadable" => new JsonException("secret"),
        _ => new InvalidOperationException("secret"),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailureThatLeavesTheOutcomeOpen_SaysSo_ForEveryToolThatChangesSomething(string kind, string code)
    {
        var calls = 0;
        using var host = McpHost.Create();
        host.AnswerToolsWith(() =>
        {
            calls++;
            throw Failure(kind);
        });
        foreach (var tool in host.Tools())
        {
            var name = tool.ProtocolTool.Name;
            calls = 0;
            var error = (await Call(host, name, McpHost.Required(tool, new("m1", "m2", "c1", "c2")))).GetProperty("structuredContent");

            // Never made again by itself.
            calls.ShouldBe(1, name);
            error.GetProperty("code").GetString().ShouldBe(code, name);
            var detail = error.GetProperty("detail").GetString()!;
            detail.ShouldNotContain("secret");
            if (tool.ProtocolTool.Annotations!.ReadOnlyHint == true)
            {
                detail.ShouldNotContain("may have been made", Case.Sensitive, name);
                continue;
            }

            detail.ShouldContain("The change may have been made", Case.Sensitive, name);
            detail.ShouldNotContain("ry again", Case.Sensitive, name);
            detail.ShouldNotContain("will fail again", Case.Sensitive, name);
            detail.ShouldContain(tool.ProtocolTool.Annotations.IdempotentHint == true ? "changes nothing more"
                : name == "workspace_schedule_dream" ? "queues nothing more until then, and another dream after that" : "twice", Case.Insensitive, name);
            detail.ShouldContain(tool.Metadata.OfType<IfUnansweredAttribute>().Single().Advice, Case.Sensitive, name);
        }
    }

    // A refusal that came whole is the caller's to read; one whose reason was lost is a fault that someone has to find.
    [Theory]
    [InlineData("no connection", "ConnectionError, status (null)")]
    [InlineData("broken after a status", "ResponseEnded, status 200")]
    [InlineData("refusal without its reason", "ResponseEnded, status 404")]
    [InlineData("429", null)]
    [InlineData("too large", null)]
    [InlineData("busy", null)]
    public async Task AnAnswerThatWasLost_IsLogged_WithItsKindAndStatusOnly(string kind, string? logged)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        host.AnswerToolsWith(() => throw Failure(kind));
        _ = host.Http;
        logs.Entries.Clear();

        await Call(host, "peer_list", new() { ["workspace_id"] = "A" });

        logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Text.Split('|')[0])
            .ShouldBe(logged is null ? [] : [$"The MCP tool peer_list got no answer from Nachos: {logged}."]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AToolThatDoesNotSayItOnlyReads_ChangesSomething(bool? readOnly, bool changes)
    {
        var tool = McpServerTool.Create(() => "", new() { Name = "tool" });
        tool.ProtocolTool.Annotations.ShouldBeNull();
        if (readOnly is not null) tool.ProtocolTool.Annotations = new() { ReadOnlyHint = readOnly };

        tool.ChangesSomething().ShouldBe(changes);
    }

    // A host tells the changing calls apart by the route that the client names in its request.
    [Fact]
    public async Task EveryToolThatChangesSomething_IsSentUnderTheRouteItDeclares()
    {
        var sent = new List<(string Method, string? Template)>();
        using var host = McpHost.Create();
        host.AnswerToolsWith(new ToolClient(new NachosHttpClient(new HttpClient(new Refusing(sent)), new() { BaseAddress = new("http://localhost") })));
        foreach (var tool in Changing(host))
        {
            sent.Clear();
            await Call(host, tool.ProtocolTool.Name, McpHost.Required(tool, new("m1", "m2", "c1", "c2")));

            sent.ShouldBe(tool.Metadata.OfType<RestRouteAttribute>().Select(route => (route.Method, (string?)route.Template)), tool.ProtocolTool.Name);
        }
    }

    private sealed class Refusing(List<(string Method, string? Template)> sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Add((request.Method.Method, request.Options.TryGetValue(RetryHandler.RouteTemplate, out var template) ? template : null));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task TheInstructions_NameTheCodesThatLeaveTheOutcomeOpen()
    {
        using var host = McpHost.Create();
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        var codes = Regex.Match(mcp.ServerInstructions!, "When a tool that changes something fails with ([a-z_, ]+), the change may have been made; the detail says how to find out\\.");

        codes.Groups[1].Value.Split([", ", " or "], StringSplitOptions.None)
            .ShouldBe(Failures.Select(failure => (string)failure[1]).Distinct(), ignoreOrder: true);
    }

    [Fact]
    public async Task ARefusal_LeavesNothingOpen()
    {
        using var host = McpHost.Create();
        host.AnswerToolsWith(() => throw new ConflictException("being deleted"));
        foreach (var tool in Changing(host))
        {
            (await Call(host, tool.ProtocolTool.Name, McpHost.Required(tool, new("m1", "m2", "c1", "c2")))).GetProperty("structuredContent")
                .GetRawText().ShouldBe("""{"code":"conflict","detail":"being deleted"}""");
        }
    }

    // The store makes the change and fails afterwards, as a lost connection to a database would.
    [Fact]
    public async Task AChangeWhoseAnswerIsLost_IsMadeOnce()
    {
        var reached = 0;
        using var host = McpHost.Create(_ =>
        {
            Interlocked.Increment(ref reached);
            return Task.CompletedTask;
        });
        var damage = CorruptStore.AddTo(host);
        await host.SeedAll();
        var admin = host.Rest(AuthHost.Key("admin"));
        reached = 0;
        damage.Text = "not json";

        var error = (await Call(host, "conclusion_create", new()
        {
            ["workspace_id"] = "A", ["conclusions"] = Many(1, _ => new() { ["observer_id"] = "p1", ["observed_id"] = "p1", ["content"] = "made" }),
        })).GetProperty("structuredContent");

        damage.Text = null;
        reached.ShouldBe(1);
        error.GetProperty("detail").GetString()!.ShouldContain("The change may have been made");
        (await admin.ListConclusionsAsync("A", null, new(Reverse: true))).Items.Count(conclusion => conclusion.Content == "made").ShouldBe(1);
    }

    [Fact]
    public async Task ACancelledCall_MayHaveMadeItsChange()
    {
        var logs = new LogCapture();
        var generator = new BlockingGenerator();
        using var host = McpHost.Create(logs: logs);
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            collection.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(generator);
        };
        await host.SeedAll();
        logs.Entries.Clear();
        generator.Block = true;
        using var caller = new CancellationTokenSource();
        var call = Call(host, "conclusion_create", new()
        {
            ["workspace_id"] = "A", ["conclusions"] = Many(1, _ => new() { ["observer_id"] = "p1", ["observed_id"] = "p1", ["content"] = "made" }),
        }, caller.Token);
        await generator.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
        await generator.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // A caller who withdraws a call is no fault of the server's.
        for (var i = 0; i < 300 && !logs.Entries.Any(Ended); i++) await Task.Delay(100);
        logs.Entries.Any(Ended).ShouldBeTrue();
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
        (await host.Rest(AuthHost.Key("admin")).ListConclusionsAsync("A", null, new(Reverse: true))).Items
            .Count(conclusion => conclusion.Content == "made").ShouldBe(1);
        await using var mcp = await host.Connect(AuthHost.Key("admin"));
        mcp.ServerInstructions.ShouldNotBeNull().ShouldContain("A call that you cancel gives no result, and what it changes may have been changed all the same");

        static bool Ended(LogCapture.Entry entry) =>
            entry.Text.StartsWith("Request finished", StringComparison.Ordinal) && entry.Text.Contains(McpHost.Url, StringComparison.Ordinal);
    }

    private sealed class BlockingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly DeterministicEmbeddingGenerator _inner = new();
        internal bool Block { get; set; }
        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (Block)
            {
                Reached.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                finally
                {
                    Stopped.TrySetResult();
                }
            }

            return await _inner.GenerateAsync(values, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

        public void Dispose() => _inner.Dispose();
    }
}
