using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Abstractions.Stores;
using Nachos.Api.Auth;
using Nachos.Api.Endpoints;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Api.Tests.Auth;

public sealed partial class ScopeMatrixTests
{
    internal const string W = "/v3/workspaces/{workspace_id}";
    internal const string P = W + "/peers/{peer_id}";
    internal const string S = W + "/sessions/{session_id}";
    internal const string M = S + "/messages";
    internal const string C = W + "/conclusions";
    internal const string Q = W + "/scopes/{scope_id}";
    internal sealed record Route(string Method, string Template, string? Body, string Level, int Status = 200);
    internal static readonly Route[] Implemented =
    [
        new("POST", "/v3/workspaces", """{"id":"A"}""", "workspace"),
        new("POST", "/v3/workspaces/list", "{}", "admin"),
        new("POST", "/v3/keys", null, "admin"),
        new("POST", "/v3/admin/grants", """{"object_id":"subject","workspace_id":"A","role":"Nachos.Workspace"}""", "admin", 204),
        new("PUT", W, "{}", "workspace"),
        new("POST", W + "/peers", """{"id":"p1"}""", "workspace"),
        new("POST", W + "/peers/list", "{}", "workspace"),
        new("PUT", P, "{}", "peer"),
        new("POST", P + "/sessions", "{}", "peer"),
        new("POST", W + "/sessions", """{"id":"s1"}""", "workspace"),
        new("POST", W + "/sessions/list", "{}", "workspace"),
        new("PUT", S, "{}", "session"),
        new("POST", S + "/peers", """{"p1":{}}""", "session"),
        new("PUT", S + "/peers", """{"p1":{}}""", "session"),
        new("DELETE", S + "/peers", """["p1"]""", "session"),
        new("GET", S + "/peers", null, "member"),
        new("GET", S + "/peers/{peer_id}/config", null, "member"),
        new("PUT", S + "/peers/{peer_id}/config", "{}", "session", 204),
        new("POST", M, """{"messages":[{"content":"new","peer_id":"p1"}]}""", "session", 201),
        new("POST", M + "/list", "{}", "member"),
        // An upload writes messages, as POST messages does. With no form the allowed answer is the 422 past authorization.
        new("POST", M + "/upload", null, "session", 422),
        new("GET", M + "/{message_id}", null, "member"),
        new("PUT", M + "/{message_id}", "{}", "session"),
        // M2 memory routes (spec §9.2, Honcho public docs): the peer routes follow "a peer-scoped key acts on its own peer"
        // and "a session-scoped key ... cannot reach peer routes"; conclusions and queue status are workspace routes
        // (fallback: the docs are silent). The conclusion id is "missing", so an authorized read is a 404, not a 401.
        new("POST", C, """{"conclusions":[{"content":"c","observer_id":"p1","observed_id":"p1"}]}""", "workspace", 201),
        new("POST", C + "/list", "{}", "workspace"),
        new("POST", C + "/query", """{"query":"q"}""", "workspace"),
        new("GET", C + "/{conclusion_id}", null, "workspace", 404),
        new("DELETE", C + "/{conclusion_id}", null, "workspace", 204),
        new("GET", P + "/card", null, "peer"),
        new("PUT", P + "/card", """{"peer_card":["likes tea"]}""", "peer"),
        new("GET", P + "/context", null, "peer"),
        new("POST", P + "/representation", "{}", "peer"),
        new("GET", W + "/queue/status", null, "workspace"),
        // M3 rows (plan Task 9 Step 0). Documented: a member's peer-scoped key reads S/context, S/summaries and S/search
        // ("read-only access to the sessions its peer is an active member of (context, summaries, ..., search, ...)"), and
        // P/search is a peer route ("acts on its own peer"). Fallback (docs silent): W/search, W/jobs and both deletes are
        // workspace routes. DELETE W answers 409 because the seeded workspace has an active session.
        new("DELETE", W, null, "workspace", 409),
        new("DELETE", S, null, "workspace", 202),
        new("POST", W + "/search", """{"query":"seed"}""", "workspace"),
        new("GET", W + "/jobs", null, "workspace"),
        new("POST", P + "/search", """{"query":"seed"}""", "peer"),
        new("POST", S + "/search", """{"query":"seed"}""", "member"),
        new("GET", S + "/context", null, "member"),
        new("GET", S + "/summaries", null, "member"),
        // M4 row (plan Task 8 Step 0). Documented: "A peer-scoped key acts on its own peer"; "It cannot ... act on other
        // peers"; "A session-scoped key is confined to its own session and cannot reach peer routes." The body rule ("On the
        // chat endpoint, a peer-scoped key can only name sessions its peer is an active member of ... Naming any other
        // session returns 401. Workspace and admin keys pass the allowlist through as given.") is pinned by the Chat_* cases.
        // W/chat stays 501 until M6 ("requires a workspace- or admin-level key").
        new("POST", P + "/chat", """{"query":"q"}""", "peer"),
        // M5 row (plan Task 11, D-14). Documented: workspace- and admin-level keys manage the workspace's reasoning; a
        // peer- or session-scoped key does not. A manual dream is a workspace write, so it is a workspace route (the
        // RouteRequirements default for an unlisted POST is admin, which would lock out workspace keys).
        new("POST", W + "/schedule_dream", """{"dream_type":"omni","observer":"p1"}""", "workspace", 204),
        // M6 scope rows. Honcho's scopes docs: "Every scopes route ... requires a workspace-level or admin key. A scope's
        // membership can exceed any single peer's own session membership, so peer- and session-scoped keys are rejected."
        // A clone creates a session and copies another whole, so it is a workspace route.
        new("POST", S + "/clone", null, "workspace", 201),
        new("POST", W + "/scopes", """{"id":"fresh"}""", "workspace", 201),
        new("POST", W + "/scopes/list", "{}", "workspace"),
        new("GET", Q, null, "workspace"),
        new("POST", Q + "/sessions", """{"session_ids":["s1"]}""", "workspace", 204),
        new("POST", Q + "/sessions/list", null, "workspace"),
        new("POST", Q + "/sessions/remove", """{"session_ids":["s1"]}""", "workspace", 204),
        new("DELETE", Q + "/sessions/{session_id}", null, "workspace", 204),
        new("GET", Q + "/status", null, "workspace"),
    ];

    internal static Route[] AllRoutes()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "honcho-v3-wire.json")));
        var implemented = Implemented.Select(route => route.Method + " " + route.Template).ToHashSet(StringComparer.Ordinal);
        return [.. Implemented, .. manifest.RootElement.GetProperty("routes").EnumerateArray()
            .Select(route => new Route(route.GetProperty("method").GetString()!, route.GetProperty("path").GetString()!, "{}", "admin", 501))
            .Where(route => route.Template.StartsWith("/v3", StringComparison.Ordinal) &&
                !implemented.Contains(route.Method + " " + route.Template))];
    }

    private static readonly string[] Identities =
        ["none", "admin", "workspace", "other", "peer", "nonmember", "session", "wrong-session", "scoped-admin"];

    public static IEnumerable<object[]> Cases() =>
        from route in AllRoutes()
        from identity in Identities
        select new object[] { route.Method, route.Template, identity };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ActualRouteAndVerifiedPrincipal_EnforceNarrowestScope(string method, string template, string identity)
    {
        var route = AllRoutes().Single(route => route.Method == method && route.Template == template);
        if (template == W + "/schedule_dream")
        {
            // The route carries no peer_id, so over HTTP a Peer arm is indistinguishable from Workspace; the arm itself is pinned.
            RouteRequirements.For(method, template).ShouldBe(RouteAccess.Workspace);
        }

        using var host = new AuthHost();
        await host.Seed();
        var messages = await host.Send("POST", Concrete(M), """{"messages":[{"content":"seed","peer_id":"p1"}]}""", AuthHost.Key("admin"), 201);
        var messageId = messages[0].GetProperty("id").GetString()!;
        var allowed = identity == "admin" || identity == "workspace" && route.Level != "admin" ||
            identity == "session" && route.Level is "session" or "member" ||
            identity is "peer" or "scoped-admin" && route.Level is "peer" or "member";
        await host.Send(method, Concrete(template, messageId), route.Body,
            identity == "none" ? null : AuthHost.Key(identity), allowed ? route.Status : 401);
    }

    [Fact]
    public void MatrixExactlyCoversEveryV3EndpointAndAuthorizationMetadata()
    {
        using var host = new AuthHost();
        _ = host.Http;
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/v3", StringComparison.Ordinal)).ToArray();
        var actual = endpoints.SelectMany(endpoint => endpoint.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods
            .Select(method => method + " " + endpoint.RoutePattern.RawText)).Order().ToArray();
        actual.Length.ShouldBe(59);
        actual.ShouldBe(AllRoutes().Select(route => route.Method + " " + route.Template).Order().ToArray());
        foreach (var endpoint in endpoints)
        {
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().ShouldNotBeEmpty();
            endpoint.Metadata.GetMetadata<IAllowAnonymous>().ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("/v3/unknown")]
    [InlineData("/V3/workspaces")]
    [InlineData("/v3/workspaces/")]
    [InlineData("/%76%33/workspaces")]
    [InlineData("/v3/workspaces/A/sessions/s1/messages/")]
    public async Task AnonymousUnknownCaseAndEncodedRoutes_FailClosed(string path)
    {
        using var host = new AuthHost();
        await host.Send("POST", path, "{}", null, 401);
    }

    [Fact]
    public async Task MemberRead_UsesCurrentMembershipAndConfigPeerEquality()
    {
        using var host = new AuthHost();
        await host.Seed();
        await host.Send("GET", Concrete(S + "/peers"), null, AuthHost.Key("peer"), 200);
        await host.Send("GET", Concrete(S + "/peers/p2/config"), null, AuthHost.Key("peer"), 401);
        await host.Store.Sessions.RemovePeersAsync("A", "s1", ["p1"], default);
        await host.Send("GET", Concrete(S + "/peers"), null, AuthHost.Key("peer"), 401);
        await host.Send("GET", "/v3/workspaces/A/sessions/missing/peers", null, AuthHost.Key("peer"), 401);
    }

    [Fact]
    public void MemberReadAllowlist_HoldsOnlyReadsOfSessionRoutes()
    {
        // Spec §9.2: member-read grants reads only. A POST qualifies only as a read verb (list, search).
        foreach (var entry in MemberReadRoutes.All)
        {
            var parts = entry.Split(' ');
            var (method, template) = (parts[0], parts[1]);
            template.ShouldStartWith(S + "/");
            (method == "GET" || method == "POST" && (template.EndsWith("/list", StringComparison.Ordinal) ||
                template.EndsWith("/search", StringComparison.Ordinal))).ShouldBeTrue(entry);
        }
        Implemented.Where(route => route.Level == "member").Select(route => route.Method + " " + route.Template)
            .ShouldBe(MemberReadRoutes.All, ignoreOrder: true);
    }

    [Fact]
    public async Task PeerKey_ReadsItsOwnViewOfAnotherTarget_ButNeverAnotherPeersView()
    {
        using var host = new AuthHost();
        await host.Seed();
        var peer = AuthHost.Key("peer");
        await host.Send("GET", "/v3/workspaces/A/peers/p1/card?target=p2", null, peer, 200);
        await host.Send("GET", "/v3/workspaces/A/peers/p1/context?target=p2", null, peer, 200);
        await host.Send("POST", "/v3/workspaces/A/peers/p1/representation", """{"target":"p2"}""", peer, 200);
        await host.Send("GET", "/v3/workspaces/A/peers/p2/card?target=p1", null, peer, 401);
        await host.Send("POST", "/v3/workspaces/A/peers/p2/representation", """{"target":"p1"}""", peer, 401);
        await host.Send("POST", "/v3/workspaces/A/conclusions/list", "{}", peer, 401);
    }

    [Fact]
    public async Task ConclusionIdFromAnotherWorkspace_IsUnreachable()
    {
        using var host = new AuthHost();
        await host.Seed();
        var admin = AuthHost.Key("admin");
        await host.Send("POST", "/v3/workspaces/B/peers", """{"id":"q1"}""", admin, 200);
        var created = await host.Send("POST", "/v3/workspaces/B/conclusions",
            """{"conclusions":[{"content":"belongs to B","observer_id":"q1","observed_id":"q1"}]}""", admin, 201);
        var id = created[0].GetProperty("id").GetString()!;
        var workspace = AuthHost.Key("workspace");

        await host.Send("GET", "/v3/workspaces/A/conclusions/" + id, null, workspace, 404);
        await host.Send("DELETE", "/v3/workspaces/A/conclusions/" + id, null, workspace, 204);
        (await host.Send("POST", "/v3/workspaces/A/conclusions/list", "{}", workspace, 200)).GetProperty("total").GetInt32().ShouldBe(0);
        (await host.Send("GET", "/v3/workspaces/B/conclusions/" + id, null, admin, 200))
            .GetProperty("content").GetString().ShouldBe("belongs to B");
    }

    private const string Chat = "/v3/workspaces/A/peers/p1/chat";

    [Fact]
    public async Task Chat_PeerKey_OtherPeer_401()
    {
        using var host = new AuthHost();
        await host.Seed();
        await host.Send("POST", "/v3/workspaces/A/peers/p2/chat", """{"query":"q"}""", AuthHost.Key("peer"), 401);
    }

    [Fact]
    public async Task Chat_PeerKey_NonMemberSessionId_401()
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        await host.Send("POST", Chat, """{"query":"q","session_id":"s2"}""", AuthHost.Key("peer"), 401);
        calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Chat_PeerKey_MissingSession_401()
    {
        using var host = new AuthHost();
        await host.Seed();
        await host.Send("POST", Chat, """{"query":"q","session_id":"missing"}""", AuthHost.Key("peer"), 401);
        await host.Send("POST", Chat, """{"query":"q","filters":{"session_id":["s1","missing"]}}""", AuthHost.Key("peer"), 401);
    }

    [Theory]
    [InlineData("""{"query":"q","session_id":"s1"}""")]
    [InlineData("""{"query":"q","filters":{"session_id":"s1"}}""")]
    [InlineData("""{"query":"q","filters":{"session_id":["s1"]}}""")]
    [InlineData("""{"query":"q","filters":{"session_id":{"in":["s1"]}}}""")]
    public async Task Chat_PeerKey_PeerThatLeftTheSession_401(string body)
    {
        var (host, _) = await CountingHost();
        using var __ = host;
        var key = AuthHost.Key("peer");
        await host.Send("POST", Chat, body, key, 200);

        await host.Send("DELETE", "/v3/workspaces/A/sessions/s1/peers", """["p1"]""", AuthHost.Key("admin"), 200);

        await host.Send("POST", Chat, body, key, 401);
    }

    [Theory]
    [InlineData("""{"query":"q","filters":{"session_id":["s1","s2"]}}""")]
    [InlineData("""{"query":"q","filters":{"session_id":"s2"}}""")]
    [InlineData("""{"query":"q","filters":{"session_id":{"in":["s2"]}}}""")]
    [InlineData("""{"query":"q","session_id":"s1","filters":{"session_id":["s1","s2"]}}""")]
    public async Task Chat_PeerKey_NonMemberAllowlist_401(string body)
    {
        var (host, _) = await CountingHost();
        using var __ = host;
        await host.Send("POST", Chat, body, AuthHost.Key("peer"), 401);
        // The member-only allowlist passes, so the denial is the non-member session's.
        await host.Send("POST", Chat, """{"query":"q","filters":{"session_id":["s1"]}}""", AuthHost.Key("peer"), 200);
    }

    [Fact]
    public async Task Chat_WrongWorkspaceKey_401()
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        await host.Send("POST", Chat, """{"query":"q"}""", AuthHost.Key("other"), 401);
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"query":null}""")]
    [InlineData("""{"query":"q","filters":{"session_id":5}}""")]
    public async Task Chat_WrongWorkspaceKey_MalformedBody_401(string body)
    {
        // Route-level key checks precede any body read (plan Task 8, precedence step 1).
        var (host, calls) = await CountingHost();
        using var _ = host;
        await host.Send("POST", Chat, body, AuthHost.Key("other"), 401);
        await host.Send("POST", "/v3/workspaces/A/peers/p2/chat", body, AuthHost.Key("peer"), 401);
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("{", new object[] { "body" })]
    [InlineData("""{"query":null}""", new object[] { "body", "query" })]
    [InlineData("""{"query":"q","stream":null}""", new object[] { "body", "stream" })]
    [InlineData("""{"query":"q","include_evidence":null}""", new object[] { "body", "include_evidence" })]
    public async Task Chat_PeerKey_MalformedBody_422(string body, object[] location)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var error = await host.Send("POST", Chat, body, AuthHost.Key("peer"), 422);
        Location(error).ShouldBe(location.Select(segment => segment.ToString()).ToArray());
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("""{"query":"q"}""")]
    [InlineData("{")]
    [InlineData("""{"query":"q","session_id":"s1"}""")]
    public async Task Chat_SessionKey_401(string body)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        await host.Send("POST", Chat, body, AuthHost.Key("session"), 401);
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("""{"query":"q","session_id":"s2","filters":{"session_id":5}}""", new object[] { "body", "filters", "session_id" })]
    [InlineData("""{"query":"q","session_id":"s2","filters":{"session_id":{"in":"s2"}}}""", new object[] { "body", "filters", "session_id", "in" })]
    [InlineData("""{"query":"q","session_id":"s2","filters":5}""", new object[] { "body", "filters" })]
    public async Task Chat_PeerKey_MalformedFilters_422BeforeMembership(string body, object[] location)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var error = await host.Send("POST", Chat, body, AuthHost.Key("peer"), 422);
        Location(error).ShouldBe(location.Select(segment => segment.ToString()).ToArray());
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_PeerKey_Over100DuplicateEntries_422BeforeMembership(bool useIn)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var entries = "[" + string.Join(",", Enumerable.Repeat("\"s2\"", 101)) + "]";
        var allowlist = useIn ? "{\"in\":" + entries + "}" : entries;
        var error = await host.Send("POST", Chat, "{\"query\":\"q\",\"filters\":{\"session_id\":" + allowlist + "}}", AuthHost.Key("peer"), 422);
        Location(error).ShouldBe(["body", "filters", "session_id"]);
        error.GetProperty("detail")[0].GetProperty("type").GetString().ShouldBe("too_long");
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("response_format", """{"type":"object","title":""", """}""")]
    [InlineData("filters", """{"other":""", """}""")]
    public async Task Chat_PeerKey_OversizedMember_422BeforeMembership(string member, string prefix, string suffix)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var body = "{\"query\":\"q\",\"session_id\":\"s2\",\"" + member + "\":" + prefix
            + "\"" + new string('é', 512 * 1024) + "\"" + suffix + "}";

        await host.Send("POST", Chat, body, AuthHost.Key("session"), 401);
        var error = await host.Send("POST", Chat, body, AuthHost.Key("peer"), 422);
        Location(error).ShouldBe(["body", member]);
        calls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(0, 200, 1)]
    [InlineData(1, 422, 0)]
    public async Task Chat_PeerKey_CountsWhitespaceInFilterSource(int extraBytes, int status, int membershipCalls)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        const string filter = """{"session_id":"s1"}""";
        var padded = filter.Insert(1, new string(' ', 64 * 1024 - filter.Length + extraBytes));

        var response = await host.Send("POST", Chat, """{"query":"q","filters":""" + padded + "}", AuthHost.Key("peer"), status);

        calls.Count.ShouldBe(membershipCalls);
        if (status == 422)
        {
            Location(response).ShouldBe(["body", "filters"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_PeerKey_ExecutesTheSchemaPreparedBeforeMembership(bool stream)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var accessor = host.Services.GetRequiredService<IHttpContextAccessor>();
        calls.OnMembership = () =>
        {
            var read = ChatEndpoints.ReadChatAsync(accessor.HttpContext.ShouldNotBeNull());
            read.IsCompletedSuccessfully.ShouldBeTrue();
            // Authorization already prepared this schema. If execution reads mutable options again, it produces a 422.
            read.Result.Options.ResponseFormat.ShouldNotBeNull()["type"] = "string";
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(
                $$$"""{"query":"q","session_id":"s1","stream":{{{(stream ? "true" : "false")}}},"response_format":{"type":"object"}}""",
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", AuthHost.Key("peer"));

        using var response = await host.Http.SendAsync(request);

        ((int)response.StatusCode).ShouldBe(200);
        calls.Count.ShouldBe(1);
        response.Content.Headers.ContentType?.MediaType.ShouldBe(stream ? "text/event-stream" : "application/json");
    }

    [Theory]
    [InlineData("""{"query":"q","filters":{"session_id":"s1","session_id":"s2"}}""", "filters")]
    [InlineData("""{"query":"q","filters":{"session_id":{"in":["s1"],"in":["s2"]}}}""", "filters")]
    [InlineData("""{"query":"q","filters":{"session_id":"s1"},"filters":{"session_id":"s2"}}""", "filters")]
    [InlineData("""{"query":"q","response_format":{"type":"object","type":"object"}}""", "response_format")]
    [InlineData("""{"query":"q","session_id":"s1","session_id":"s2"}""", "session_id")]
    public async Task Chat_PeerKey_DuplicateNames_422BeforeMembership(string body, string field)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var error = await host.Send("POST", Chat, body, AuthHost.Key("peer"), 422);
        Location(error).ShouldBe(["body", field]);
        calls.Count.ShouldBe(0);
    }

    // Each body names s2, of which the peer is not a member, so a membership query would deny it with 401: the 422 shows
    // that shape is checked first. Field errors carry a location; domain errors (scope, malformed ids) a string detail.
    [Theory]
    [InlineData("""{"query":"","session_id":"s2"}""", "body/query", null)]
    [InlineData("""{"query":"q","session_id":"s2","reasoning_level":"extreme"}""", "body/reasoning_level", null)]
    [InlineData("""{"query":"q","session_id":"s2","scope":"s2"}""", "body/scope", null)]
    [InlineData("""{"query":"q","session_id":"s2","filters":{"session_id":["s1"]}}""", "body/session_id", null)]
    [InlineData("""{"query":"q","session_id":"s2","target":"not an id"}""", null,
        "target must be 1–512 ASCII letters, digits, '_' or '-'.")]
    [InlineData("""{"query":"q","session_id":"s2","response_format":{"type":"string"}}""", "body/response_format/type", null)]
    [InlineData("""{"query":"q","session_id":"s2","response_format":{"\uD800":1}}""", "body/response_format", null)]
    [InlineData("""{"query":"q","session_id":"s2","filters":{"session_id":{"\uD800":["s2"]}}}""", "body/filters", null)]
    public async Task Chat_PeerKey_ShapeErrors_422BeforeMembership(string body, string? location, string? detail)
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var error = await host.Send("POST", Chat, body, AuthHost.Key("peer"), 422);
        if (location is not null)
        {
            Location(error).ShouldBe(location.Split('/'));
        }
        else
        {
            error.GetProperty("detail").GetString().ShouldBe(detail);
        }
        calls.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Chat_PeerKey_FiltersExtraField_422()
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        var error = await host.Send("POST", Chat, """{"query":"q","filters":{"session_id":"s1","peer_id":"p1"}}""",
            AuthHost.Key("peer"), 422);
        Location(error).ShouldBe(["body", "filters", "peer_id"]);
        error.GetProperty("detail")[0].GetProperty("type").GetString().ShouldBe("extra_forbidden");
        calls.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Chat_PeerKey_TargetOtherPeer_ObserverPerspectiveOnly()
    {
        var scripted = new ScriptedChatClient()
            .EnqueueToolCall("search_messages", new JsonObject { ["query"] = "tea" })
            .EnqueueText("They like tea.");
        using var host = new AuthHost { ServicesOverride = services => UseChatClient(services, scripted) };
        await host.Seed();
        var admin = AuthHost.Key("admin");
        await host.Send("POST", "/v3/workspaces/A/sessions/s1/peers", """{"p2":{}}""", admin, 200);
        await host.Send("POST", "/v3/workspaces/A/sessions/s1/messages",
            """{"messages":[{"content":"I drink tea daily","peer_id":"p2"},{"content":"tea noted","peer_id":"p1"}]}""", admin, 201);
        await host.Send("POST", "/v3/workspaces/A/sessions", """{"id":"s3","peers":{"p2":{}}}""", admin, 200);
        await host.Send("POST", "/v3/workspaces/A/sessions/s3/messages",
            """{"messages":[{"content":"only-target tea secret","peer_id":"p2"}]}""", admin, 201);
        await host.Send("POST", "/v3/workspaces/A/conclusions", """
            {"conclusions":[{"content":"p1 thinks p2 likes tea","observer_id":"p1","observed_id":"p2"},
                            {"content":"own-view tea fact","observer_id":"p2","observed_id":"p2"}]}
            """, admin, 201);

        var answer = await host.Send("POST", Chat, """{"query":"what does p2 drink?","target":"p2","include_evidence":true}""",
            AuthHost.Key("peer"), 200);

        answer.GetProperty("content").GetString().ShouldBe("They like tea.");
        var evidence = answer.GetProperty("evidence");
        var messages = evidence.GetProperty("messages").EnumerateArray().ToArray();
        messages.ShouldNotBeEmpty();
        messages.ShouldAllBe(message => message.GetProperty("session_id").GetString() == "s1");
        evidence.GetProperty("conclusions").EnumerateArray()
            .ShouldAllBe(conclusion => conclusion.GetProperty("observer_id").GetString() == "p1");
        var sent = string.Join("\n", scripted.Requests.SelectMany(request => request.Messages).Select(message => message.Text));
        sent.ShouldNotContain("only-target");
        sent.ShouldNotContain("own-view");
    }

    [Fact]
    public async Task Chat_WorkspaceKey_AllowlistPassesAsGiven()
    {
        var (host, calls) = await CountingHost();
        using var _ = host;
        await host.Send("POST", Chat, """{"query":"q","session_id":"s2","filters":{"session_id":["s1","s2"]}}""",
            AuthHost.Key("workspace"), 200);
        await host.Send("POST", Chat, """{"query":"q","filters":{"session_id":["s2"]}}""", AuthHost.Key("admin"), 200);
        calls.Count.ShouldBe(0);
    }

    /// <summary>A seeded host whose store counts membership queries; <c>s2</c> holds only <c>p2</c>.</summary>
    private static async Task<(AuthHost Host, MembershipCalls Calls)> CountingHost()
    {
        var calls = new MembershipCalls();
        var host = new AuthHost
        {
            ServicesOverride = services =>
            {
                services.AddHttpContextAccessor();
                var descriptor = services.Single(service => service.ServiceType == typeof(IMemoryStore));
                var create = descriptor.ImplementationFactory.ShouldNotBeNull();
                services.Remove(descriptor);
                services.AddSingleton(provider => MembershipCountingProxy.Wrap((IMemoryStore)create(provider), calls));
            },
        };
        await host.Seed();
        await host.Send("POST", "/v3/workspaces/A/sessions", """{"id":"s2","peers":{"p2":{}}}""", AuthHost.Key("admin"), 200);
        calls.Count = 0;
        return (host, calls);
    }

    private static void UseChatClient(IServiceCollection services, IChatClient client) =>
        ChatApiTest.UseChatClient(services, client);

    private static string[] Location(JsonElement error) =>
        [.. error.GetProperty("detail")[0].GetProperty("loc").EnumerateArray().Select(segment => segment.ToString())];

    internal sealed class MembershipCalls
    {
        public int Count;
        public Action? OnMembership;
    }

    /// <summary>Forwards a store, counting <see cref="ISessionStore.IsActiveMemberAsync"/> calls on its sessions.</summary>
    public class MembershipCountingProxy : DispatchProxy
    {
        private object _inner = null!;
        private MembershipCalls _calls = null!;

        internal static T Wrap<T>(T inner, MembershipCalls calls) where T : class
        {
            var proxy = Create<T, MembershipCountingProxy>();
            var counting = (MembershipCountingProxy)(object)proxy;
            counting._inner = inner;
            counting._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == "get_" + nameof(IMemoryStore.Sessions) && _inner is IMemoryStore store)
                return Wrap(store.Sessions, _calls);
            if (targetMethod.Name == nameof(ISessionStore.IsActiveMemberAsync))
            {
                Interlocked.Increment(ref _calls.Count);
                _calls.OnMembership?.Invoke();
            }
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }
    }

    internal static string Concrete(string template, string message = "message") =>
        template == "/v3/keys" ? template + "?workspace_id=A" : Parameter().Replace(template, match => match.Value switch
        {
            "{workspace_id}" => "A", "{peer_id}" => "p1", "{session_id}" => "s1",
            "{message_id}" => message, "{scope_id}" => "team", _ => "missing",
        });

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex Parameter();
}
