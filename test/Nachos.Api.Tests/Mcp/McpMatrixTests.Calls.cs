using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nachos.Api.Tests.Mcp;

public sealed partial class McpMatrixTests
{
    /// <summary>One request over REST; {m1}, {m2}, {c1} and {c2} in it stand for the seeded ids.</summary>
    private sealed record Rest(string Method, string Path, string? Body = null);

    /// <param name="Tool">The tool.</param>
    /// <param name="Allowed">The credentials the call succeeds for, so that REST and the tool cannot be wrong together.</param>
    /// <param name="Requests">The REST requests with the same outcome: the first that fails, or else all of them.</param>
    /// <param name="Arguments">The arguments of the tool, as JSON.</param>
    private sealed record Call(string Tool, string[] Allowed, Rest[] Requests, string Arguments)
    {
        public Call(string tool, string[] allowed, Rest request, string arguments) : this(tool, allowed, [request], arguments) { }
    }

    private const string A = "/v3/workspaces/A";

    private static readonly string[] No = [], Workspace = ["admin", "workspace"], P1 = [.. Workspace, "peer", "scoped-admin"],
        P2 = [.. Workspace, "nonmember"], S1 = [.. P1, "session"], S2 = [.. P2, "wrong-session"];

    private static readonly string[] MessageFields = ["id", "peer_id", "created_at", "token_count", "content"];

    /// <summary>For every tool, its whole result as made from the answers of its REST requests and its arguments.</summary>
    private static readonly Dictionary<string, Func<JsonElement[], JsonObject, JsonObject>> Counterparts = new()
    {
        ["workspace_queue_status"] = (rest, args) => Join(Pick(args, "workspace_id"), All(rest[0])),
        ["peer_get_card"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id"), Target(args), Pick(rest[0], "peer_card")),
        ["session_get_context"] = (rest, args) => Join(Pick(args, "workspace_id"),
            Pick(rest[0], "summary", "peer_representation", "peer_card"),
            new() { ["session_id"] = rest[0].GetProperty("id").GetString(), ["messages"] = Each(rest[0].GetProperty("messages"), MessageFields) }),
        ["workspace_inspect"] = (rest, args) => Join(Pick(args, "workspace_id"), new()
        {
            ["total_peers"] = rest[0].GetProperty("total").GetInt64(),
            ["total_sessions"] = rest[1].GetProperty("total").GetInt64(),
            ["total_conclusions"] = rest[2].GetProperty("total").GetInt64(),
        }, Pick(rest[3], "total_work_units", "completed_work_units", "in_progress_work_units", "pending_work_units")),
        ["workspace_search"] = (rest, args) => Join(Pick(args, "workspace_id"),
            new() { ["messages"] = Each(rest[0], [.. MessageFields, "session_id"]) }),
    };

    private static readonly Call[] Calls =
    [
        new("workspace_queue_status", Workspace, new Rest("GET", A + "/queue/status"), """{"workspace_id":"A"}"""),
        new("workspace_queue_status", Workspace, new Rest("GET", A + "/queue/status?session_id=s1&sender_id=p1&observer_id=p1"),
            """{"workspace_id":"A","session_id":"s1","sender_id":"p1","observer_id":"p1"}"""),
        new("workspace_queue_status", No, new Rest("GET", "/v3/workspaces/missing/queue/status"), """{"workspace_id":"missing"}"""),
        new("workspace_queue_status", No, new Rest("GET", "/v3/workspaces/not%20an%20id/queue/status"), """{"workspace_id":"not an id"}"""),

        new("workspace_inspect", Workspace, Inspect("A"), """{"workspace_id":"A"}"""),
        new("workspace_inspect", No, Inspect("missing"), """{"workspace_id":"missing"}"""),

        new("workspace_search", Workspace, new Rest("POST", A + "/search", """{"query":"hello","limit":10}"""),
            """{"workspace_id":"A","query":"hello"}"""),
        new("workspace_search", Workspace, new Rest("POST", A + "/search", """{"query":"hello","limit":1,"filters":{"peer_id":"p2"}}"""),
            """{"workspace_id":"A","query":"hello","limit":1,"filters":{"peer_id":"p2"}}"""),
        new("workspace_search", Workspace, new Rest("POST", A + "/search", """{"query":" "}"""), """{"workspace_id":"A","query":" "}"""),
        new("workspace_search", No, new Rest("POST", A + "/search", """{"query":"hello","limit":0}"""),
            """{"workspace_id":"A","query":"hello","limit":0}"""),
        new("workspace_search", No, new Rest("POST", A + "/search", """{"query":"hello","filters":{"peer_id":{"gt":1}}}"""),
            """{"workspace_id":"A","query":"hello","filters":{"peer_id":{"gt":1}}}"""),
        new("workspace_search", No, new Rest("POST", "/v3/workspaces/missing/search", """{"query":"hello"}"""),
            """{"workspace_id":"missing","query":"hello"}"""),

        new("peer_get_card", P1, new Rest("GET", A + "/peers/p1/card"), """{"workspace_id":"A","peer_id":"p1"}"""),
        new("peer_get_card", P1, new Rest("GET", A + "/peers/p1/card?target=p2"), """{"workspace_id":"A","peer_id":"p1","target":"p2"}"""),
        new("peer_get_card", P2, new Rest("GET", A + "/peers/p2/card"), """{"workspace_id":"A","peer_id":"p2"}"""),
        new("peer_get_card", Workspace, new Rest("GET", A + "/peers/missing/card"), """{"workspace_id":"A","peer_id":"missing"}"""),
        // An escaped slash stays part of the id: it must not turn into another route.
        new("peer_get_card", No, new Rest("GET", A + "/peers/p1%2Fcontext/card"), """{"workspace_id":"A","peer_id":"p1/context"}"""),

        new("session_get_context", S1, new Rest("GET", A + "/sessions/s1/context?tokens=4000"), """{"workspace_id":"A","session_id":"s1"}"""),
        new("session_get_context", S2, new Rest("GET", A + "/sessions/s2/context?tokens=4000"), """{"workspace_id":"A","session_id":"s2"}"""),
        new("session_get_context", No, new Rest("GET", A + "/sessions/missing/context?tokens=4000"),
            """{"workspace_id":"A","session_id":"missing"}"""),
        new("session_get_context", No, new Rest("GET", A + "/sessions/s1/context?tokens=0"),
            """{"workspace_id":"A","session_id":"s1","tokens":0}"""),
        new("session_get_context", P1, new Rest("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1&summary=false"),
            """{"workspace_id":"A","session_id":"s1","peer_target":"p1","summary":false}"""),
        new("session_get_context", P1, new Rest("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p2&peer_perspective=p1&search_query=tea"),
            """{"workspace_id":"A","session_id":"s1","peer_target":"p2","peer_perspective":"p1","search_query":"tea"}"""),
        new("session_get_context", Workspace, new Rest("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p2"),
            """{"workspace_id":"A","session_id":"s1","peer_target":"p2"}"""),
        new("session_get_context", S1, new Rest("GET", A + "/sessions/s1/context?tokens=4000&peer_target=p1&limit_to_session=true"),
            """{"workspace_id":"A","session_id":"s1","peer_target":"p1","limit_to_session":true}"""),
    ];

    private static Rest[] Inspect(string workspace) =>
    [
        new("POST", $"/v3/workspaces/{workspace}/peers/list?size=1", "{}"),
        new("POST", $"/v3/workspaces/{workspace}/sessions/list?size=1", "{}"),
        new("POST", $"/v3/workspaces/{workspace}/conclusions/list?size=1", "{}"),
        new("GET", $"/v3/workspaces/{workspace}/queue/status"),
    ];

    private static JsonObject Pick(JsonElement source, params string[] names) =>
        new(names.Select(name => KeyValuePair.Create(name, JsonSerializer.SerializeToNode(source.GetProperty(name)))));

    private static JsonObject Pick(JsonObject source, params string[] names) =>
        new(names.Select(name => KeyValuePair.Create(name, source[name]?.DeepClone())));

    private static JsonObject All(JsonElement source) => JsonObject.Create(source)!;

    private static JsonArray Each(JsonElement list, params string[] names) =>
        new([.. list.EnumerateArray().Select(entry => (JsonNode)Pick(entry, names))]);

    private static JsonObject Target(JsonObject args) => new() { ["target"] = (args["target"] ?? args["peer_id"])!.DeepClone() };

    private static JsonObject Join(params JsonObject[] parts) =>
        new(parts.SelectMany(part => part).Select(member => KeyValuePair.Create(member.Key, member.Value?.DeepClone())));
}
