using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary><c>nachos mcp</c> as a user's MCP client starts it, against the real API on a real port with real keys.</summary>
public sealed class McpStdioTests
{
    private static readonly string[] SwitchedTools = ["session_delete", "conclusion_delete", "workspace_schedule_dream"];

    private static async Task<(AuthHost Host, McpHost.Seeded Seeded)> Listen(
        Func<Microsoft.AspNetCore.Http.HttpContext, Task>? probe = null, Action<IConfigurationBuilder>? switches = null)
    {
        var host = McpHost.Create(probe);
        if (switches is not null) host.ConfigurationOverride = switches;
        host.UseKestrel(0);
        host.StartServer();
        return (host, await host.SeedAll());
    }

    private static string Url(AuthHost host) => host.Http.BaseAddress!.ToString();

    private static async Task<JsonElement> OverHttp(AuthHost host, string identity, string method, object parameters)
    {
        var (_, _, body) = await host.Post(AuthHost.Key(identity), McpHost.Rpc(method, parameters));
        return JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]);
    }

    private static void ShouldBeProtocolOnly(string output)
    {
        output.ShouldNotBeEmpty();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var message = JsonDocument.Parse(line);
            message.RootElement.GetProperty("jsonrpc").GetString().ShouldBe("2.0", line);
        }
    }

    // INV-20: names, texts, schemas, annotations and instructions, whichever tools are switched on.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheTools_AreThoseOfTheHttpEndpoint_WithTheSameSwitches(bool deletes, bool dreams)
    {
        var (host, _) = await Listen(switches: McpHost.Switches(deletes ? "true" : null, dreams ? "true" : null));
        using var api = host;
        await using var server = StdioServer.Start(Url(host), AuthHost.Key("admin"), null,
            [.. deletes ? ["--enable-deletes"] : Array.Empty<string>(), .. dreams ? ["--enable-dreams"] : Array.Empty<string>()]);
        var initialized = await server.Initialize();

        var tools = Tools(await server.Request("tools/list"));
        var expected = Tools(await OverHttp(host, "admin", "tools/list", new { }));
        tools.ShouldBe(expected);
        tools.ContainsKey("session_delete").ShouldBe(deletes);
        tools.ContainsKey("conclusion_delete").ShouldBe(deletes);
        tools.ContainsKey("workspace_schedule_dream").ShouldBe(dreams);

        var overHttp = (await OverHttp(host, "admin", "initialize", new
        {
            protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "test", version = "1" },
        })).GetProperty("result");
        initialized.GetProperty("instructions").GetString().ShouldBe(overHttp.GetProperty("instructions").GetString());
        initialized.GetProperty("serverInfo").GetRawText().ShouldBe(overHttp.GetProperty("serverInfo").GetRawText());

        var unknown = await Refusal("no_such_tool");
        unknown.ShouldContain("no_such_tool");
        foreach (var absent in SwitchedTools.Where(name => !tools.ContainsKey(name)))
        {
            (await Refusal(absent)).ShouldBe(unknown.Replace("no_such_tool", absent, StringComparison.Ordinal));
        }

        async Task<string> Refusal(string tool) => (await server.Request("tools/call", new()
        {
            ["name"] = tool, ["arguments"] = new JsonObject { ["workspace_id"] = "A" },
        })).GetProperty("error").GetRawText();

        static SortedDictionary<string, string> Tools(JsonElement answer) => new(answer.GetProperty("result").GetProperty("tools")
            .EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!, tool => tool.GetRawText()), StringComparer.Ordinal);
    }

    // INV-17 to INV-19 and INV-21, at the level that logs the most.
    [Fact]
    public async Task Calls_GoToTheRestApiWithTheCallersKey_AndLeaveNoTextOutsideTheirResults()
    {
        var seen = new ConcurrentQueue<string>();
        var (host, seeded) = await Listen(context =>
        {
            seen.Enqueue($"{context.Request.Method} {context.Request.Path} {context.Request.Headers.Authorization}");
            return Task.CompletedTask;
        });
        using var api = host;
        var key = AuthHost.Key("session");
        await using var server = StdioServer.Start(Url(host), key, "Trace");
        await server.Initialize();
        seen.Clear();

        var read = new JsonObject { ["workspace_id"] = "A", ["session_id"] = "s1", ["message_id"] = seeded.Message1 };
        var message = await server.Call("message_get", read);
        message.GetRawText().ShouldContain("hello from p1");
        seen.ShouldHaveSingleItem().ShouldBe($"GET /v3/workspaces/A/sessions/s1/messages/{seeded.Message1} Bearer {key}");
        message.GetProperty("structuredContent").GetRawText().ShouldBe((await OverHttp(host, "session", "tools/call", new { name = "message_get", arguments = read }))
            .GetProperty("result").GetProperty("structuredContent").GetRawText());

        // Another time zone than the API's: the same words must be the same moment.
        var added = await server.Call("message_add", new()
        {
            ["workspace_id"] = "A", ["session_id"] = "s1",
            ["messages"] = new JsonArray(new JsonObject { ["peer_id"] = "p1", ["content"] = "typed-by-the-user", ["created_at"] = "2020-01-02T12:00:00" }),
        });
        added.GetProperty("isError").GetBoolean().ShouldBeFalse(added.ToString());
        var stored = (await host.Rest(AuthHost.Key("admin")).ListMessagesAsync("A", "s1", null, new(Reverse: true))).Items[0];
        stored.Content.ShouldBe("typed-by-the-user");
        stored.CreatedAt.ShouldBe(new DateTimeOffset(2020, 1, 2, 12, 0, 0, TimeSpan.Zero));

        var missing = await server.Call("message_get", new() { ["workspace_id"] = "A", ["session_id"] = "s1", ["message_id"] = "no-such-message" });
        missing.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("not_found");
        // The API's decision, not this host's: the key is for s1.
        var other = await server.Call("message_list", new() { ["workspace_id"] = "A", ["session_id"] = "s2" });
        other.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("unauthorized");

        // What the client writes wrongly neither ends the server nor shows up in a log.
        foreach (var line in new[]
        {
            "typed-by-the-user", """{"typed-by-the-user":""",
            """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"peer_list","name":"typed-by-the-user"}}""",
            """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"name":"peer_list","arguments":{"\ud800typed-by-the-user":1}}}""",
            """{"jsonrpc":"2.0","id":903,"method":"typed-by-the-user\ud800"}""",
            """{"jsonrpc":"2.0","id":"typed-by-the-user\ud800","method":"ping"}""",
        })
        {
            await server.Line(line);
        }

        (await server.Request("ping")).TryGetProperty("result", out _).ShouldBeTrue();

        if (OperatingSystem.IsLinux())
        {
            // INV-17: what a database would need is not even loaded.
            var loaded = await File.ReadAllTextAsync($"/proc/{server.Id}/maps");
            loaded.ShouldContain("Nachos.Client.dll");
            loaded.ShouldNotContain("Microsoft.Data.SqlClient.dll");
        }

        await server.CloseInput();
        (await server.Exit()).ShouldBe(0, server.Error);
        ShouldBeProtocolOnly(server.Output);
        server.Error.ShouldContain("Debug: ModelContextProtocol");
        foreach (var text in new[] { key, "typed-by-the-user", "hello from p1", "seeded-value", seeded.Message1, "no-such-message" })
        {
            server.Error.ShouldNotContain(text);
        }

        server.Output.ShouldNotContain(key);
    }

    // The tools say that a call of over 2 MiB can be refused. That is the limit of /mcp, which this host does not go through.
    [Fact]
    public async Task ABatchLargerThanTheHttpEndpointTakes_IsStored()
    {
        var (host, _) = await Listen();
        using var api = host;
        await using var server = StdioServer.Start(Url(host), AuthHost.Key("admin"));
        await server.Initialize();
        var text = string.Concat(Enumerable.Repeat("tea ", 6_250));
        var messages = new JsonArray([.. Enumerable.Range(0, 100).Select(_ => new JsonObject { ["peer_id"] = "p1", ["content"] = text })]);

        var result = await server.Call("message_add", new() { ["workspace_id"] = "A", ["session_id"] = "s1", ["messages"] = messages });

        messages.ToJsonString().Length.ShouldBeGreaterThan(Nachos.Api.Mcp.McpGate.MaxBodyBytes);
        result.GetProperty("structuredContent").GetProperty("messages").GetArrayLength().ShouldBe(100, result.ToString());
    }

    [Fact]
    public async Task AKeyThatTheServerRefuses_IsUnauthorized()
    {
        var (host, _) = await Listen();
        using var api = host;
        // Well formed, and signed with another secret.
        var key = AuthHost.Key("admin")[..^6] + "AAAAAA";
        await using var server = StdioServer.Start(Url(host), key, "Trace");
        await server.Initialize();

        var result = await server.Call("peer_list", new() { ["workspace_id"] = "A" });

        result.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("unauthorized");
        (server.Output + server.Error).ShouldNotContain(key);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    // Which .NET takes for localhost, so the request never leaves this machine.
    [InlineData("loopback")]
    public async Task AServerOnThisMachine_IsReachedWithoutAProxy(string name)
    {
        var (host, _) = await Listen();
        using var api = host;
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}";
        await using var server = StdioServer.StartIn($"http://{name}:{host.Http.BaseAddress!.Port}", AuthHost.Key("admin"),
            new Dictionary<string, string?> { ["http_proxy"] = address, ["all_proxy"] = address });
        await server.Initialize();

        var call = server.Call("peer_list", new() { ["workspace_id"] = "A" });
        using var stop = new CancellationTokenSource();
        var throughProxy = proxy.AcceptTcpClientAsync(stop.Token).AsTask();

        (await Task.WhenAny(call, throughProxy)).ShouldBe(call);
        (await call).GetProperty("isError").GetBoolean().ShouldBeFalse();
        await stop.CancelAsync();
    }

    [Fact]
    public async Task AServerOnAnotherMachine_IsReachedThroughTheProxy()
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        await using var server = StdioServer.StartIn("http://nachos.example", "a-good-key",
            new Dictionary<string, string?> { ["http_proxy"] = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}" });
        await server.Initialize();
        await server.Line("""{"jsonrpc":"2.0","id":900,"method":"tools/call","params":{"name":"peer_list","arguments":{"workspace_id":"A"}}}""");

        using var connection = await proxy.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromMinutes(1));
        using var request = new StreamReader(connection.GetStream());

        (await request.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1))).ShouldStartWith("POST http://nachos.example/v3/workspaces/A/peers/list");
    }

    [Fact]
    public async Task WithoutAKey_ItSaysSoOnce_AndTheServerDecides()
    {
        var (host, _) = await Listen();
        using var api = host;
        await using var server = StdioServer.Start(Url(host), null);
        await server.Initialize();

        var result = await server.Call("peer_list", new() { ["workspace_id"] = "A" });

        result.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("unauthorized");
        await server.CloseInput();
        (await server.Exit()).ShouldBe(0);
        server.Error.Trim().ShouldBe("warning: NACHOS_API_KEY is not set, so requests carry no key. Only a server without authentication accepts them.");
    }

    [Fact]
    public async Task AServerThatIsDown_IsAnUnavailableToolResult_AndTheProcessGoesOn()
    {
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((IPEndPoint)free.LocalEndpoint).Port;
        }

        await using var server = StdioServer.Start($"http://127.0.0.1:{port}", AuthHost.Key("admin"));
        await server.Initialize();
        (await server.Request("tools/list")).GetProperty("result").GetProperty("tools").GetArrayLength().ShouldBeGreaterThan(0);

        var read = (await server.Call("peer_list", new() { ["workspace_id"] = "A" })).GetProperty("structuredContent");
        var write = (await server.Call("peer_create", new() { ["workspace_id"] = "A", ["peer_id"] = "p9" })).GetProperty("structuredContent");

        read.GetRawText().ShouldBe("""{"code":"unavailable","detail":"Nachos could not be reached, or its answer was lost. Try again later."}""");
        write.GetProperty("code").GetString().ShouldBe("unavailable");
        write.GetProperty("detail").GetString()!.ShouldContain("The change may have been made all the same. peer_list shows whether the peer exists.");
        (await server.Request("ping")).TryGetProperty("result", out _).ShouldBeTrue();
        await server.CloseInput();
        (await server.Exit()).ShouldBe(0);
        // The user learns the kind of failure, and nothing else is logged at the default level.
        server.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ShouldBe(
        [
            "Warning: Nachos.Mcp.ToolErrors: The MCP tool peer_list got no answer from Nachos: ConnectionError, status (null).",
            "Warning: Nachos.Mcp.ToolErrors: The MCP tool peer_create got no answer from Nachos: ConnectionError, status (null).",
        ]);
        server.Output.ShouldNotContain($"{port}");
    }

    public static TheoryData<string> Endings => OperatingSystem.IsWindows() ? new("input") : new("input", "TERM", "INT");

    // A client that is gone must not leave a process behind that waits for an answer.
    [Theory]
    [MemberData(nameof(Endings))]
    public async Task ItEndsCleanly_AlsoWhileACallRuns(string how)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var server = StdioServer.Start($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}", AuthHost.Key("admin"));
        await server.Initialize();
        await server.Line("""{"jsonrpc":"2.0","id":900,"method":"tools/call","params":{"name":"peer_chat","arguments":{"workspace_id":"A","peer_id":"p1","query":"tea?"}}}""");
        using var running = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromMinutes(1));

        if (how == "input") await server.CloseInput();
        else await server.Signal(how);

        // Well below the time that any call is given.
        (await server.Exit(TimeSpan.FromSeconds(25))).ShouldBe(0, server.Error);
        server.Error.ShouldNotContain("error:");
        ShouldBeProtocolOnly(server.Output);
    }

    // Each line is many times what a pipe holds, so no write ends at once.
    [Fact]
    public async Task RequestsMadeTogether_AreEachWrittenWhole()
    {
        await using var server = StdioServer.Start("http://127.0.0.1:9", "a-good-key");
        await server.Initialize();
        JsonObject Large() => new() { ["_meta"] = new JsonObject { ["text"] = new string('x', 500_000) } };

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => server.Request("ping", Large())));

        foreach (var answer in answers) answer.TryGetProperty("result", out var _).ShouldBeTrue(answer.ToString());

        var last = server.Line(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/other", ["params"] = Large() }.ToJsonString());
        await server.CloseInput();
        await last;
        (await server.Exit()).ShouldBe(0, server.Error);
    }

    // The answers fill the pipe, so one of them can never be written to the end.
    [Theory]
    [InlineData("input")]
    [InlineData("TERM")]
    public async Task ItEnds_AlsoWhenItsAnswersAreNotRead(string how)
    {
        if (how == "TERM" && OperatingSystem.IsWindows()) return;
        await using var server = StdioServer.StartIn("http://127.0.0.1:9", "a-good-key", new Dictionary<string, string?>(), readError: false);
        await server.Initialize();
        await server.StopReadingOutput();
        for (var id = 900; id < 920; id++)
        {
            await server.Line($$"""{"jsonrpc":"2.0","id":{{id}},"method":"tools/list"}""");
        }

        // Until the pipe is full.
        await Task.Delay(TimeSpan.FromSeconds(1));
        if (how == "input") await server.CloseInput();
        else await server.Signal(how);

        (await server.Exit(TimeSpan.FromSeconds(25))).ShouldBe(0);
    }

    // Not on Windows, which does not tell a process that waits.
    [Fact]
    public async Task ItEnds_WhenItsOutputIsClosed_ThoughItsInputIsOpen()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var server = StdioServer.StartIn("http://127.0.0.1:9", "a-good-key", new Dictionary<string, string?>(), readError: false);
        await server.Initialize();

        await server.CloseOutput();

        (await server.Exit(TimeSpan.FromSeconds(25))).ShouldBe(0);
    }

    [Theory]
    [InlineData("a key with spaces", "http://127.0.0.1:9", null, "error: The key in NACHOS_API_KEY cannot be used. ApiKey must be non-empty printable ASCII without whitespace.")]
    [InlineData("caf\u00e9-key", "http://127.0.0.1:9", null, "error: The key in NACHOS_API_KEY cannot be used. ApiKey must be non-empty printable ASCII without whitespace.")]
    [InlineData("a-good-key", "http://127.0.0.1:9", "Loud", "error: Logging__LogLevel__Default must be one of: Trace, Debug, Information, Warning, Error, Critical, None.")]
    [InlineData("a-good-key", "http://user:a-good-key@127.0.0.1:9", null, "--server must be an absolute http or https URL without a user name, password, query or fragment.")]
    public async Task WhatCannotWork_EndsBeforeAnyProtocolOutput(string key, string url, string? level, string expected)
    {
        await using var server = StdioServer.Start(url, key, level);

        (await server.Exit()).ShouldBe(1);

        server.Output.ShouldBeEmpty();
        server.Error.Split('\n')[0].Trim().ShouldBe(expected);
        server.Error.ShouldNotContain(key);
    }

    [Theory]
    [InlineData("http://nachos.example", true)]
    [InlineData("https://nachos.example", false)]
    [InlineData("http://loopback.example", true)]
    [InlineData("http://localhost.example", true)]
    [InlineData("http://128.0.0.1", true)]
    [InlineData("http://[::ffff:128.0.0.1]", true)]
    [InlineData("http://localhost:9", false)]
    [InlineData("http://loopback:9", false)]
    [InlineData("http://LocalHost:9", false)]
    [InlineData("http://127.0.0.1:9", false)]
    [InlineData("http://127.255.255.254:9", false)]
    [InlineData("http://[::1]:9", false)]
    [InlineData("http://[::ffff:127.0.0.1]:9", false)]
    [InlineData("http://[::ffff:127.1.2.3]:9", false)]
    public async Task OnlyPlainHttpToAnotherMachine_IsWarnedOf_AndNothingIsContactedAtTheStart(string url, bool warned)
    {
        await using var server = StdioServer.Start(url, "a-good-key");
        await server.Initialize();
        await server.CloseInput();

        (await server.Exit()).ShouldBe(0);

        server.Error.Trim().ShouldBe(warned
            ? "warning: --server is an http URL of another machine, so the key and all data travel unencrypted. Use https."
            : "");
    }
}
