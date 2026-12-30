using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Api.Auth;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Core.Keys;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-1 and INV-8: a tool call has exactly the outcome of its REST request, for every kind of credential.</summary>
public sealed partial class McpMatrixTests
{
    [Theory]
    [InlineData("admin")]
    [InlineData("workspace")]
    [InlineData("other")]
    [InlineData("peer")]
    [InlineData("scoped-admin")]
    [InlineData("nonmember")]
    [InlineData("session")]
    [InlineData("wrong-session")]
    public async Task EveryCall_MatchesRest_UnderAKey(string identity)
    {
        using var host = McpHost.Create();
        await AssertMatchesRest(host, await host.SeedAll(), AuthHost.Key(identity), identity);
    }

    /// <summary>An Entra token has the same outcomes as the key it corresponds to.</summary>
    [Theory]
    [InlineData("Nachos.Admin", null, "admin")]
    [InlineData("Nachos.Workspace", "A", "workspace")]
    [InlineData("Nachos.Workspace", "B", "other")]
    public async Task EveryCall_MatchesRest_UnderAnEntraToken(string role, string? workspace, string identity)
    {
        using var entra = new OfflineEntra();
        using var host = McpHost.Create(entra: entra);
        var seeded = await host.SeedAll();
        if (workspace is not null)
        {
            await host.Store.Grants.AddAsync(new("object-id", workspace, GrantRoles.Workspace), default);
        }

        await AssertMatchesRest(host, seeded, entra.Token(role), identity);
    }

    private static async Task AssertMatchesRest(AuthHost host, McpHost.Seeded seeded, string token, string identity)
    {
        await using var mcp = await host.Connect(token);
        var offered = (await mcp.ListToolsAsync()).Select(tool => tool.Name).ToHashSet();
        // Exactly the tools that work for some ids. What is offered looks at no grant, so a key of another workspace sees the same.
        var kind = identity == "other" ? "workspace" : identity;
        offered.ShouldBe(Calls.Concat(Writes).Where(call => call.Allowed.Contains(kind)).Select(call => call.Tool).Distinct(), ignoreOrder: true);
        foreach (var call in Calls)
        {
            var arguments = JsonNode.Parse(seeded.Fill(call.Arguments))!.AsObject();
            var name = $"{call.Tool} {arguments.ToJsonString()}";
            var answers = new List<JsonElement>();
            var status = HttpStatusCode.OK;
            foreach (var request in call.Requests)
            {
                (status, var answer) = await Send(host, token, request.Method, seeded.Fill(request.Path), request.Body is { } body ? seeded.Fill(body) : null);
                answers.Add(answer);
                if (status != HttpStatusCode.OK) break;
            }

            (status == HttpStatusCode.OK).ShouldBe(call.Allowed.Contains(identity), $"{name}: {status}");
            var wire = arguments.ToDictionary(argument => argument.Key, argument => (object?)argument.Value);
            if (!offered.Contains(call.Tool))
            {
                status.ShouldBe(HttpStatusCode.Unauthorized, $"{name} is allowed over REST but its tool is hidden");
                await Should.ThrowAsync<McpProtocolException>(async () => await mcp.CallToolAsync(call.Tool, wire));
                continue;
            }

            var result = await mcp.CallToolAsync(call.Tool, wire);
            var tool = result.StructuredContent!.Value;
            if (status == HttpStatusCode.OK)
            {
                result.IsError.ShouldNotBe(true, name + tool);
                var expected = JsonSerializer.SerializeToElement(Counterparts[call.Tool]([.. answers], arguments));
                JsonElement.DeepEquals(tool, expected).ShouldBeTrue($"{name}\n{tool}\n{expected}");
                continue;
            }

            result.IsError.ShouldBe(true, name);
            tool.GetProperty("code").GetString().ShouldBe(status switch
            {
                HttpStatusCode.Unauthorized => "unauthorized",
                HttpStatusCode.NotFound => "not_found",
                HttpStatusCode.UnprocessableEntity => "invalid",
                _ => throw new InvalidOperationException($"{name}: {status}"),
            }, name);
            var detail = answers[^1].GetProperty("detail");
            tool.GetProperty("detail").GetString()!.ShouldContain(
                detail.ValueKind == JsonValueKind.String ? detail.GetString()! : detail[0].GetProperty("msg").GetString()!, Case.Sensitive, name);
        }
    }

    [Fact]
    public void EveryRegisteredTool_HasARestCounterpartAndACallHere()
    {
        using var host = McpHost.Create();
        string[] tools = [.. host.Tools().Select(tool => tool.ProtocolTool.Name)];
        Counterparts.Keys.ShouldBe(tools, ignoreOrder: true);
        Calls.Concat(Writes).Select(call => call.Tool).Distinct().ShouldBe(tools, ignoreOrder: true);
        foreach (var tool in host.Tools())
        {
            // The requests of the calls are those of the routes the tool declares, one of each.
            var routes = tool.Metadata.OfType<RestRouteAttribute>().ToArray();
            foreach (var call in Calls.Concat(Writes).Where(call => call.Tool == tool.ProtocolTool.Name))
            {
                call.Requests.Length.ShouldBe(routes.Length, call.Arguments);
                foreach (var (request, route) in call.Requests.Zip(routes))
                {
                    request.Method.ShouldBe(route.Method, call.Arguments);
                    Regex.IsMatch(request.Path.Split('?')[0], $"^{Regex.Replace(route.Template, @"\{\w+\}", "[^/]+")}$").ShouldBeTrue(request.Path + " " + route.Template);
                }
            }
        }
    }

    [Fact]
    public async Task TheSummary_MatchesRest_AndCanBeLeftOut()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        await host.SeedSummary("what was said before");
        var token = AuthHost.Key("session");
        await using var mcp = await host.Connect(token);

        foreach (var (query, summary) in new (string, bool?)[] { ("", null), ("&summary=true", true), ("&summary=false", false) })
        {
            var (_, rest) = await Get(host, token, "/v3/workspaces/A/sessions/s1/context?tokens=4000" + query);
            var tool = (await mcp.CallToolAsync("session_get_context", new Dictionary<string, object?>
            {
                ["workspace_id"] = "A", ["session_id"] = "s1", ["summary"] = summary,
            })).StructuredContent!.Value.GetProperty("summary");

            JsonElement.DeepEquals(tool, rest.GetProperty("summary")).ShouldBeTrue(tool.ToString());
            tool.ToString().Contains("what was said before", StringComparison.Ordinal).ShouldBe(summary != false);
        }
    }

    private static Task<(HttpStatusCode, JsonElement)> Get(AuthHost host, string? token, string path) => Send(host, token, "GET", path, null);

    private static async Task<(HttpStatusCode, JsonElement)> Send(
        AuthHost host, string? token, string method, string path, string? body, string? key = null)
    {
        using var request = new HttpRequestMessage(new(method), path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        using var response = await host.Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 ? JsonElement.Parse(text) : default);
    }

    /// <summary>The handler itself, also for what no tool does: a body, a write, and authorization that reads the body.</summary>
    [Theory]
    [InlineData("admin")]
    [InlineData("workspace")]
    [InlineData("other")]
    [InlineData("peer")]
    [InlineData("nonmember")]
    [InlineData("session")]
    [InlineData("wrong-session")]
    [InlineData("invalid")]
    [InlineData("none")]
    public async Task Handler_MatchesRest_ForBodiesWritesAndChat(string identity)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var token = identity switch { "none" => null, "invalid" => "invalid", _ => AuthHost.Key(identity) };
        var rest = host.Rest(token);
        using var inner = host.Inner(token);
        (string Name, Func<INachosClient, Task<object?>> Run, string[] Allowed)[] calls =
        [
            ("list s1", async c => Ids(await c.ListMessagesAsync("A", "s1", null, new PageRequest())), ["admin", "workspace", "peer", "session"]),
            ("list s2", async c => Ids(await c.ListMessagesAsync("A", "s2", null, new PageRequest())), ["admin", "workspace", "nonmember", "wrong-session"]),
            ("delete a missing session", async c => { await c.DeleteSessionAsync("A", "missing"); return null; }, []),
            ("chat in a member session", async c => (await c.ChatAsync("A", "p1", new DialecticOptions("q", SessionId: "s1"))).Content,
                ["admin", "workspace", "peer"]),
            ("chat in a non-member session", async c => (await c.ChatAsync("A", "p1", new DialecticOptions("q", SessionId: "s2"))).Content,
                ["admin", "workspace"]),
        ];
        foreach (var (name, run, allowed) in calls)
        {
            var expected = await Outcome(run, rest);
            (await Outcome(run, inner.Client)).ShouldBe(expected, name);
            expected.StartsWith("ok", StringComparison.Ordinal).ShouldBe(allowed.Contains(identity), $"{name}: {expected}");
        }

        (await Outcome(calls[2].Run, inner.Client)).ShouldStartWith(identity is "admin" or "workspace" ? "NotFoundException" : "AuthException");

        static string Ids(Page<Message> page) => string.Join(',', page.Items.Select(message => message.Id));
        static async Task<string> Outcome(Func<INachosClient, Task<object?>> run, INachosClient client)
        {
            try { return "ok " + await run(client); }
            catch (Exception error) { return error.GetType().Name + " " + error.Message; }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("a.b.c")]
    public async Task WithoutAValidCredential_EveryRequestIsTheRest401(string? token)
    {
        using var host = McpHost.Create();
        await host.Seed();
        var (_, rest) = await Get(host, token, "/v3/workspaces/A/queue/status");
        foreach (var url in new[] { "/mcp", "/MCP", "/%6dcp", "/mcp/", "/mcp/other" })
        {
            foreach (var content in new[] { McpHost.Rpc("tools/list"), McpHost.Rpc("initialize"), McpHost.CallContext(), new StringContent("not json") })
            {
                var (status, _, body) = await host.Post(token, content, url);
                status.ShouldBe(HttpStatusCode.Unauthorized, url);
                body.ShouldBe(rest.GetRawText());
            }
        }

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, McpHost.Url);
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            using var response = await host.Http.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    [Theory]
    [InlineData("/mcp")]
    [InlineData("/MCP/")]
    public async Task AnExpiredKey_IsA401(string url)
    {
        using var host = McpHost.Create();
        string Expiring(double minutes) => new HmacKeyIssuer(Options.Create(AuthHost.Ring), TimeProvider.System)
            .Issue(new(true, null, null, null, DateTimeOffset.UtcNow.AddMinutes(minutes)));

        (await host.Post(Expiring(-1), McpHost.Rpc("tools/list"), url)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.Post(Expiring(5), McpHost.Rpc("tools/list"), url)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ParallelLists_EachGetTheirOwnTools()
    {
        string[] Works(string identity) => [.. Calls.Concat(Writes).Where(call => call.Allowed.Contains(identity)).Select(call => call.Tool).Distinct()];
        (string Identity, string[] Tools)[] callers = [("admin", Works("admin")), ("peer", Works("peer")), ("session", Works("session")),
            ("other", Works("workspace")), ("nonmember", Works("nonmember"))];
        callers.Select(caller => caller.Tools.Length).Distinct().Count().ShouldBe(3);
        using var host = McpHost.Create();
        _ = host.Http;

        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => callers[i % callers.Length]).Select(async caller =>
        {
            var body = (await host.Post(AuthHost.Key(caller.Identity), McpHost.Rpc("tools/list"))).Body;
            var answer = JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]);
            answer.GetProperty("result").GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString())
                .ShouldBe(caller.Tools, ignoreOrder: true, caller.Identity);
        }));
    }

    /// <summary>Over the whole route table (whose levels <see cref="ScopeMatrixTests"/> checks against the host), not only today's tools.</summary>
    [Fact]
    public void Visibility_IsExactlyWhatTheKeyTypeCouldEverBeAllowed()
    {
        NachosPrincipal workspace = new("t", false, ["A"]), everyWorkspace = new("t", false, [], allWorkspaces: true),
            peer = new("t", false, ["A"], peer: "p1"), session = new("t", false, ["A"], session: "s1"), admin = new("t", true, []);
        foreach (var route in ScopeMatrixTests.AllRoutes())
        {
            bool Visible(NachosPrincipal principal) => RouteVisibility.CouldAllow(principal, route.Method, route.Template);
            var name = route.Method + " " + route.Template;
            Visible(admin).ShouldBeTrue(name);
            Visible(workspace).ShouldBe(route.Level != "admin", name);
            Visible(everyWorkspace).ShouldBe(route.Level != "admin", name);
            Visible(peer).ShouldBe(route.Level is "peer" or "member", name);
            Visible(session).ShouldBe(route.Level is "session" or "member", name);
        }
    }

    [Theory]
    [InlineData("SessionThenWorkspace", true, false, false)]
    [InlineData("WorkspaceThenSession", true, false, false)]
    [InlineData("TwoSessionRoutes", true, true, true)]
    public void AToolWithSeveralRoutes_IsOfferedOnlyWhenEachCouldBeAllowed(string method, bool workspace, bool peer, bool session)
    {
        var tool = McpServerTool.Create(typeof(SeveralRoutes).GetMethod(method)!, (object?)null);

        McpEndpoint.CouldAllow(new("t", true, []), tool).ShouldBeTrue();
        McpEndpoint.CouldAllow(new("t", false, ["A"]), tool).ShouldBe(workspace);
        McpEndpoint.CouldAllow(new("t", false, ["A"], peer: "p1"), tool).ShouldBe(peer);
        McpEndpoint.CouldAllow(new("t", false, ["A"], session: "s1"), tool).ShouldBe(session);
    }

    [Fact]
    public void AToolWithoutARoute_IsAFailure() => Should.Throw<InvalidOperationException>(() =>
        McpEndpoint.CouldAllow(new("t", true, []), McpServerTool.Create(typeof(SeveralRoutes).GetMethod("None")!, (object?)null)));

    private static class SeveralRoutes
    {
        [RestRoute("POST", ScopeMatrixTests.M + "/list"), RestRoute("POST", ScopeMatrixTests.W + "/peers/list")]
        public static void SessionThenWorkspace() { }

        [RestRoute("POST", ScopeMatrixTests.W + "/peers/list"), RestRoute("POST", ScopeMatrixTests.M + "/list")]
        public static void WorkspaceThenSession() { }

        [RestRoute("POST", ScopeMatrixTests.M + "/list"), RestRoute("GET", ScopeMatrixTests.S + "/peers")]
        public static void TwoSessionRoutes() { }

        public static void None() { }
    }

    // The POST routes that only read.
    private static readonly string[] Reads = ["list", "search", "query", "representation", "chat", "peers/{peer_id}/sessions"];

    /// <summary>For the tools that change something: whether they can remove or replace what is stored, and whether a repeated call changes nothing more.</summary>
    private static readonly Dictionary<string, (bool Destructive, bool Idempotent)> Changing = new()
    {
        ["peer_create"] = (false, true),
        ["peer_set_card"] = (true, true),
        ["session_create"] = (false, true),
        ["session_add_peers"] = (false, true),
        ["session_remove_peers"] = (true, true),
        ["message_add"] = (false, false),
        ["conclusion_create"] = (false, false),
        ["session_delete"] = (true, true),
        ["conclusion_delete"] = (true, true),
        ["workspace_schedule_dream"] = (true, false),
    };

    [Fact]
    public void EveryTool_DeclaresAMappedRoute_AndSaysWhetherItChangesAnything()
    {
        using var host = McpHost.Create();
        _ = host.Http;
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => m + " " + e.RoutePattern.RawText))
            .ToHashSet();
        var tools = host.Tools();
        foreach (var tool in tools)
        {
            var name = tool.ProtocolTool.Name;
            var changes = Changing.TryGetValue(name, out var change);
            foreach (var route in tool.Metadata.OfType<RestRouteAttribute>())
            {
                routes.ShouldContain(route.Method + " " + route.Template);
                (route.Method == "GET" || route.Method == "POST" && Reads.Any(read => route.Template.EndsWith("/" + read, StringComparison.Ordinal)))
                    .ShouldBe(!changes, name);
            }

            var hints = tool.ProtocolTool.Annotations.ShouldNotBeNull();
            // Each run of the model may answer differently.
            (hints.ReadOnlyHint, hints.DestructiveHint, hints.IdempotentHint, hints.OpenWorldHint).ShouldBe(
                changes ? (false, change.Destructive, change.Idempotent, false) : (true, false, name != "peer_chat", false), name);
        }

        Changing.Keys.ShouldBeSubsetOf(tools.Select(tool => tool.ProtocolTool.Name));

        var tokens = tools.Single(tool => tool.ProtocolTool.Name == "session_get_context").ProtocolTool.InputSchema
            .GetProperty("properties").GetProperty("tokens");
        (tokens.GetProperty("default").GetInt32(), tokens.GetProperty("maximum").GetInt32()).ShouldBe((4_000, 20_000));
    }
}
