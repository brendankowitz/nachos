using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nachos.Api.Tests.Mcp;

public sealed partial class McpMatrixTests
{
    /// <summary>One request over REST; {m1}, {m2}, {c1} and {c2} in it stand for the seeded ids; Key is an idempotency key.</summary>
    private sealed record Rest(string Method, string Path, string? Body = null, string? Key = null);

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

    private static readonly string[] ConclusionFields =
        ["id", "observer_id", "observed_id", "session_id", "level", "times_derived", "created_at", "content"];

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
        ["peer_list"] = (rest, args) => Join(Pick(args, "workspace_id"), Paged(rest[0], "peers", "id", "created_at")),
        ["peer_list_sessions"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id"),
            Paged(rest[0], "sessions", "id", "is_active", "created_at")),
        ["peer_chat"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id", "session_id"), Target(args), Pick(rest[0], "content")),
        ["peer_get_context"] = (rest, args) => Join(Pick(args, "workspace_id"), Pick(rest[0], "peer_id", "representation", "peer_card"),
            new() { ["target"] = rest[0].GetProperty("target_id").GetString() }),
        ["peer_get_representation"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id", "session_id"), Target(args),
            Pick(rest[0], "representation")),
        ["peer_search"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id"),
            new() { ["messages"] = Each(rest[0], [.. MessageFields, "session_id"]) }),
        ["session_list"] = (rest, args) => Join(Pick(args, "workspace_id"), Paged(rest[0], "sessions", "id", "is_active", "created_at")),
        ["session_list_peers"] = (rest, args) => Join(Pick(args, "workspace_id", "session_id"), Paged(rest[0], "peers", "id", "created_at")),
        ["session_search"] = (rest, args) => Join(Pick(args, "workspace_id", "session_id"), new() { ["messages"] = Each(rest[0], MessageFields) }),
        ["message_list"] = (rest, args) => Join(Pick(args, "workspace_id", "session_id"), Paged(rest[0], "messages", MessageFields)),
        ["message_get"] = (rest, args) => Pick(rest[0], [.. MessageFields, "workspace_id", "session_id", "metadata"]),
        ["conclusion_list"] = (rest, args) => Join(Pick(args, "workspace_id"), Paged(rest[0], "conclusions", ConclusionFields)),
        ["conclusion_query"] = (rest, args) => Join(Pick(args, "workspace_id"), new() { ["conclusions"] = Each(rest[0], ConclusionFields) }),
        ["conclusion_get"] = (rest, args) => Join(Pick(args, "workspace_id"), Optional(rest[0], "source_message_ids"),
            Pick(rest[0], [.. ConclusionFields, "source_ids"])),
        ["workspace_search"] = (rest, args) => Join(Pick(args, "workspace_id"),
            new() { ["messages"] = Each(rest[0], [.. MessageFields, "session_id"]) }),
        ["peer_create"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id"), Pick(rest[0], "created_at")),
        ["peer_set_card"] = (rest, args) => Join(Pick(args, "workspace_id", "peer_id"), Target(args)),
        ["session_create"] = (rest, args) => Join(Pick(args, "workspace_id", "session_id"), Pick(rest[0], "is_active", "created_at")),
        ["session_add_peers"] = (rest, args) => Pick(args, "workspace_id", "session_id"),
        ["session_remove_peers"] = (rest, args) => Pick(args, "workspace_id", "session_id"),
        ["message_add"] = (rest, args) => Join(Pick(args, "workspace_id", "session_id"),
            new() { ["messages"] = Each(rest[0], "id", "peer_id", "created_at", "token_count") }),
        ["session_delete"] = (rest, args) => Join(Pick(args, "workspace_id", "session_id"), new() { ["accepted"] = true }),
        ["conclusion_delete"] = (rest, args) => Pick(args, "workspace_id", "conclusion_id"),
        ["workspace_schedule_dream"] = (rest, args) => Join(Pick(args, "workspace_id", "dream_type", "observer"),
            new() { ["observed"] = (args["observed"] ?? args["observer"])!.DeepClone() },
            args.ContainsKey("session_id") ? Pick(args, "session_id") : [], new() { ["accepted"] = true }),
        ["conclusion_create"] = (rest, args) => Join(Pick(args, "workspace_id"), new() { ["conclusions"] = Each(rest[0], "id", "created_at") }),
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

        new("peer_list", Workspace, new Rest("POST", "/v3/workspaces/A/peers/list?page=1&size=20&reverse=false", """{}"""),
            """{"workspace_id":"A"}"""),
        new("peer_list", Workspace, new Rest("POST", "/v3/workspaces/A/peers/list?page=2&size=2&reverse=true", """{}"""),
            """{"workspace_id":"A","page":2,"size":2,"reverse":true}"""),
        new("peer_list", Workspace, new Rest("POST", "/v3/workspaces/A/peers/list?size=20", """{"filters":{"metadata":{"seeded-key":"seeded-value"}}}"""),
            """{"workspace_id":"A","filters":{"metadata":{"seeded-key":"seeded-value"}}}"""),
        new("peer_list", No, new Rest("POST", "/v3/workspaces/A/peers/list", """{"filters":{"id":{"gt":1}}}"""),
            """{"workspace_id":"A","filters":{"id":{"gt":1}}}"""),
        new("peer_list", No, new Rest("POST", "/v3/workspaces/missing/peers/list", """{}"""),
            """{"workspace_id":"missing"}"""),

        new("peer_list_sessions", P1, new Rest("POST", A + "/peers/p1/sessions?page=1&size=20&reverse=false", """{}"""),
            """{"workspace_id":"A","peer_id":"p1"}"""),
        new("peer_list_sessions", P2, new Rest("POST", A + "/peers/p2/sessions?page=1&size=1&reverse=true", """{"filters":{"is_active":true}}"""),
            """{"workspace_id":"A","peer_id":"p2","page":1,"size":1,"reverse":true,"filters":{"is_active":true}}"""),
        new("peer_list_sessions", No, new Rest("POST", A + "/peers/p1/sessions", """{"filters":{"is_active":"yes"}}"""),
            """{"workspace_id":"A","peer_id":"p1","filters":{"is_active":"yes"}}"""),
        new("peer_list_sessions", No, new Rest("POST", A + "/peers/missing/sessions", """{}"""),
            """{"workspace_id":"A","peer_id":"missing"}"""),

        new("peer_chat", P1, new Rest("POST", A + "/peers/p1/chat", """{"query":"tea?"}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"tea?"}"""),
        new("peer_chat", P1, new Rest("POST", A + "/peers/p1/chat", """{"query":"tea?","session_id":"s1","target":"p2","reasoning_level":"minimal"}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"tea?","session_id":"s1","target":"p2","reasoning_level":"minimal"}"""),
        // A member's key may only name the sessions of its peer.
        new("peer_chat", Workspace, new Rest("POST", A + "/peers/p1/chat", """{"query":"tea?","session_id":"s2"}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"tea?","session_id":"s2"}"""),
        new("peer_chat", No, new Rest("POST", A + "/peers/p1/chat", """{"query":"tea?","session_id":"missing"}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"tea?","session_id":"missing"}"""),
        new("peer_chat", No, new Rest("POST", A + "/peers/p1/chat", """{"query":"tea?","reasoning_level":"extreme"}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"tea?","reasoning_level":"extreme"}"""),
        new("peer_chat", No, new Rest("POST", A + "/peers/p1/chat", """{"query":""}"""),
            """{"workspace_id":"A","peer_id":"p1","query":""}"""),
        new("peer_chat", P2, new Rest("POST", A + "/peers/p2/chat", """{"query":"tea?"}"""),
            """{"workspace_id":"A","peer_id":"p2","query":"tea?"}"""),
        new("peer_chat", Workspace, new Rest("POST", A + "/peers/missing/chat", """{"query":"tea?"}"""),
            """{"workspace_id":"A","peer_id":"missing","query":"tea?"}"""),

        new("peer_get_context", P1, new Rest("GET", A + "/peers/p1/context"),
            """{"workspace_id":"A","peer_id":"p1"}"""),
        new("peer_get_context", P1, new Rest("GET", A + "/peers/p1/context?target=p2&search_query=coffee&max_conclusions=1"),
            """{"workspace_id":"A","peer_id":"p1","target":"p2","search_query":"coffee","max_conclusions":1}"""),
        new("peer_get_context", P2, new Rest("GET", A + "/peers/p2/context?target=p1"),
            """{"workspace_id":"A","peer_id":"p2","target":"p1"}"""),
        new("peer_get_context", No, new Rest("GET", A + "/peers/p1/context?max_conclusions=101"),
            """{"workspace_id":"A","peer_id":"p1","max_conclusions":101}"""),
        new("peer_get_context", Workspace, new Rest("GET", A + "/peers/missing/context"),
            """{"workspace_id":"A","peer_id":"missing"}"""),

        new("peer_get_representation", P1, new Rest("POST", A + "/peers/p1/representation", """{}"""),
            """{"workspace_id":"A","peer_id":"p1"}"""),
        new("peer_get_representation", P1, new Rest("POST", A + "/peers/p1/representation", """{"target":"p2","search_query":"coffee","max_conclusions":1}"""),
            """{"workspace_id":"A","peer_id":"p1","target":"p2","search_query":"coffee","max_conclusions":1}"""),
        new("peer_get_representation", P1, new Rest("POST", A + "/peers/p1/representation", """{"session_id":"s1"}"""),
            """{"workspace_id":"A","peer_id":"p1","session_id":"s1"}"""),
        new("peer_get_representation", P1, new Rest("POST", A + "/peers/p1/representation", """{"filters":{"id":"{c1}"}}"""),
            """{"workspace_id":"A","peer_id":"p1","filters":{"id":"{c1}"}}"""),
        new("peer_get_representation", No, new Rest("POST", A + "/peers/p1/representation", """{"filters":{"source_ids":["x"]}}"""),
            """{"workspace_id":"A","peer_id":"p1","filters":{"source_ids":["x"]}}"""),
        new("peer_get_representation", P2, new Rest("POST", A + "/peers/p2/representation", """{}"""),
            """{"workspace_id":"A","peer_id":"p2"}"""),
        new("peer_get_representation", Workspace, new Rest("POST", A + "/peers/missing/representation", """{}"""),
            """{"workspace_id":"A","peer_id":"missing"}"""),

        new("peer_search", P1, new Rest("POST", A + "/peers/p1/search", """{"query":"hello"}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"hello"}"""),
        new("peer_search", P1, new Rest("POST", A + "/peers/p1/search", """{"query":"hello","limit":1,"filters":{"session_id":"s2"}}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"hello","limit":1,"filters":{"session_id":"s2"}}"""),
        new("peer_search", P2, new Rest("POST", A + "/peers/p2/search", """{"query":"hello"}"""),
            """{"workspace_id":"A","peer_id":"p2","query":"hello"}"""),
        new("peer_search", No, new Rest("POST", A + "/peers/p1/search", """{"query":"hello","limit":0}"""),
            """{"workspace_id":"A","peer_id":"p1","query":"hello","limit":0}"""),
        new("peer_search", Workspace, new Rest("POST", A + "/peers/missing/search", """{"query":"hello"}"""),
            """{"workspace_id":"A","peer_id":"missing","query":"hello"}"""),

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

        new("session_list", Workspace, new Rest("POST", "/v3/workspaces/A/sessions/list?page=1&size=20&reverse=false", """{}"""),
            """{"workspace_id":"A"}"""),
        new("session_list", Workspace, new Rest("POST", "/v3/workspaces/A/sessions/list?page=2&size=1&reverse=true", """{}"""),
            """{"workspace_id":"A","page":2,"size":1,"reverse":true}"""),
        new("session_list", Workspace, new Rest("POST", "/v3/workspaces/A/sessions/list?size=20", """{"filters":{"peer_id":"p2"}}"""),
            """{"workspace_id":"A","filters":{"peer_id":"p2"}}"""),
        new("session_list", No, new Rest("POST", "/v3/workspaces/A/sessions/list", """{"filters":{"is_active":"yes"}}"""),
            """{"workspace_id":"A","filters":{"is_active":"yes"}}"""),
        new("session_list", No, new Rest("POST", "/v3/workspaces/missing/sessions/list", """{}"""),
            """{"workspace_id":"missing"}"""),

        new("session_list_peers", S1, new Rest("GET", A + "/sessions/s1/peers?size=20"),
            """{"workspace_id":"A","session_id":"s1"}"""),
        new("session_list_peers", S2, new Rest("GET", A + "/sessions/s2/peers?page=1&size=1"),
            """{"workspace_id":"A","session_id":"s2","page":1,"size":1}"""),
        new("session_list_peers", S1, new Rest("GET", A + "/sessions/s1/peers?page=2&size=20"),
            """{"workspace_id":"A","session_id":"s1","page":2}"""),
        new("session_list_peers", No, new Rest("GET", A + "/sessions/missing/peers"),
            """{"workspace_id":"A","session_id":"missing"}"""),

        new("session_search", S1, new Rest("POST", A + "/sessions/s1/search", """{"query":"hello"}"""),
            """{"workspace_id":"A","session_id":"s1","query":"hello"}"""),
        new("session_search", S2, new Rest("POST", A + "/sessions/s2/search", """{"query":"hello","limit":1,"filters":{"peer_id":"p2"}}"""),
            """{"workspace_id":"A","session_id":"s2","query":"hello","limit":1,"filters":{"peer_id":"p2"}}"""),
        new("session_search", No, new Rest("POST", A + "/sessions/s1/search", """{"query":"hello","limit":0}"""),
            """{"workspace_id":"A","session_id":"s1","query":"hello","limit":0}"""),
        // A search of a session that does not exist finds nothing, for those who may name any session.
        new("session_search", Workspace, new Rest("POST", A + "/sessions/missing/search", """{"query":"hello"}"""),
            """{"workspace_id":"A","session_id":"missing","query":"hello"}"""),

        new("message_list", S1, new Rest("POST", A + "/sessions/s1/messages/list?page=1&size=20&reverse=false", """{}"""),
            """{"workspace_id":"A","session_id":"s1"}"""),
        new("message_list", S2, new Rest("POST", A + "/sessions/s2/messages/list?page=1&size=5&reverse=true", """{"filters":{"token_count":{"gte":0}}}"""),
            """{"workspace_id":"A","session_id":"s2","page":1,"size":5,"reverse":true,"filters":{"token_count":{"gte":0}}}"""),
        new("message_list", No, new Rest("POST", A + "/sessions/s1/messages/list", """{"filters":{"token_count":"many"}}"""),
            """{"workspace_id":"A","session_id":"s1","filters":{"token_count":"many"}}"""),
        new("message_list", No, new Rest("POST", A + "/sessions/missing/messages/list", """{}"""),
            """{"workspace_id":"A","session_id":"missing"}"""),

        new("message_get", S1, new Rest("GET", A + "/sessions/s1/messages/{m1}"),
            """{"workspace_id":"A","session_id":"s1","message_id":"{m1}"}"""),
        new("message_get", S2, new Rest("GET", A + "/sessions/s2/messages/{m2}"),
            """{"workspace_id":"A","session_id":"s2","message_id":"{m2}"}"""),
        new("message_get", No, new Rest("GET", A + "/sessions/s1/messages/{m2}"),
            """{"workspace_id":"A","session_id":"s1","message_id":"{m2}"}"""),
        new("message_get", No, new Rest("GET", A + "/sessions/s1/messages/missing"),
            """{"workspace_id":"A","session_id":"s1","message_id":"missing"}"""),
        new("message_get", No, new Rest("GET", A + "/sessions/missing/messages/{m1}"),
            """{"workspace_id":"A","session_id":"missing","message_id":"{m1}"}"""),

        new("conclusion_list", Workspace, new Rest("POST", "/v3/workspaces/A/conclusions/list?page=1&size=20&reverse=false", """{}"""),
            """{"workspace_id":"A"}"""),
        new("conclusion_list", Workspace, new Rest("POST", "/v3/workspaces/A/conclusions/list?page=2&size=1&reverse=true", """{}"""),
            """{"workspace_id":"A","page":2,"size":1,"reverse":true}"""),
        new("conclusion_list", Workspace, new Rest("POST", "/v3/workspaces/A/conclusions/list?size=20", """{"filters":{"observer_id":"p1","observed_id":"p2"}}"""),
            """{"workspace_id":"A","filters":{"observer_id":"p1","observed_id":"p2"}}"""),
        new("conclusion_list", No, new Rest("POST", "/v3/workspaces/A/conclusions/list", """{"filters":{"level":"certain"}}"""),
            """{"workspace_id":"A","filters":{"level":"certain"}}"""),
        new("conclusion_list", No, new Rest("POST", "/v3/workspaces/missing/conclusions/list", """{}"""),
            """{"workspace_id":"missing"}"""),

        new("conclusion_query", Workspace, new Rest("POST", "/v3/workspaces/A/conclusions/query", """{"query":"tea"}"""),
            """{"workspace_id":"A","query":"tea"}"""),
        new("conclusion_query", Workspace, new Rest("POST", "/v3/workspaces/A/conclusions/query", """{"query":"tea","top_k":1,"filters":{"observer_id":"p1","observed_id":"p2"}}"""),
            """{"workspace_id":"A","query":"tea","limit":1,"filters":{"observer_id":"p1","observed_id":"p2"}}"""),
        new("conclusion_query", No, new Rest("POST", "/v3/workspaces/A/conclusions/query", """{"query":"tea","top_k":0}"""),
            """{"workspace_id":"A","query":"tea","limit":0}"""),
        new("conclusion_query", No, new Rest("POST", "/v3/workspaces/missing/conclusions/query", """{"query":"tea"}"""),
            """{"workspace_id":"missing","query":"tea"}"""),

        new("conclusion_get", Workspace, new Rest("GET", "/v3/workspaces/A/conclusions/{c1}"),
            """{"workspace_id":"A","conclusion_id":"{c1}"}"""),
        new("conclusion_get", Workspace, new Rest("GET", "/v3/workspaces/A/conclusions/{c2}"),
            """{"workspace_id":"A","conclusion_id":"{c2}"}"""),
        new("conclusion_get", No, new Rest("GET", "/v3/workspaces/A/conclusions/missing"),
            """{"workspace_id":"A","conclusion_id":"missing"}"""),
        new("conclusion_get", No, new Rest("GET", "/v3/workspaces/B/conclusions/{c1}"),
            """{"workspace_id":"B","conclusion_id":"{c1}"}"""),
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

    /// <summary>A member that REST may leave out, and that a tool gives as null then.</summary>
    private static JsonObject Optional(JsonElement source, string name) =>
        new() { [name] = source.TryGetProperty(name, out var value) ? JsonSerializer.SerializeToNode(value) : null };

    private static JsonObject All(JsonElement source) => JsonObject.Create(source)!;

    private static JsonArray Each(JsonElement list, params string[] names) =>
        new([.. list.EnumerateArray().Select(entry => (JsonNode)Pick(entry, names))]);

    private static JsonObject Paged(JsonElement page, string name, params string[] fields) => Join(
        Pick(page, "page", "size", "total", "pages"), new() { [name] = Each(page.GetProperty("items"), fields) });

    private static JsonObject Target(JsonObject args) => new() { ["target"] = (args["target"] ?? args["peer_id"])!.DeepClone() };

    private static JsonObject Join(params JsonObject[] parts) =>
        new(parts.SelectMany(part => part).Select(member => KeyValuePair.Create(member.Key, member.Value?.DeepClone())));
}
