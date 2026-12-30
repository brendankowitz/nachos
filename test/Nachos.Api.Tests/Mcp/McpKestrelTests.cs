using System.Net;
using Microsoft.Extensions.Configuration;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What only a real server shows: its own limits, framing and Host parsing.</summary>
public sealed class McpKestrelTests
{
    private static AuthHost Listen(bool authEnabled = true)
    {
        var host = McpHost.Create();
        host.ConfigurationOverride = configuration => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Nachos:Auth:Enabled"] = authEnabled ? "true" : "false" });
        host.UseKestrel(0);
        host.StartServer();
        return host;
    }

    [Fact]
    public async Task ACall_NeedsAKey_AndHasABodyLimit()
    {
        using var host = Listen();
        await host.SeedAll();
        host.Http.BaseAddress!.Port.ShouldNotBe(80);
        await using var mcp = await host.Connect(AuthHost.Key("session"));
        (await mcp.CallToolAsync("session_get_context", new Dictionary<string, object?> { ["workspace_id"] = "A", ["session_id"] = "s1" }))
            .StructuredContent!.Value.ToString().ShouldContain("hello from p1");

        (await host.Post(null, McpHost.Rpc("tools/list"))).Status.ShouldBe(HttpStatusCode.Unauthorized);

        var large = McpHost.Rpc("tools/list", new { padding = new string('x', McpGate.MaxBodyBytes) });
        (await host.Post(AuthHost.Key("admin"), large, configure: request => request.Headers.TransferEncodingChunked = true))
            .Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1:5000", true)]
    [InlineData("[::1]", true)]
    [InlineData("nachos.example", false)]
    [InlineData("[::1]nachos.example", false)]
    [InlineData("localhost:port", false)]
    public async Task WithAuthDisabled_OnlyALoopbackHostIsServed(string name, bool served)
    {
        using var host = Listen(authEnabled: false);
        await host.SeedAll();

        var (status, _, body) = await host.Post(null, McpHost.CallContext(),
            configure: request => request.Headers.TryAddWithoutValidation("Host", name).ShouldBeTrue());

        // Kestrel itself answers 400 to a Host it cannot parse.
        status.ShouldBeOneOf(served ? [HttpStatusCode.OK] : [HttpStatusCode.Forbidden, HttpStatusCode.BadRequest]);
        body.Contains("hello from p1", StringComparison.Ordinal).ShouldBe(served);
    }

    [Fact]
    public async Task ALongQuery_FailsOverMcpExactlyWhenItFailsOverRest()
    {
        const string Line = "GET /v3/workspaces/A/sessions/s1/context?tokens=4000&peer_target=p1&search_query= HTTP/1.1\r\n";
        using var host = Listen();
        await host.SeedAll();
        var token = AuthHost.Key("workspace");
        await using var mcp = await host.Connect(token);

        var outcomes = new List<bool>();
        foreach (var length in new[] { 8_000, 8_191, 8_192, 8_193, 9_000 })
        {
            var text = new string('q', length - Line.Length);
            HttpStatusCode? rest = null;
            try
            {
                await host.Rest(token).GetSessionContextAsync("A", "s1", new SessionContextQuery(4_000, SearchQuery: text, PeerTarget: "p1"));
            }
            catch (HttpRequestException error)
            {
                rest = error.StatusCode;
            }

            var tool = await mcp.CallToolAsync("session_get_context", new Dictionary<string, object?>
            {
                ["workspace_id"] = "A", ["session_id"] = "s1", ["peer_target"] = "p1", ["search_query"] = text,
            });

            rest.ShouldBeOneOf(null, HttpStatusCode.RequestUriTooLong);
            (tool.IsError == true).ShouldBe(rest is not null, $"{length}: {tool.StructuredContent}");
            if (rest is not null)
            {
                tool.StructuredContent!.Value.GetRawText().ShouldBe(
                    """{"code":"invalid","detail":"The arguments are too long together. Shorten search_query, or the ids if the tool has no search_query."}""");
            }

            outcomes.Add(rest is null);
        }

        outcomes.ShouldBe([true, true, true, false, false]);
    }
}
