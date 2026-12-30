using System.Net;
using System.Text.Json;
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
public sealed class McpMatrixTests
{
    private sealed record Call(string Tool, string Path, params (string Name, object Value)[] Arguments);

    private static readonly string[] MessageFields = ["id", "peer_id", "created_at", "token_count", "content"];

    private static readonly Call[] Calls =
    [
        new("workspace_queue_status", "/v3/workspaces/A/queue/status", ("workspace_id", "A")),
        new("workspace_queue_status", "/v3/workspaces/A/queue/status?session_id=s1&sender_id=p1&observer_id=p1",
            ("workspace_id", "A"), ("session_id", "s1"), ("sender_id", "p1"), ("observer_id", "p1")),
        new("workspace_queue_status", "/v3/workspaces/missing/queue/status", ("workspace_id", "missing")),
        new("workspace_queue_status", "/v3/workspaces/not%20an%20id/queue/status", ("workspace_id", "not an id")),
        new("peer_get_card", "/v3/workspaces/A/peers/p1/card", ("workspace_id", "A"), ("peer_id", "p1")),
        new("peer_get_card", "/v3/workspaces/A/peers/p1/card?target=p2",
            ("workspace_id", "A"), ("peer_id", "p1"), ("target", "p2")),
        new("peer_get_card", "/v3/workspaces/A/peers/p2/card", ("workspace_id", "A"), ("peer_id", "p2")),
        new("peer_get_card", "/v3/workspaces/A/peers/missing/card", ("workspace_id", "A"), ("peer_id", "missing")),
        // An escaped slash stays part of the id: it must not turn into another route.
        new("peer_get_card", "/v3/workspaces/A/peers/p1%2Fcontext/card", ("workspace_id", "A"), ("peer_id", "p1/context")),
        new("session_get_context", "/v3/workspaces/A/sessions/s1/context?tokens=4000", ("workspace_id", "A"), ("session_id", "s1")),
        new("session_get_context", "/v3/workspaces/A/sessions/s2/context?tokens=4000", ("workspace_id", "A"), ("session_id", "s2")),
        new("session_get_context", "/v3/workspaces/A/sessions/missing/context?tokens=4000",
            ("workspace_id", "A"), ("session_id", "missing")),
        new("session_get_context", "/v3/workspaces/A/sessions/s1/context?tokens=0",
            ("workspace_id", "A"), ("session_id", "s1"), ("tokens", 0)),
        new("session_get_context", "/v3/workspaces/A/sessions/s1/context?tokens=4000&peer_target=p1&summary=false",
            ("workspace_id", "A"), ("session_id", "s1"), ("peer_target", "p1"), ("summary", false)),
        new("session_get_context", "/v3/workspaces/A/sessions/s1/context?tokens=4000&peer_target=p2&peer_perspective=p1&search_query=tea",
            ("workspace_id", "A"), ("session_id", "s1"), ("peer_target", "p2"), ("peer_perspective", "p1"), ("search_query", "tea")),
        new("session_get_context", "/v3/workspaces/A/sessions/s1/context?tokens=4000&peer_target=p2",
            ("workspace_id", "A"), ("session_id", "s1"), ("peer_target", "p2")),
        new("session_get_context", "/v3/workspaces/A/sessions/s1/context?tokens=4000&peer_target=p1&limit_to_session=true",
            ("workspace_id", "A"), ("session_id", "s1"), ("peer_target", "p1"), ("limit_to_session", true)),
    ];

    // The tools offered, and the indexes of the calls above that succeed; so both sides cannot be wrong together.
    [Theory]
    [InlineData("admin", 3, new[] { 0, 1, 4, 5, 6, 7, 9, 10, 13, 14, 15, 16 })]
    [InlineData("workspace", 3, new[] { 0, 1, 4, 5, 6, 7, 9, 10, 13, 14, 15, 16 })]
    [InlineData("other", 3, new int[0])]
    [InlineData("peer", 2, new[] { 4, 5, 9, 13, 14, 16 })]
    [InlineData("scoped-admin", 2, new[] { 4, 5, 9, 13, 14, 16 })]
    [InlineData("nonmember", 2, new[] { 6, 10 })]
    [InlineData("session", 1, new[] { 9, 16 })]
    [InlineData("wrong-session", 1, new[] { 10 })]
    public async Task EveryCall_MatchesRest_UnderAKey(string identity, int tools, int[] allowed)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        await AssertMatchesRest(host, AuthHost.Key(identity), tools, allowed);
    }

    [Theory]
    [InlineData("Nachos.Admin", null, new[] { 0, 1, 4, 5, 6, 7, 9, 10, 13, 14, 15, 16 })]
    [InlineData("Nachos.Workspace", "A", new[] { 0, 1, 4, 5, 6, 7, 9, 10, 13, 14, 15, 16 })]
    [InlineData("Nachos.Workspace", "B", new int[0])]
    public async Task EveryCall_MatchesRest_UnderAnEntraToken(string role, string? workspace, int[] allowed)
    {
        using var entra = new OfflineEntra();
        using var host = McpHost.Create(entra: entra);
        await host.SeedAll();
        if (workspace is not null)
        {
            await host.Store.Grants.AddAsync(new("object-id", workspace, GrantRoles.Workspace), default);
        }

        await AssertMatchesRest(host, entra.Token(role), 3, allowed);
    }

    private static async Task AssertMatchesRest(AuthHost host, string token, int tools, int[] allowed)
    {
        await using var mcp = await host.Connect(token);
        var offered = (await mcp.ListToolsAsync()).Select(tool => tool.Name).ToHashSet();
        offered.Count.ShouldBe(tools);
        var succeeded = new List<int>();
        for (var i = 0; i < Calls.Length; i++)
        {
            var call = Calls[i];
            var (status, rest) = await Get(host, token, call.Path);
            if (!offered.Contains(call.Tool))
            {
                status.ShouldBe(HttpStatusCode.Unauthorized, $"{call.Path} is allowed over REST but its tool is hidden");
                await Should.ThrowAsync<McpProtocolException>(async () => await mcp.CallToolAsync(call.Tool, Arguments(call)));
                continue;
            }

            var result = await mcp.CallToolAsync(call.Tool, Arguments(call));
            var tool = result.StructuredContent!.Value;
            if (status == HttpStatusCode.OK)
            {
                result.IsError.ShouldNotBe(true, call.Path + tool);
                SameData(tool, rest);
                succeeded.Add(i);
                continue;
            }

            result.IsError.ShouldBe(true, call.Path);
            tool.GetProperty("code").GetString().ShouldBe(status switch
            {
                HttpStatusCode.Unauthorized => "unauthorized",
                HttpStatusCode.NotFound => "not_found",
                HttpStatusCode.UnprocessableEntity => "invalid",
                _ => throw new InvalidOperationException($"{call.Path}: {status}"),
            }, call.Path);
            var detail = rest.GetProperty("detail");
            tool.GetProperty("detail").GetString()!.ShouldContain(
                detail.ValueKind == JsonValueKind.String ? detail.GetString()! : detail[0].GetProperty("msg").GetString()!);
        }

        succeeded.ShouldBe(allowed);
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

    private static Dictionary<string, object?> Arguments(Call call) =>
        call.Arguments.ToDictionary(argument => argument.Name, argument => (object?)argument.Value);

    private static async Task<(HttpStatusCode, JsonElement)> Get(AuthHost host, string? token, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        using var response = await host.Http.SendAsync(request);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync()));
    }

    private static void SameData(JsonElement tool, JsonElement rest)
    {
        var compared = 0;
        foreach (var member in rest.EnumerateObject().Where(member => member.Name is not ("id" or "messages")))
        {
            JsonElement.DeepEquals(tool.GetProperty(member.Name), member.Value).ShouldBeTrue(member.Name);
            compared++;
        }

        compared.ShouldBeGreaterThan(0);
        if (rest.TryGetProperty("messages", out var messages))
        {
            tool.GetProperty("messages").EnumerateArray().Select(Fields).ShouldBe(messages.EnumerateArray().Select(Fields));
            messages.GetArrayLength().ShouldBe(1);
        }

        static string Fields(JsonElement message) =>
            string.Join('|', MessageFields.Select(name => message.GetProperty(name)));
    }

    /// <summary>Requests no tool makes yet, through the same handler: a body, a write, and authorization that reads the body.</summary>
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
        string[] context = ["session_get_context"], peer = [.. context, "peer_get_card"], all = [.. peer, "workspace_queue_status"];
        (string Identity, string[] Tools)[] callers = [("admin", all), ("peer", peer), ("session", context), ("other", all), ("nonmember", peer)];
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

    [Fact]
    public void EveryTool_DeclaresAMappedRoute_AndIsAReadOnlyTool()
    {
        using var host = McpHost.Create();
        _ = host.Http;
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => m + " " + e.RoutePattern.RawText))
            .ToHashSet();
        var tools = host.Services.GetServices<McpServerTool>().ToArray();

        tools.Select(tool => tool.ProtocolTool.Name).ShouldBe(["workspace_queue_status", "peer_get_card", "session_get_context"], ignoreOrder: true);
        foreach (var tool in tools)
        {
            var route = tool.Metadata.OfType<RestRouteAttribute>().ShouldHaveSingleItem();
            routes.ShouldContain(route.Method + " " + route.Template);
            route.Method.ShouldBe("GET");
            var hints = tool.ProtocolTool.Annotations.ShouldNotBeNull();
            (hints.ReadOnlyHint, hints.DestructiveHint, hints.IdempotentHint, hints.OpenWorldHint).ShouldBe((true, false, true, false));
        }

        var tokens = tools.Single(tool => tool.ProtocolTool.Name == "session_get_context").ProtocolTool.InputSchema
            .GetProperty("properties").GetProperty("tokens");
        (tokens.GetProperty("default").GetInt32(), tokens.GetProperty("maximum").GetInt32()).ShouldBe((4_000, 20_000));
    }
}
