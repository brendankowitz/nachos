using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Nachos.Api.Tests;

public sealed partial class WireCoverageTests : ApiTest
{
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal)
    {
        "GET /health",
        "POST /v3/keys", "POST /v3/admin/grants",
        "POST /v3/workspaces", "POST /v3/workspaces/list", "PUT /v3/workspaces/{workspace_id}",
        "POST /v3/workspaces/{workspace_id}/peers", "POST /v3/workspaces/{workspace_id}/peers/list",
        "PUT /v3/workspaces/{workspace_id}/peers/{peer_id}", "POST /v3/workspaces/{workspace_id}/peers/{peer_id}/sessions",
        "POST /v3/workspaces/{workspace_id}/sessions", "POST /v3/workspaces/{workspace_id}/sessions/list",
        "PUT /v3/workspaces/{workspace_id}/sessions/{session_id}",
        "POST /v3/workspaces/{workspace_id}/sessions/{session_id}/peers",
        "PUT /v3/workspaces/{workspace_id}/sessions/{session_id}/peers",
        "DELETE /v3/workspaces/{workspace_id}/sessions/{session_id}/peers",
        "GET /v3/workspaces/{workspace_id}/sessions/{session_id}/peers",
        "GET /v3/workspaces/{workspace_id}/sessions/{session_id}/peers/{peer_id}/config",
        "PUT /v3/workspaces/{workspace_id}/sessions/{session_id}/peers/{peer_id}/config",
        "POST /v3/workspaces/{workspace_id}/sessions/{session_id}/messages",
        "POST /v3/workspaces/{workspace_id}/sessions/{session_id}/messages/list",
        "GET /v3/workspaces/{workspace_id}/sessions/{session_id}/messages/{message_id}",
        "PUT /v3/workspaces/{workspace_id}/sessions/{session_id}/messages/{message_id}",
        "POST /v3/workspaces/{workspace_id}/conclusions", "POST /v3/workspaces/{workspace_id}/conclusions/list",
        "POST /v3/workspaces/{workspace_id}/conclusions/query",
        "GET /v3/workspaces/{workspace_id}/conclusions/{conclusion_id}",
        "DELETE /v3/workspaces/{workspace_id}/conclusions/{conclusion_id}",
        "GET /v3/workspaces/{workspace_id}/peers/{peer_id}/card", "PUT /v3/workspaces/{workspace_id}/peers/{peer_id}/card",
        "GET /v3/workspaces/{workspace_id}/peers/{peer_id}/context",
        "POST /v3/workspaces/{workspace_id}/peers/{peer_id}/representation",
        "GET /v3/workspaces/{workspace_id}/queue/status",
        "DELETE /v3/workspaces/{workspace_id}", "DELETE /v3/workspaces/{workspace_id}/sessions/{session_id}",
        "POST /v3/workspaces/{workspace_id}/search", "POST /v3/workspaces/{workspace_id}/sessions/{session_id}/search",
        "POST /v3/workspaces/{workspace_id}/peers/{peer_id}/search",
        "GET /v3/workspaces/{workspace_id}/sessions/{session_id}/context",
        "GET /v3/workspaces/{workspace_id}/sessions/{session_id}/summaries",
        "GET /v3/workspaces/{workspace_id}/jobs",
        "POST /v3/workspaces/{workspace_id}/peers/{peer_id}/chat",
        "POST /v3/workspaces/{workspace_id}/schedule_dream",
        "POST /v3/workspaces/{workspace_id}/sessions/{session_id}/clone",
        "POST /v3/workspaces/{workspace_id}/sessions/{session_id}/messages/upload",
        "POST /v3/workspaces/{workspace_id}/scopes", "POST /v3/workspaces/{workspace_id}/scopes/list",
        "GET /v3/workspaces/{workspace_id}/scopes/{scope_id}",
        "POST /v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions",
        "POST /v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions/list",
        "POST /v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions/remove",
        "DELETE /v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions/{session_id}",
        "GET /v3/workspaces/{workspace_id}/scopes/{scope_id}/status",
    };

    /// <summary>The routes M2 implemented: exactly these left the 501 list (plan Task 8).</summary>
    private static readonly (string Method, string Path)[] M2Routes =
    [
        ("POST", "/v3/workspaces/{workspace_id}/conclusions"), ("POST", "/v3/workspaces/{workspace_id}/conclusions/list"),
        ("POST", "/v3/workspaces/{workspace_id}/conclusions/query"),
        ("GET", "/v3/workspaces/{workspace_id}/conclusions/{conclusion_id}"),
        ("DELETE", "/v3/workspaces/{workspace_id}/conclusions/{conclusion_id}"),
        ("GET", "/v3/workspaces/{workspace_id}/peers/{peer_id}/card"), ("PUT", "/v3/workspaces/{workspace_id}/peers/{peer_id}/card"),
        ("GET", "/v3/workspaces/{workspace_id}/peers/{peer_id}/context"),
        ("POST", "/v3/workspaces/{workspace_id}/peers/{peer_id}/representation"),
        ("GET", "/v3/workspaces/{workspace_id}/queue/status"),
    ];

    /// <summary>The routes M3 implemented: exactly these left the 501 list (plan Task 9). <c>W/jobs</c> is an extension.</summary>
    private static readonly (string Method, string Path)[] M3Routes =
    [
        ("DELETE", "/v3/workspaces/{workspace_id}"), ("DELETE", "/v3/workspaces/{workspace_id}/sessions/{session_id}"),
        ("POST", "/v3/workspaces/{workspace_id}/search"), ("POST", "/v3/workspaces/{workspace_id}/sessions/{session_id}/search"),
        ("POST", "/v3/workspaces/{workspace_id}/peers/{peer_id}/search"),
        ("GET", "/v3/workspaces/{workspace_id}/sessions/{session_id}/context"),
        ("GET", "/v3/workspaces/{workspace_id}/sessions/{session_id}/summaries"),
        ("GET", "/v3/workspaces/{workspace_id}/jobs"),
    ];

    /// <summary>The routes M4 implemented: exactly these left the 501 list (plan Task 8). <c>W/chat</c> stays 501 until M6.</summary>
    private static readonly (string Method, string Path)[] M4Routes =
    [
        ("POST", "/v3/workspaces/{workspace_id}/peers/{peer_id}/chat"),
    ];

    private static readonly string[] Extensions = ["POST /v3/admin/grants", "GET /v3/workspaces/{workspace_id}/jobs"];

    /// <summary>The route M5 implemented: exactly this left the 501 list (plan Task 11). <c>dreams/list</c>, <c>dreams/{run_id}</c> and <c>W/chat</c> stay 501.</summary>
    private static readonly (string Method, string Path)[] M5Routes =
    [
        ("POST", "/v3/workspaces/{workspace_id}/schedule_dream"),
    ];

    /// <summary>The scope routes: exactly these left the 501 list with scopes.</summary>
    private static readonly (string Method, string Path)[] ScopeRoutes =
    [
        ("POST", "/v3/workspaces/{workspace_id}/scopes"), ("POST", "/v3/workspaces/{workspace_id}/scopes/list"),
        ("GET", "/v3/workspaces/{workspace_id}/scopes/{scope_id}"),
        ("POST", "/v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions"),
        ("POST", "/v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions/list"),
        ("POST", "/v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions/remove"),
        ("DELETE", "/v3/workspaces/{workspace_id}/scopes/{scope_id}/sessions/{session_id}"),
        ("GET", "/v3/workspaces/{workspace_id}/scopes/{scope_id}/status"),
    ];

    /// <summary>The clone route: exactly this left the 501 list with session cloning.</summary>
    private static readonly (string Method, string Path)[] CloneRoutes =
    [
        ("POST", "/v3/workspaces/{workspace_id}/sessions/{session_id}/clone"),
    ];

    /// <summary>The upload route: exactly this left the 501 list with file upload.</summary>
    private static readonly (string Method, string Path)[] UploadRoutes =
    [
        ("POST", "/v3/workspaces/{workspace_id}/sessions/{session_id}/messages/upload"),
    ];

    [Fact]
    public void ImplementedSet_IsM1PlusExactlyTheM2M3M4M5ScopeCloneAndUploadPairs()
    {
        // M1 implemented 22 manifest routes plus the grants extension; every other manifest route must still answer 501
        // (EveryManifestRoute_IsMapped).
        Implemented.Count.ShouldBe(23 + M2Routes.Length + M3Routes.Length + M4Routes.Length + M5Routes.Length + ScopeRoutes.Length + CloneRoutes.Length + UploadRoutes.Length);
        M2Routes.Concat(M3Routes).Concat(M4Routes).Concat(M5Routes).Concat(ScopeRoutes).Concat(CloneRoutes).Concat(UploadRoutes).ShouldAllBe(route => Implemented.Contains(route.Method + " " + route.Path));
        var manifest = Routes().Select(route => (string)route[0] + " " + (string)route[1]).ToHashSet(StringComparer.Ordinal);
        Implemented.Where(route => !Extensions.Contains(route)).ShouldAllBe(route => manifest.Contains(route));
        Extensions.ShouldAllBe(route => !manifest.Contains(route));
    }

    public static TheoryData<string, string> ImplementedMemoryRouteData()
    {
        var data = new TheoryData<string, string>();
        foreach (var (method, path) in M2Routes.Concat(M3Routes).Concat(M4Routes).Concat(M5Routes).Concat(ScopeRoutes).Concat(CloneRoutes).Concat(UploadRoutes).Where(route => !Extensions.Contains(route.Method + " " + route.Path)))
        {
            data.Add(method, path);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ImplementedMemoryRouteData))]
    public async Task MemoryRoute_DocumentsExactlyTheManifestQueryParameters(string method, string path)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "honcho-v3-wire.json")));
        var expected = manifest.RootElement.GetProperty("routes").EnumerateArray()
            .Single(route => route.GetProperty("method").GetString() == method && route.GetProperty("path").GetString() == path)
            .GetProperty("query").EnumerateArray().Select(name => name.GetString()!).Order().ToArray();
        var operation = (await Send(HttpMethod.Get, "/openapi/v1.json")).GetProperty("paths").GetProperty(path)
            .GetProperty(method.ToLowerInvariant());
        var actual = operation.TryGetProperty("parameters", out var parameters)
            ? parameters.EnumerateArray().Where(p => p.GetProperty("in").GetString() == "query")
                .Select(p => p.GetProperty("name").GetString()!).Order().ToArray()
            : [];
        actual.ShouldBe(expected);
        var statuses = operation.GetProperty("responses").EnumerateObject().Select(r => r.Name).ToArray();
        statuses.ShouldContain("422");
        statuses.ShouldNotContain("501");
    }

    public static IEnumerable<object[]> Routes()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "honcho-v3-wire.json")));
        return manifest.RootElement.GetProperty("routes").EnumerateArray()
            .Select(route => new object[] { route.GetProperty("method").GetString()!, route.GetProperty("path").GetString()! })
            .ToArray();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryManifestRoute_IsMapped(string method, string path)
    {
        _ = Client;
        var endpoints = Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        endpoints.ShouldContain(endpoint => endpoint.RoutePattern.RawText == path &&
            (endpoint.Metadata.GetMetadata<HttpMethodMetadata>() == null ||
             endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method)));
        if (!Implemented.Contains(method + " " + path))
        {
            var body = await Send(new HttpMethod(method), Parameter().Replace(path, "missing"),
                method is "GET" or "DELETE" ? null : "{}", 501);
            body.GetProperty("detail").GetString().ShouldBe("Not implemented in this Nachos version");
        }
    }

    [Fact]
    public async Task UnknownRoute_IsNotMisrepresentedAs501()
    {
        await Send(HttpMethod.Post, W + "/typo", "{}", 404);
        await Send(HttpMethod.Put, W + "/chat", "{}", 405);
    }

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex Parameter();
}
