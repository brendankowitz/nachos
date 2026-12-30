using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-3 to INV-6, INV-8 and INV-12: what crosses between an <c>/mcp</c> request and the inner requests it makes.</summary>
public sealed class McpDispatchTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("/mcp")]
    [InlineData("/MCP")]
    [InlineData("/%6dcp")]
    [InlineData("/%6D%43p/")]
    [InlineData("/v3/../mcp")]
    [InlineData("/v3/%2e%2e/mcp")]
    [InlineData("/v3/x/%2E./.%2e/../mcp")]
    [InlineData("//mcp")]
    [InlineData("/v3x")]
    [InlineData("/health")]
    [InlineData("/")]
    public async Task InnerRequest_OutsideV3_IsRefused(string path)
    {
        using var host = McpHost.Create();
        using var inner = host.Inner(AuthHost.Key("admin"));
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await inner.Http.PostAsync(new Uri("http://localhost" + path), McpHost.Rpc("tools/list")));
    }

    [Theory]
    [InlineData("/v3/%252e%252e/mcp")]
    [InlineData("/v3/..%2fmcp")]
    [InlineData("/v3/..%5cmcp")]
    [InlineData("/v3//mcp")]
    public async Task InnerRequest_UnderV3_NeverResolvesToMcp(string path)
    {
        using var host = McpHost.Create();
        using var inner = host.Inner(AuthHost.Key("admin"));
        using var response = await inner.Http.PostAsync(new Uri("http://localhost" + path), McpHost.Rpc("tools/list"));
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ParallelCalls_KeepTheirOwnCredentialContextAndScope()
    {
        const int Count = 64;
        string[] identities = ["admin", "workspace", "other", "peer", "nonmember", "session", "wrong-session"];
        var contexts = new ConcurrentBag<HttpContext>();
        var scopes = new ConcurrentBag<IServiceProvider>();
        var arrived = 0;
        var measuring = false;
        var everyone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = McpHost.Create(async context =>
        {
            if (!measuring) return;
            contexts.Add(context);
            scopes.Add(context.RequestServices);
            // Holds every inner request until all are in flight, so any sharing would show.
            if (Interlocked.Increment(ref arrived) == Count) everyone.SetResult();
            await everyone.Task.WaitAsync(Patience);
        });
        await host.SeedAll();
        measuring = true;

        var results = await Task.WhenAll(Enumerable.Range(0, Count).Select(async i =>
        {
            var identity = identities[i % identities.Length];
            return (identity, (await host.Post(AuthHost.Key(identity), McpHost.CallContext())).Body);
        }));

        contexts.Distinct().Count().ShouldBe(Count);
        scopes.Distinct().Count().ShouldBe(Count);
        foreach (var (identity, body) in results)
        {
            var allowed = identity is "admin" or "workspace" or "peer" or "session";
            body.Contains("hello from p1", StringComparison.Ordinal).ShouldBe(allowed, identity);
            body.Contains("unauthorized", StringComparison.Ordinal).ShouldBe(!allowed, identity);
        }
    }

    [Fact]
    public async Task CancellingTheMcpRequest_CancelsTheInnerRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var measuring = false;
        using var host = McpHost.Create(async context =>
        {
            if (!measuring) return;
            entered.SetResult();
            try
            {
                await Task.Delay(Patience, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }
        });
        await host.SeedAll();
        measuring = true;
        using var caller = new CancellationTokenSource();

        var call = host.Post(AuthHost.Key("admin"), McpHost.CallContext(), ct: caller.Token);
        await entered.Task.WaitAsync(Patience);
        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(call);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CancellingAHandlerCall_IsACancellation_NotAnError()
    {
        using var caller = new CancellationTokenSource();
        using var host = McpHost.Create(async context =>
        {
            await caller.CancelAsync();
            context.RequestAborted.ThrowIfCancellationRequested();
        });
        using var inner = host.Inner(AuthHost.Key("admin"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/v3/workspaces/A/queue/status");
        await Should.ThrowAsync<OperationCanceledException>(() => inner.Handler.SendAsync(request, caller.Token));
    }

    [Fact]
    public async Task EachInnerRequest_HasItsOwnScope_DisposedAfterwards()
    {
        var scopes = new List<IServiceProvider>();
        using var host = McpHost.Create(context =>
        {
            scopes.Add(context.RequestServices);
            return Task.CompletedTask;
        });
        using var inner = host.Inner(AuthHost.Key("admin"));

        await inner.Client.GetOrCreateWorkspaceAsync("A");
        await inner.Client.GetQueueStatusAsync("A");

        scopes.Count.ShouldBe(2);
        scopes.Append(inner.Services).Distinct().Count().ShouldBe(3);
        foreach (var scope in scopes)
        {
            Should.Throw<ObjectDisposedException>(() => scope.GetService<McpCaller>());
        }
    }

    [Fact]
    public async Task OnlyTheCredentialAndTraceHeaders_Cross()
    {
        IHeaderDictionary? seen = null;
        using var host = McpHost.Create(context =>
        {
            seen = new HeaderDictionary(context.Request.Headers.ToDictionary(h => h.Key, h => h.Value));
            return Task.CompletedTask;
        });
        await host.SeedAll();
        var token = AuthHost.Key("workspace");
        const string Parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        await host.Post(token, McpHost.CallContext(), configure: request =>
        {
            request.Headers.Add("traceparent", Parent);
            request.Headers.Add("tracestate", "vendor=value");
            request.Headers.Add("Cookie", "a=b");
            request.Headers.Add("Idempotency-Key", "outer");
            request.Headers.Add("X-Forwarded-For", "203.0.113.1");
            request.Headers.Add("X-Other", "outer");
        });

        seen.ShouldNotBeNull().ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()).ShouldBe(new Dictionary<string, string>
        {
            ["host"] = "localhost",
            ["authorization"] = "Bearer " + token,
            ["traceparent"] = Parent,
            ["tracestate"] = "vendor=value",
        }, ignoreOrder: true);

        // What the client itself sets for a call does cross.
        using var inner = host.Inner(token);
        await inner.Client.CreateMessagesAsync("A", "s1", [new MessageCreate("another", "p1")], "chosen-key");
        seen["Idempotency-Key"].ToString().ShouldBe("chosen-key");
        seen.ContentType.ToString().ShouldStartWith("application/json");
        seen.ContentLength.ShouldNotBeNull().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task AScopeNoMcpRequestFilled_HasNoCredential()
    {
        using var host = McpHost.Create();
        await host.Seed();
        await host.Post(AuthHost.Key("admin"), McpHost.CallContext());
        using var filled = host.Inner(AuthHost.Key("admin"));
        await filled.Client.GetQueueStatusAsync("A");

        using var inner = host.Unfilled();
        await Should.ThrowAsync<AuthException>(() => inner.Client.GetQueueStatusAsync("A"));
    }

    [Fact]
    public async Task InnerRequest_KeepsTheChatBodyLimit()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        using var inner = host.Inner(AuthHost.Key("workspace"));
        var error = await Should.ThrowAsync<HttpRequestException>(() =>
            inner.Client.ChatAsync("A", "p1", new DialecticOptions(new string('q', 2 * 1024 * 1024))));
        error.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    // Kestrel's defaults; McpKestrelTests compares the first with a real server.
    [Theory]
    [InlineData(8_192, 0, HttpStatusCode.OK)]
    [InlineData(8_193, 0, HttpStatusCode.RequestUriTooLong)]
    [InlineData(100, 32_000, HttpStatusCode.OK)]
    [InlineData(100, 32_768, HttpStatusCode.RequestHeaderFieldsTooLarge)]
    public async Task InnerRequest_HasTheServersRequestLineAndHeaderLimits(int line, int header, HttpStatusCode expected)
    {
        var reached = 0;
        using var host = McpHost.Create(_ => { reached++; return Task.CompletedTask; });
        await host.SeedAll();
        using var inner = host.Inner(AuthHost.Key("workspace"));
        reached = 0;
        const string Path = "/v3/workspaces/A/queue/status?x=";
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "http://localhost" + Path + new string('x', line - Path.Length - "GET  HTTP/1.1\r\n".Length));
        request.Headers.Add("X-Long", new string('h', header));

        using var response = await inner.Handler.SendAsync(request, default);

        response.StatusCode.ShouldBe(expected);
        reached.ShouldBe(expected == HttpStatusCode.OK ? 1 : 0);
    }

    [Fact]
    public async Task InnerRequest_LeavesTheOuterContextInTheAccessor()
    {
        IHttpContextAccessor accessor = null!;
        HttpContext? during = null, inside = null;
        using var host = McpHost.Create(context =>
        {
            (during, inside) = (accessor.HttpContext, context);
            return Task.CompletedTask;
        });
        accessor = host.Services.GetRequiredService<IHttpContextAccessor>();
        var outer = accessor.HttpContext = new DefaultHttpContext();
        using var inner = host.Inner(AuthHost.Key("admin"));

        await inner.Client.GetOrCreateWorkspaceAsync("A");

        inside.ShouldNotBeNull().ShouldNotBeSameAs(outer);
        during.ShouldBeSameAs(outer);
        accessor.HttpContext.ShouldBeSameAs(outer);
    }

    [Theory]
    [InlineData(false, "internal")]
    [InlineData(true, "unavailable")]
    public async Task ServerFailures_ShowNoText_AndAreNotRetried(bool unavailable, string code)
    {
        const string Secret = "connection-string-in-an-exception";
        var calls = 0;
        var failing = false;
        using var host = McpHost.Create(_ =>
        {
            if (!failing) return Task.CompletedTask;
            calls++;
            throw unavailable ? new ServiceUnavailableException(Secret) : new InvalidOperationException(Secret);
        });
        await host.SeedAll();
        await using var mcp = await host.Connect(AuthHost.Key("admin"));
        failing = true;

        var result = await mcp.CallToolAsync("workspace_queue_status", new Dictionary<string, object?> { ["workspace_id"] = "A" });

        result.IsError.ShouldBe(true);
        result.StructuredContent!.Value.GetProperty("code").GetString().ShouldBe(code);
        var wire = JsonSerializer.Serialize(result);
        wire.ShouldNotContain(Secret);
        wire.ShouldNotContain("/v3/");
        calls.ShouldBe(1);
    }

    [Theory]
    [InlineData("""{"workspace_id":"A"}""")]
    [InlineData("""{"workspace_id":"A","session_id":"s1","tokens":"many"}""")]
    [InlineData("""{"workspace_id":"A","session_id":"s1","tokens":20001}""")]
    [InlineData("""{"workspace_id":"A","session_id":".."}""")]
    [InlineData("""{"workspace_id":"","session_id":"s1"}""")]
    [InlineData("""{"workspace_id":"A","session_id":"s\u00001"}""")]
    public async Task UnusableArguments_AreInvalid_AndNothingIsSent(string arguments)
    {
        var reached = 0;
        using var host = McpHost.Create(_ => { reached++; return Task.CompletedTask; });
        await host.SeedAll();
        reached = 0;

        var (_, _, body) = await host.Post(AuthHost.Key("admin"),
            McpHost.Rpc("tools/call", new { name = "session_get_context", arguments = JsonElement.Parse(arguments) }));

        body.ShouldContain("\"code\":\"invalid\"");
        body.ShouldNotContain("Exception");
        body.ShouldNotContain("System.");
        reached.ShouldBe(0);
    }

    [Fact]
    public async Task AnUnexpectedFailure_IsInternal_AndLoggedOnce()
    {
        const string Secret = "text-of-an-exception";
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        // Directly from the client the tools see: the real one replaces the text of a failure itself.
        host.AnswerToolsWith(() => throw new NotSupportedException(Secret, new AggregateException(Secret,
            new JsonException(Secret, new FormatException(Secret)), new TimeZoneNotFoundException(Secret))));
        await host.SeedAll();
        logs.Entries.Clear();

        var (_, _, body) = await host.Post(AuthHost.Key("admin"), McpHost.CallContext());

        body.ShouldContain("\"code\":\"internal\"");
        body.ShouldNotContain(Secret);
        logs.Entries.ShouldAllBe(entry => !entry.Text.Contains(Secret, StringComparison.Ordinal));
        var entry = logs.Entries.Where(entry => entry.Level >= LogLevel.Error).ShouldHaveSingleItem();
        entry.Text.ShouldContain("session_get_context");
        foreach (var type in new[] { typeof(NotSupportedException), typeof(AggregateException), typeof(JsonException), typeof(FormatException), typeof(TimeZoneNotFoundException) })
        {
            entry.Text.ShouldContain(type.FullName!);
        }

        // Where it was thrown.
        entry.Text.ShouldContain($"at {typeof(McpDispatchTests).FullName}.");
    }

    // INV-12, for every tool.
    [Fact]
    public async Task StoredJsonThatCannotBeRead_IsInternal_AndLoggedOnce()
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        var damage = CorruptStore.AddTo(host);
        var seeded = await host.SeedAll();
        // Those that delete come last: the others need what is there.
        foreach (var tool in host.Tools().OrderBy(tool => tool.ProtocolTool.Name.EndsWith("_delete", StringComparison.Ordinal)))
        {
            damage.Text = null;
            (await Call(tool)).ShouldNotContain("\"isError\":true");
            damage.Text = """{"stored-text":""";
            await ShouldFailOnce(logs, () => Call(tool), tool.ProtocolTool.Name);
        }

        async Task<string> Call(McpServerTool tool) => (await host.Post(AuthHost.Key("admin"), McpHost.Rpc("tools/call",
            new JsonObject { ["name"] = tool.ProtocolTool.Name, ["arguments"] = McpHost.Required(tool, seeded) }))).Body;
    }

    // Text that parses gets past the store. Ill-formed text fails when the route writes its answer, with a part of a long one
    // written already; a repeated member fails when the client reads the answer.
    [Theory]
    [InlineData("""{"stored-text":1,"stored-text":2}""", 0)]
    [InlineData("""{"stored-text":1,"stored-text":2}""", 30)]
    [InlineData("""{"stored-text":"\ud800"}""", 0)]
    [InlineData("""{"stored-text":"\ud800"}""", 30)]
    public async Task StoredJsonThatCannotBeUsed_IsInternal_AndLoggedOnce(string stored, int earlier)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        var damage = CorruptStore.AddTo(host);
        await host.SeedAll();
        await host.Store.Messages.AppendAsync("A", "s1", new([.. Enumerable.Range(0, earlier + 1).Select(_ =>
            new NewMessage("p1", string.Concat(Enumerable.Repeat("remembering ", 200)), 1, null, null))]), default);
        damage.Text = stored;

        await ShouldFailOnce(logs, async () => (await host.Post(AuthHost.Key("admin"), McpHost.Rpc("tools/call", new
        {
            name = "session_get_context", arguments = new { workspace_id = "A", session_id = "s1", tokens = 20_000 },
        }))).Body, "session_get_context");
    }

    private static async Task ShouldFailOnce(LogCapture logs, Func<Task<string>> call, string because)
    {
        logs.Entries.Clear();
        var body = await call();
        body.ShouldContain("\"code\":\"internal\"", Case.Sensitive, because);
        body.ShouldNotContain("stored-text", Case.Sensitive, because);
        logs.Entries.Where(entry => entry.Level >= LogLevel.Error).ShouldHaveSingleItem(because);
    }
}
