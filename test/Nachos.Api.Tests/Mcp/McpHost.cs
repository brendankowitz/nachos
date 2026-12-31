using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Client;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>The real API host with real keys, plus the ways a test reaches <c>/mcp</c>, REST and the in-process handler.</summary>
internal static class McpHost
{
    internal const string Url = "/mcp";

    /// <summary>
    /// A host whose <paramref name="probe"/> sees the HttpContext of every /v3 request, inner ones included. It offers every
    /// tool, those that are off by default too.
    /// </summary>
    internal static AuthHost Create(Func<HttpContext, Task>? probe = null, OfflineEntra? entra = null, LogCapture? logs = null) => new()
    {
        Entra = entra,
        ConfigurationOverride = Switches("true", "true"),
        ServicesOverride = services =>
        {
            if (probe is not null) services.AddSingleton<IAuthorizationHandler>(new Probe(probe));
            if (logs is not null) services.AddSingleton<ILoggerProvider>(logs);
        },
    };

    internal static Action<IConfigurationBuilder> Switches(string? deletes, string? dreams) => configuration => configuration.AddInMemoryCollection(
        new Dictionary<string, string?> { ["Nachos:Mcp:EnableDeletes"] = deletes, ["Nachos:Mcp:EnableDreams"] = dreams }.Where(entry => entry.Value is not null));

    internal static void UseClock(this AuthHost host, TimeProvider clock)
    {
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            collection.AddSingleton(clock);
        };
    }

    /// <summary>Gives the tools a client whose every call has this outcome, whatever the store holds.</summary>
    internal static void AnswerToolsWith(this AuthHost host, Func<Task> outcome) => host.AnswerToolsWith(_ => outcome());

    /// <summary>The same, with an outcome for each method of the client.</summary>
    internal static void AnswerToolsWith(this AuthHost host, Func<string, Task> outcome)
    {
        var client = DispatchProxy.Create<INachosClient, FixedClient>();
        ((FixedClient)(object)client).Outcome = outcome;
        host.AnswerToolsWith(new ToolClient(client));
    }

    internal static void AnswerToolsWith(this AuthHost host, ToolClient client)
    {
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            collection.AddScoped(_ => client);
        };
    }

    /// <summary>The ids the store chose: a message of each session, and what p1 concluded about itself in s1 and about p2.</summary>
    internal sealed record Seeded(string Message1, string Message2, string Conclusion1, string Conclusion2)
    {
        /// <summary>Puts the ids in place of {m1}, {m2}, {c1} and {c2}.</summary>
        internal string Fill(string text) => text.Replace("{m1}", Message1, StringComparison.Ordinal)
            .Replace("{m2}", Message2, StringComparison.Ordinal).Replace("{c1}", Conclusion1, StringComparison.Ordinal)
            .Replace("{c2}", Conclusion2, StringComparison.Ordinal);
    }

    /// <summary>
    /// A: s1 (p1, one message) and s2 (p2). B exists too. p1 has a card, a view of p2 and conclusions. Everything that can
    /// have metadata has some.
    /// </summary>
    internal static async Task<Seeded> SeedAll(this AuthHost host)
    {
        await host.Seed();
        var admin = host.Rest(AuthHost.Key("admin"));
        await admin.GetOrCreateSessionAsync("A", "s2", peers: new Dictionary<string, SessionPeerConfig> { ["p2"] = new() });
        await admin.UpdatePeerAsync("A", "p1", Metadata());
        await admin.UpdateSessionAsync("A", "s1", Metadata());
        var first = await admin.CreateMessagesAsync("A", "s1", [new MessageCreate("hello from p1", "p1", Metadata())]);
        var second = await admin.CreateMessagesAsync("A", "s2", [new MessageCreate("hello from p2", "p2", Metadata())]);
        var conclusions = await admin.CreateConclusionsAsync("A",
            [new ConclusionCreate("p1 likes tea", "p1", "p1", "s1"), new ConclusionCreate("p2 likes coffee", "p1", "p2"),
                new ConclusionCreate("p1 works at night", "p2", "p1"), new ConclusionCreate("p1 speaks Danish", "p1", "p1")]);
        // So that there are three peers, two sessions and four conclusions: no count can stand in for another.
        await admin.GetOrCreatePeerAsync("A", "p3");
        await admin.SetPeerCardAsync("A", "p1", ["likes tea"]);
        await admin.SetPeerCardAsync("A", "p1", ["p2 likes coffee"], "p2");
        return new(first[0].Id, second[0].Id, conclusions[0].Id, conclusions[1].Id);

        static JsonObject Metadata() => new() { ["seeded-key"] = "seeded-value" };
    }

    /// <summary>Adds a message to s1 and saves a summary that covers it, as the summarizer would.</summary>
    internal static async Task SeedSummary(this AuthHost host, string text)
    {
        var intent = new SummaryIntent(1, 1);
        var message = (await host.Store.Messages.AppendAsync("A", "s1",
            new MessageAppend([new NewMessage("p1", "covered", 1, null, null)], Summary: intent), default))[^1];
        var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Summary] = WorkBatchPolicy.Immediate };
        var lease = (await host.Store.WorkQueue.TryAcquireAsync("test", policy, TimeSpan.FromMinutes(5), default)).ShouldNotBeNull();
        await host.Store.Summaries.SaveAsync(lease, "A", "s1",
            [new(SummaryKind.Short, text, message.PublicId, message.Seq, 5)], default);
    }

    internal static NachosHttpClient Rest(this AuthHost host, string? token)
    {
        var http = host.CreateClient();
        return new(http, new NachosClientOptions { BaseAddress = http.BaseAddress!, ApiKey = token });
    }

    internal static async Task<McpClient> Connect(this AuthHost host, string? token)
    {
        var http = host.CreateClient();
        if (token is not null) http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return await McpClient.CreateAsync(new HttpClientTransport(
            new() { Endpoint = new Uri(http.BaseAddress!, Url), TransportMode = HttpTransportMode.StreamableHttp }, http));
    }

    /// <summary>One raw JSON-RPC POST, for what the SDK client hides (headers, exact bytes, other verbs).</summary>
    internal static async Task<(HttpStatusCode Status, HttpResponseHeaders Headers, string Body)> Post(
        this AuthHost host, string? token, HttpContent content, string url = Url, Action<HttpRequestMessage>? configure = null,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        configure?.Invoke(request);
        using var response = await host.Http.SendAsync(request, ct);
        return (response.StatusCode, response.Headers, await response.Content.ReadAsStringAsync(ct));
    }

    internal static StringContent Rpc(string method, object? parameters = null) =>
        new(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }),
            Encoding.UTF8, "application/json");

    internal static StringContent CallContext(string session = "s1") => Rpc("tools/call",
        new { name = "session_get_context", arguments = new { workspace_id = "A", session_id = session } });

    /// <summary>Every tool the host offers, before any is hidden from a caller.</summary>
    internal static McpServerTool[] Tools(this AuthHost host)
    {
        McpServerTool[] tools = [.. host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!];
        tools.ShouldNotBeEmpty();
        return tools;
    }

    /// <summary>A value for every argument the tool requires, with which the call succeeds.</summary>
    internal static JsonObject Required(McpServerTool tool, Seeded seeded)
    {
        var schema = tool.ProtocolTool.InputSchema;
        return new(schema.GetProperty("required").EnumerateArray().Select(name => name.GetString()!).Select(name =>
            KeyValuePair.Create(name, (JsonNode?)(name switch
            {
                "workspace_id" => "A",
                "session_id" => "s1",
                "peer_id" => "p1",
                "message_id" => seeded.Message1,
                "conclusion_id" => seeded.Conclusion1,
                "query" => "tea",
                "dream_type" => "omni",
                "observer" => "p1",
                "peer_card" => new JsonArray("likes tea"),
                "peer_ids" => new JsonArray("p1"),
                "peers" => new JsonArray(new JsonObject { ["peer_id"] = "p1" }),
                "messages" => new JsonArray(new JsonObject { ["peer_id"] = "p1", ["content"] = "hello again" }),
                "conclusions" => new JsonArray(new JsonObject { ["content"] = "p1 likes cake", ["observer_id"] = "p1", ["observed_id"] = "p1" }),
                _ => throw new InvalidOperationException($"{tool.ProtocolTool.Name}.{name}: add a value here."),
            }))));
    }

    /// <summary>The in-process handler as a request with this token gets it, in a scope of its own.</summary>
    internal static InnerClient Inner(this AuthHost host, string? token) => new(host.Services, token, capture: true);

    /// <summary>The same in a scope that no <c>/mcp</c> request ever filled.</summary>
    internal static InnerClient Unfilled(this AuthHost host) => new(host.Services, null, capture: false);

    internal sealed class InnerClient : IDisposable
    {
        private readonly IServiceScope _scope;

        internal InnerClient(IServiceProvider services, string? token, bool capture)
        {
            _scope = services.CreateScope();
            IHeaderDictionary headers = new HeaderDictionary();
            if (token is not null) headers.Authorization = "Bearer " + token;
            if (capture) _scope.ServiceProvider.GetRequiredService<McpCaller>().Capture(headers);
            Handler = new(_scope.ServiceProvider.GetRequiredService<InProcessHandler>(), disposeHandler: false);
            Http = new HttpClient(_scope.ServiceProvider.GetRequiredService<InProcessHandler>(), disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            Client = new(Http, new NachosClientOptions { BaseAddress = new Uri("http://localhost/") });
        }

        internal IServiceProvider Services => _scope.ServiceProvider;

        /// <summary>The bare handler: HttpClient adds behaviour of its own, such as checking for cancellation.</summary>
        internal HttpMessageInvoker Handler { get; }
        internal HttpClient Http { get; }
        internal NachosHttpClient Client { get; }

        public void Dispose()
        {
            Handler.Dispose();
            Http.Dispose();
            _scope.Dispose();
        }
    }

#pragma warning disable CA1852 // DispatchProxy derives from this class.
    internal class FixedClient : DispatchProxy
#pragma warning restore CA1852
    {
        internal Func<string, Task> Outcome { get; set; } = null!;

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => Outcome(targetMethod!.Name);
    }

    // Runs inside the pipeline, for every /v3 request that reaches authorization, and decides nothing.
    private sealed class Probe(Func<HttpContext, Task> probe) : IAuthorizationHandler
    {
        public Task HandleAsync(AuthorizationHandlerContext context) => probe((HttpContext)context.Resource!);
    }
}
