using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

public sealed partial class McpMatrixTests
{
    /// <summary>An optional argument that changes the answer, over REST and through the tool.</summary>
    /// <param name="Value">The value of the argument, as JSON.</param>
    /// <param name="Arguments">The other arguments of the call, as JSON.</param>
    /// <param name="Without">The REST request without the argument.</param>
    /// <param name="With">The REST request with it.</param>
    private sealed record OptionalCase(string Tool, string Argument, string Value, string Arguments, Rest Without, Rest With);

    private static readonly OptionalCase[] OptionalArguments =
    [
        new("workspace_queue_status", "observer_id", "\"p2\"", """{"workspace_id":"A"}""",
            new("GET", A + "/queue/status"), new("GET", A + "/queue/status?observer_id=p2")),
        new("workspace_queue_status", "sender_id", "\"p2\"", """{"workspace_id":"A"}""",
            new("GET", A + "/queue/status"), new("GET", A + "/queue/status?sender_id=p2")),
        new("workspace_queue_status", "session_id", "\"s1\"", """{"workspace_id":"A"}""",
            new("GET", A + "/queue/status"), new("GET", A + "/queue/status?session_id=s1")),
        new("workspace_search", "limit", """1""", """{"workspace_id":"A","query":"hello"}""",
            new("POST", A + "/search", """{"query":"hello"}"""), new("POST", A + "/search", """{"query":"hello","limit":1}""")),
        new("workspace_search", "filters", """{"peer_id":"p2"}""", """{"workspace_id":"A","query":"hello"}""",
            new("POST", A + "/search", """{"query":"hello"}"""), new("POST", A + "/search", """{"query":"hello","filters":{"peer_id":"p2"}}""")),
        new("peer_get_card", "target", "\"p2\"", """{"workspace_id":"A","peer_id":"p1"}""",
            new("GET", A + "/peers/p1/card"), new("GET", A + "/peers/p1/card?target=p2")),
        new("peer_list", "page", """2""", """{"workspace_id":"A","size":2}""",
            new("POST", A + "/peers/list?size=2", """{}"""), new("POST", A + "/peers/list?size=2&page=2", """{}""")),
        new("peer_list", "size", """1""", """{"workspace_id":"A"}""",
            new("POST", A + "/peers/list?size=20", """{}"""), new("POST", A + "/peers/list?size=1", """{}""")),
        new("peer_list", "reverse", """true""", """{"workspace_id":"A"}""",
            new("POST", A + "/peers/list?size=20", """{}"""), new("POST", A + "/peers/list?size=20&reverse=true", """{}""")),
        new("peer_list", "filters", """{"metadata":{"team":"support"}}""", """{"workspace_id":"A"}""",
            new("POST", A + "/peers/list?size=20", """{}"""), new("POST", A + "/peers/list?size=20", """{"filters":{"metadata":{"team":"support"}}}""")),
        new("peer_list_sessions", "page", """2""", """{"workspace_id":"A","peer_id":"p1","size":1}""",
            new("POST", A + "/peers/p1/sessions?size=1", """{}"""), new("POST", A + "/peers/p1/sessions?size=1&page=2", """{}""")),
        new("peer_list_sessions", "size", """1""", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/sessions?size=20", """{}"""), new("POST", A + "/peers/p1/sessions?size=1", """{}""")),
        new("peer_list_sessions", "reverse", """true""", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/sessions?size=20", """{}"""), new("POST", A + "/peers/p1/sessions?size=20&reverse=true", """{}""")),
        new("peer_list_sessions", "filters", """{"id":"s2"}""", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/sessions?size=20", """{}"""), new("POST", A + "/peers/p1/sessions?size=20", """{"filters":{"id":"s2"}}""")),
        new("peer_chat", "target", "\"p2\"", """{"workspace_id":"A","peer_id":"p1","query":"tea?"}""",
            new("POST", A + "/peers/p1/chat", """{"query":"tea?"}"""), new("POST", A + "/peers/p1/chat", """{"query":"tea?","target":"p2"}""")),
        new("peer_chat", "session_id", "\"s1\"", """{"workspace_id":"A","peer_id":"p1","query":"tea?"}""",
            new("POST", A + "/peers/p1/chat", """{"query":"tea?"}"""), new("POST", A + "/peers/p1/chat", """{"query":"tea?","session_id":"s1"}""")),
        new("peer_chat", "reasoning_level", "\"high\"", """{"workspace_id":"A","peer_id":"p1","query":"tea?"}""",
            new("POST", A + "/peers/p1/chat", """{"query":"tea?"}"""), new("POST", A + "/peers/p1/chat", """{"query":"tea?","reasoning_level":"high"}""")),
        new("peer_get_context", "target", "\"p2\"", """{"workspace_id":"A","peer_id":"p1"}""",
            new("GET", A + "/peers/p1/context"), new("GET", A + "/peers/p1/context?target=p2")),
        new("peer_get_context", "search_query", "\"fact 0\"", """{"workspace_id":"A","peer_id":"p1","max_conclusions":1}""",
            new("GET", A + "/peers/p1/context?max_conclusions=1"), new("GET", A + "/peers/p1/context?max_conclusions=1&search_query=fact%200")),
        new("peer_get_context", "max_conclusions", """2""", """{"workspace_id":"A","peer_id":"p1"}""",
            new("GET", A + "/peers/p1/context"), new("GET", A + "/peers/p1/context?max_conclusions=2")),
        new("peer_get_representation", "target", "\"p2\"", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/representation", """{}"""), new("POST", A + "/peers/p1/representation", """{"target":"p2"}""")),
        new("peer_get_representation", "session_id", "\"s1\"", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/representation", """{}"""), new("POST", A + "/peers/p1/representation", """{"session_id":"s1"}""")),
        new("peer_get_representation", "search_query", "\"fact 0\"", """{"workspace_id":"A","peer_id":"p1","max_conclusions":1}""",
            new("POST", A + "/peers/p1/representation", """{"max_conclusions":1}"""), new("POST", A + "/peers/p1/representation", """{"max_conclusions":1,"search_query":"fact 0"}""")),
        new("peer_get_representation", "max_conclusions", """2""", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/representation", """{}"""), new("POST", A + "/peers/p1/representation", """{"max_conclusions":2}""")),
        new("peer_get_representation", "filters", """{"session_id":"s1"}""", """{"workspace_id":"A","peer_id":"p1"}""",
            new("POST", A + "/peers/p1/representation", """{}"""), new("POST", A + "/peers/p1/representation", """{"filters":{"session_id":"s1"}}""")),
        new("peer_search", "limit", """1""", """{"workspace_id":"A","peer_id":"p1","query":"hello"}""",
            new("POST", A + "/peers/p1/search", """{"query":"hello"}"""), new("POST", A + "/peers/p1/search", """{"query":"hello","limit":1}""")),
        new("peer_search", "filters", """{"peer_id":"p2"}""", """{"workspace_id":"A","peer_id":"p1","query":"hello"}""",
            new("POST", A + "/peers/p1/search", """{"query":"hello"}"""), new("POST", A + "/peers/p1/search", """{"query":"hello","filters":{"peer_id":"p2"}}""")),
        new("session_list", "page", """2""", """{"workspace_id":"A","size":1}""",
            new("POST", A + "/sessions/list?size=1", """{}"""), new("POST", A + "/sessions/list?size=1&page=2", """{}""")),
        new("session_list", "size", """1""", """{"workspace_id":"A"}""",
            new("POST", A + "/sessions/list?size=20", """{}"""), new("POST", A + "/sessions/list?size=1", """{}""")),
        new("session_list", "reverse", """true""", """{"workspace_id":"A"}""",
            new("POST", A + "/sessions/list?size=20", """{}"""), new("POST", A + "/sessions/list?size=20&reverse=true", """{}""")),
        new("session_list", "filters", """{"peer_id":"p2"}""", """{"workspace_id":"A"}""",
            new("POST", A + "/sessions/list?size=20", """{}"""), new("POST", A + "/sessions/list?size=20", """{"filters":{"peer_id":"p2"}}""")),
        new("session_list_peers", "page", """2""", """{"workspace_id":"A","session_id":"s1","size":1}""",
            new("GET", A + "/sessions/s1/peers?size=1"), new("GET", A + "/sessions/s1/peers?size=1&page=2")),
        new("session_list_peers", "size", """1""", """{"workspace_id":"A","session_id":"s1"}""",
            new("GET", A + "/sessions/s1/peers?size=20"), new("GET", A + "/sessions/s1/peers?size=1")),
        new("session_search", "limit", """1""", """{"workspace_id":"A","session_id":"s1","query":"hello"}""",
            new("POST", A + "/sessions/s1/search", """{"query":"hello"}"""), new("POST", A + "/sessions/s1/search", """{"query":"hello","limit":1}""")),
        new("session_search", "filters", """{"peer_id":"p2"}""", """{"workspace_id":"A","session_id":"s1","query":"hello"}""",
            new("POST", A + "/sessions/s1/search", """{"query":"hello"}"""), new("POST", A + "/sessions/s1/search", """{"query":"hello","filters":{"peer_id":"p2"}}""")),
        new("session_get_context", "tokens", """60""", """{"workspace_id":"A","session_id":"s1"}""",
            new("GET", A + "/sessions/s1/context?tokens=4000"), new("GET", A + "/sessions/s1/context?tokens=60")),
        new("session_get_context", "summary", """false""", """{"workspace_id":"A","session_id":"s1"}""",
            new("GET", A + "/sessions/s1/context?tokens=4000"), new("GET", A + "/sessions/s1/context?tokens=4000&summary=false")),
        new("session_get_context", "peer_target", "\"p1\"", """{"workspace_id":"A","session_id":"s1"}""",
            new("GET", A + "/sessions/s1/context?tokens=4000"), new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1")),
        new("session_get_context", "peer_perspective", "\"p2\"", """{"workspace_id":"A","session_id":"s1","peer_target":"p1"}""",
            new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1"), new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1&peer_perspective=p2")),
        new("session_get_context", "search_query", "\"fact 0\"", """{"workspace_id":"A","session_id":"s1","peer_target":"p1"}""",
            new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1"), new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1&search_query=fact%200")),
        new("session_get_context", "limit_to_session", """true""", """{"workspace_id":"A","session_id":"s1","peer_target":"p1"}""",
            new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1"), new("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1&limit_to_session=true")),
        new("message_list", "page", """2""", """{"workspace_id":"A","session_id":"s1","size":2}""",
            new("POST", A + "/sessions/s1/messages/list?size=2", """{}"""), new("POST", A + "/sessions/s1/messages/list?size=2&page=2", """{}""")),
        new("message_list", "size", """1""", """{"workspace_id":"A","session_id":"s1"}""",
            new("POST", A + "/sessions/s1/messages/list?size=20", """{}"""), new("POST", A + "/sessions/s1/messages/list?size=1", """{}""")),
        new("message_list", "reverse", """true""", """{"workspace_id":"A","session_id":"s1"}""",
            new("POST", A + "/sessions/s1/messages/list?size=20", """{}"""), new("POST", A + "/sessions/s1/messages/list?size=20&reverse=true", """{}""")),
        new("message_list", "filters", """{"peer_id":"p2"}""", """{"workspace_id":"A","session_id":"s1"}""",
            new("POST", A + "/sessions/s1/messages/list?size=20", """{}"""), new("POST", A + "/sessions/s1/messages/list?size=20", """{"filters":{"peer_id":"p2"}}""")),
        new("conclusion_list", "page", """2""", """{"workspace_id":"A","size":2}""",
            new("POST", A + "/conclusions/list?size=2", """{}"""), new("POST", A + "/conclusions/list?size=2&page=2", """{}""")),
        new("conclusion_list", "size", """1""", """{"workspace_id":"A"}""",
            new("POST", A + "/conclusions/list?size=20", """{}"""), new("POST", A + "/conclusions/list?size=1", """{}""")),
        new("conclusion_list", "reverse", """true""", """{"workspace_id":"A"}""",
            new("POST", A + "/conclusions/list?size=20", """{}"""), new("POST", A + "/conclusions/list?size=20&reverse=true", """{}""")),
        new("conclusion_list", "filters", """{"observer_id":"p2"}""", """{"workspace_id":"A"}""",
            new("POST", A + "/conclusions/list?size=20", """{}"""), new("POST", A + "/conclusions/list?size=20", """{"filters":{"observer_id":"p2"}}""")),
        new("conclusion_query", "limit", """1""", """{"workspace_id":"A","query":"fact 0"}""",
            new("POST", A + "/conclusions/query", """{"query":"fact 0"}"""), new("POST", A + "/conclusions/query", """{"query":"fact 0","top_k":1}""")),
        new("conclusion_query", "filters", """{"observer_id":"p2"}""", """{"workspace_id":"A","query":"fact 0"}""",
            new("POST", A + "/conclusions/query", """{"query":"fact 0"}"""), new("POST", A + "/conclusions/query", """{"query":"fact 0","filters":{"observer_id":"p2"}}""")),
    ];

    [Fact]
    public async Task EveryOptionalArgument_ChangesTheAnswerAsOverRest()
    {
        using var host = McpHost.Create();
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            ChatApiTest.UseChatClient(collection, new DigestChatClient());
        };
        await SeedForArguments(host);
        var token = AuthHost.Key("admin");
        await using var mcp = await host.Connect(token);
        foreach (var entry in OptionalArguments)
        {
            var name = $"{entry.Tool} {entry.Argument}";
            var arguments = JsonNode.Parse(entry.Arguments)!.AsObject();
            arguments.ContainsKey(entry.Argument).ShouldBeFalse(name);
            var without = await Compare(entry.Without, arguments);
            arguments[entry.Argument] = JsonNode.Parse(entry.Value);
            var with = await Compare(entry.With, arguments);
            // What a tool that lost the argument would answer: the difference must not only be that it repeats its arguments.
            var lost = JsonSerializer.SerializeToElement(Counterparts[entry.Tool]([without], arguments));
            JsonElement.DeepEquals(lost, JsonSerializer.SerializeToElement(Counterparts[entry.Tool]([with], arguments)))
                .ShouldBeFalse($"{name} does not change the answer: {with}");

            async Task<JsonElement> Compare(Rest request, JsonObject call)
            {
                var (status, rest) = await Send(host, token, request.Method, request.Path, request.Body);
                status.ShouldBe(HttpStatusCode.OK, $"{name} {rest}");
                var result = await mcp.CallToolAsync(entry.Tool, call.ToDictionary(a => a.Key, a => (object?)a.Value));
                result.IsError.ShouldNotBe(true, name);
                var expected = JsonSerializer.SerializeToElement(Counterparts[entry.Tool]([rest], call));
                JsonElement.DeepEquals(result.StructuredContent!.Value, expected)
                    .ShouldBeTrue($"{name} {call.ToJsonString()}\n{result.StructuredContent}\n{expected}");
                return rest;
            }
        }
    }

    [Fact]
    public void EveryOptionalArgument_HasACase()
    {
        using var host = McpHost.Create();
        OptionalArguments.Select(entry => $"{entry.Tool} {entry.Argument}").Concat(OptionalWrites.Select(entry => $"{entry.With.Tool} {entry.Argument}")).ShouldBe(host.Tools().SelectMany(tool =>
        {
            var schema = tool.ProtocolTool.InputSchema;
            var required = schema.GetProperty("required").EnumerateArray().Select(name => name.GetString()).ToHashSet();
            return schema.GetProperty("properties").EnumerateObject().Where(argument => !required.Contains(argument.Name))
                .Select(argument => $"{tool.ProtocolTool.Name} {argument.Name}");
        }), ignoreOrder: true);
    }

    /// <summary>Enough of everything that each argument selects something else than its absence does.</summary>
    private static async Task SeedForArguments(AuthHost host)
    {
        await host.Seed();
        var admin = host.Rest(AuthHost.Key("admin"));
        await admin.UpdatePeerAsync("A", "p2", new() { ["team"] = "support" });
        await admin.GetOrCreatePeerAsync("A", "p3");
        await admin.AddSessionPeersAsync("A", "s1", new Dictionary<string, SessionPeerConfig> { ["p2"] = new(ObserveOthers: true) });
        await admin.GetOrCreateSessionAsync("A", "s2", peers: new Dictionary<string, SessionPeerConfig> { ["p1"] = new() });
        await admin.CreateMessagesAsync("A", "s2", [new MessageCreate("hello again", "p1")]);
        await admin.CreateMessagesAsync("A", "s1", [new MessageCreate("hello from p1", "p1"), new MessageCreate("hello from p2", "p2")]);
        await host.SeedSummary("what was said before");
        await admin.CreateMessagesAsync("A", "s1", [.. Enumerable.Range(0, 5).Select(i =>
            new MessageCreate($"hello {i} " + string.Concat(Enumerable.Repeat("remembering ", 20)), "p1"))]);
        // More than a representation holds, and only the oldest were stated in s1.
        await admin.CreateConclusionsAsync("A", [.. Enumerable.Range(0, 30).Select(i =>
            new ConclusionCreate($"fact {i}", "p1", "p1", i < 3 ? "s1" : null))]);
        await admin.CreateConclusionsAsync("A", [new ConclusionCreate("p2 likes coffee", "p1", "p2"), new ConclusionCreate("p1 likes tea", "p2", "p1")]);
        await admin.SetPeerCardAsync("A", "p1", ["about itself"]);
        await admin.SetPeerCardAsync("A", "p1", ["about p2"], "p2");
    }

    /// <summary>A model whose answer is a digest of all it was asked, so that a different question gives a different answer.</summary>
    private sealed class DigestChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', messages.Select(message => message.Text))))))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
