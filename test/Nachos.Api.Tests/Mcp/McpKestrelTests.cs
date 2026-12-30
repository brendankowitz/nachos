using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Client;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What only a real server shows: its own limits, framing and Host parsing.</summary>
public sealed class McpKestrelTests
{
    private static AuthHost Listen(bool authEnabled = true, Action<KestrelServerLimits>? limits = null)
    {
        var host = McpHost.Create();
        if (limits is not null) host.ServicesOverride += services => services.Configure<KestrelServerOptions>(options => limits(options.Limits));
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

    // Text is escaped on its way to the inner request: these characters take two bytes outside and six inside.
    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, true)]
    [InlineData(false, 1, false)]
    public async Task ALargeBody_FailsOverMcpExactlyWhenItFailsOverRest(bool limited, int over, bool refused)
    {
        var text = new string('é', 500);
        var limit = await BodyLength(client => client.CreateMessagesAsync("A", "s1", [new MessageCreate(text, "p1")]));
        text += new string('x', over);
        using var host = Listen(limits: limits => limits.MaxRequestBodySize = limited ? limit : null);
        await host.SeedAll();
        var token = AuthHost.Key("admin");
        var before = (await host.Rest(token).ListMessagesAsync("A", "s1", null, new PageRequest())).Total;

        var (failed, answer) = await CallUnescaped(host, token, $$$$"""{"name":"message_add","arguments":{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"{{{{text}}}}"}]}}""");
        var stored = (await host.Rest(token).ListMessagesAsync("A", "s1", null, new PageRequest())).Total - before;
        HttpRequestException? rest = null;
        try
        {
            await host.Rest(token).CreateMessagesAsync("A", "s1", [new MessageCreate(text, "p1")]);
        }
        catch (HttpRequestException error)
        {
            rest = error;
        }

        (rest?.StatusCode).ShouldBe(refused ? HttpStatusCode.RequestEntityTooLarge : null);
        failed.ShouldBe(refused, answer.ToString());
        stored.ShouldBe(refused ? 0 : 1);
        if (rest is not null)
        {
            answer.GetProperty("code").GetString().ShouldBe("invalid");
            var detail = answer.GetProperty("detail").GetString()!;
            foreach (var message in new[] { detail, rest.Message })
            {
                message.ShouldContain(" returned 413 ");
                message.ShouldEndWith($"Request body too large. The max request body size is {limit} bytes.");
            }
        }
    }

    // Chat has a limit of its own, which replaces the server's for that route.
    [Fact]
    public async Task ALimitOfTheEndpoint_AppliesInPlaceOfTheServers()
    {
        var question = new string('é', 500);
        var length = await BodyLength(client => client.ChatAsync("A", "p1", new DialecticOptions(question, "low")));
        using var host = Listen(limits: limits => limits.MaxRequestBodySize = length - 1);
        await host.SeedAll();
        var token = AuthHost.Key("admin");

        var (failed, answer) = await CallUnescaped(host, token, $$$$"""{"name":"peer_chat","arguments":{"workspace_id":"A","peer_id":"p1","query":"{{{{question}}}}"}}""");
        var rest = await Record.ExceptionAsync(() => host.Rest(token).ChatAsync("A", "p1", new DialecticOptions(question, "low")));

        (rest as HttpRequestException)?.StatusCode.ShouldNotBe(HttpStatusCode.RequestEntityTooLarge);
        failed.ShouldBe(rest is not null, $"{answer} {rest}");
        answer.GetRawText().ShouldNotContain("too large");
    }

    // The caller is authenticated first, as over REST.
    [Theory]
    [InlineData(100, "admin", false, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(100, "admin", true, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(100, null, true, HttpStatusCode.Unauthorized)]
    [InlineData(99, "admin", false, HttpStatusCode.Created)]
    [InlineData(99, "admin", true, HttpStatusCode.Created)]
    public async Task ABodyOfUnknownLength_IsCountedToo(int length, string? key, bool known, HttpStatusCode expected)
    {
        using var host = Listen(limits: limits => limits.MaxRequestBodySize = 99);
        var token = key is null ? null : AuthHost.Key(key);
        using var inner = host.Inner(token);
        var body = Encoding.ASCII.GetBytes("""{"id":"new"}""".PadRight(length));

        var statuses = new List<HttpStatusCode>();
        foreach (var target in new HttpMessageInvoker[] { host.Http, inner.Handler })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, target == host.Http ? new Uri(host.Http.BaseAddress!, "/v3/workspaces") : new Uri("http://localhost/v3/workspaces"))
            {
                Content = known ? new ByteArrayContent(body) : new Unmeasured(body),
            };
            request.Content.Headers.ContentType = new("application/json");
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            using var response = await target.SendAsync(request, default);
            statuses.Add(response.StatusCode is HttpStatusCode.OK ? HttpStatusCode.Created : response.StatusCode);
        }

        statuses.ShouldBe([expected, expected]);
    }

    /// <summary>Calls a tool with text as it is, which the MCP client would escape too.</summary>
    private static async Task<(bool Failed, JsonElement Answer)> CallUnescaped(AuthHost host, string token, string parameters)
    {
        var (status, _, body) = await host.Post(token, new StringContent($$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{{parameters}}}""", Encoding.UTF8, "application/json"));
        status.ShouldBe(HttpStatusCode.OK, body);
        var message = JsonElement.Parse(body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..]);
        var result = message.GetProperty("result");
        return (result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetProperty("structuredContent"));
    }

    private sealed class Unmeasured(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(body).AsTask();
        protected override bool TryComputeLength(out long length) => (length = 0) > 0;
    }

    /// <summary>What the client sends for a call.</summary>
    private static async Task<long> BodyLength(Func<NachosHttpClient, Task> call)
    {
        var measure = new Measure();
        using var http = new HttpClient(measure);
        await Should.ThrowAsync<HttpRequestException>(() => call(new(http, new NachosClientOptions { BaseAddress = new Uri("http://localhost/") })));
        return measure.Length;
    }

    private sealed class Measure : HttpMessageHandler
    {
        internal long Length { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Length = (await request.Content!.ReadAsByteArrayAsync(cancellationToken)).Length;
            return new(HttpStatusCode.NotImplemented);
        }
    }
}
