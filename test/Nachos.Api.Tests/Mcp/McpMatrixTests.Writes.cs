using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

public sealed partial class McpMatrixTests
{
    /// <summary>The sessions a key of s1 or of s2 may write to; a peer's key may not, member or not.</summary>
    private static readonly string[] WriteS1 = [.. Workspace, "session"], WriteS2 = [.. Workspace, "wrong-session"];

    /// <summary>
    /// The calls that change something, made one after another on two hosts with the same data: over REST on one, through the
    /// tools on the other. "deleting" is a session that is being deleted from the start.
    /// </summary>
    private static readonly Call[] Writes =
    [
        new("peer_create", Workspace, new Rest("POST", A + "/peers", """{"id":"new","metadata":{"team":["a",1.50]}}"""),
            """{"workspace_id":"A","peer_id":"new","metadata":{"team":["a",1.50]}}"""),
        new("peer_create", Workspace, new Rest("POST", A + "/peers", """{"id":"p1","metadata":{"replaced":true}}"""),
            """{"workspace_id":"A","peer_id":"p1","metadata":{"replaced":true}}"""),
        new("peer_create", No, new Rest("POST", A + "/peers", """{"id":"not an id"}"""), """{"workspace_id":"A","peer_id":"not an id"}"""),
        new("peer_create", No, new Rest("POST", A + "/peers", """{"id":""}"""), """{"workspace_id":"A","peer_id":""}"""),
        new("peer_create", No, new Rest("POST", "/v3/workspaces/missing/peers", """{"id":"new"}"""), """{"workspace_id":"missing","peer_id":"new"}"""),

        new("peer_set_card", P1, new Rest("PUT", A + "/peers/p1/card", """{"peer_card":["likes tea","works at night"]}"""),
            """{"workspace_id":"A","peer_id":"p1","peer_card":["likes tea","works at night"]}"""),
        new("peer_set_card", P1, new Rest("PUT", A + "/peers/p1/card?target=p2", """{"peer_card":[]}"""),
            """{"workspace_id":"A","peer_id":"p1","peer_card":[],"target":"p2"}"""),
        new("peer_set_card", P2, new Rest("PUT", A + "/peers/p2/card", """{"peer_card":["new"]}"""),
            """{"workspace_id":"A","peer_id":"p2","peer_card":["new"]}"""),
        new("peer_set_card", No, new Rest("PUT", A + "/peers/p1/card?target=missing", """{"peer_card":["x"]}"""),
            """{"workspace_id":"A","peer_id":"p1","peer_card":["x"],"target":"missing"}"""),
        new("peer_set_card", No, new Rest("PUT", A + "/peers/missing/card", """{"peer_card":["x"]}"""),
            """{"workspace_id":"A","peer_id":"missing","peer_card":["x"]}"""),

        new("session_create", Workspace, new Rest("POST", A + "/sessions", """{"id":"n1","metadata":{"topic":"tea"},"peers":{"p1":{"observe_me":false},"n2":{"observe_others":true}}}"""),
            """{"workspace_id":"A","session_id":"n1","metadata":{"topic":"tea"},"peers":[{"peer_id":"p1","observe_me":false},{"peer_id":"n2","observe_others":true}]}"""),
        new("session_create", Workspace, new Rest("POST", A + "/sessions", """{"id":"n3"}"""), """{"workspace_id":"A","session_id":"n3"}"""),
        new("session_create", Workspace, new Rest("POST", A + "/sessions", """{"id":"s1","metadata":{"replaced":true}}"""),
            """{"workspace_id":"A","session_id":"s1","metadata":{"replaced":true}}"""),
        new("session_create", Workspace, new Rest("POST", A + "/sessions", """{"id":"s1","peers":{"p1":{"observe_others":true}}}"""),
            """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"p1","observe_others":true}]}"""),
        new("session_create", No, new Rest("POST", A + "/sessions", """{"id":"n4","peers":{"p1":{},"not an id":{}}}"""),
            """{"workspace_id":"A","session_id":"n4","peers":[{"peer_id":"p1"},{"peer_id":"not an id"}]}"""),
        new("session_create", No, new Rest("POST", A + "/sessions", """{"id":"not an id"}"""), """{"workspace_id":"A","session_id":"not an id"}"""),
        new("session_create", No, new Rest("POST", A + "/sessions", """{"id":"deleting"}"""), """{"workspace_id":"A","session_id":"deleting"}"""),
        new("session_create", No, new Rest("POST", "/v3/workspaces/missing/sessions", """{"id":"n4"}"""), """{"workspace_id":"missing","session_id":"n4"}"""),

        new("session_add_peers", WriteS1, new Rest("POST", A + "/sessions/s1/peers", """{"p2":{"observe_others":true},"n5":{}}"""),
            """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"p2","observe_others":true},{"peer_id":"n5"}]}"""),
        new("session_add_peers", WriteS1, new Rest("POST", A + "/sessions/s1/peers", """{"p2":{"observe_me":false}}"""),
            """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"p2","observe_me":false}]}"""),
        new("session_add_peers", WriteS2, new Rest("POST", A + "/sessions/s2/peers", """{}"""), """{"workspace_id":"A","session_id":"s2","peers":[]}"""),
        new("session_add_peers", No, new Rest("POST", A + "/sessions/s1/peers", """{"":{}}"""),
            """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":""}]}"""),
        new("session_add_peers", No, new Rest("POST", A + "/sessions/missing/peers", """{"n6":{}}"""),
            """{"workspace_id":"A","session_id":"missing","peers":[{"peer_id":"n6"}]}"""),
        new("session_add_peers", No, new Rest("POST", A + "/sessions/deleting/peers", """{"n6":{}}"""),
            """{"workspace_id":"A","session_id":"deleting","peers":[{"peer_id":"n6"}]}"""),

        new("message_add", WriteS1, new Rest("POST", A + "/sessions/s1/messages",
                """{"messages":[{"peer_id":"p2","content":"first","metadata":{"n":1.0},"created_at":"2001-02-03T04:05:06+02:00"},{"peer_id":"n7","content":""}]}"""),
            """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p2","content":"first","metadata":{"n":1.0},"created_at":"2001-02-03T04:05:06+02:00"},{"peer_id":"n7","content":""}]}"""),
        new("message_add", WriteS2, new Rest("POST", A + "/sessions/s2/messages", """{"messages":[{"peer_id":"p2","content":"with a key"}]}""", "key 1"),
            """{"workspace_id":"A","session_id":"s2","messages":[{"peer_id":"p2","content":"with a key"}],"idempotency_key":"key 1"}"""),
        new("message_add", WriteS2, new Rest("POST", A + "/sessions/s2/messages", """{"messages":[{"peer_id":"p2","content":"with a key"}]}""", "key 1"),
            """{"workspace_id":"A","session_id":"s2","messages":[{"peer_id":"p2","content":"with a key"}],"idempotency_key":"key 1"}"""),
        // The key is taken now, for those who could store something under it.
        new("message_add", No, new Rest("POST", A + "/sessions/s2/messages", """{"messages":[{"peer_id":"p2","content":"another"}]}""", "key 1"),
            """{"workspace_id":"A","session_id":"s2","messages":[{"peer_id":"p2","content":"another"}],"idempotency_key":"key 1"}"""),
        new("message_add", No, new Rest("POST", A + "/sessions/s1/messages", """{"messages":[]}"""), """{"workspace_id":"A","session_id":"s1","messages":[]}"""),
        new("message_add", No, new Rest("POST", A + "/sessions/s1/messages", """{"messages":[{"peer_id":"p1","content":"good"},{"peer_id":"not an id","content":"bad"}]}"""),
            """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"good"},{"peer_id":"not an id","content":"bad"}]}"""),
        new("message_add", No, new Rest("POST", A + "/sessions/missing/messages", """{"messages":[{"peer_id":"p1","content":"x"}]}"""),
            """{"workspace_id":"A","session_id":"missing","messages":[{"peer_id":"p1","content":"x"}]}"""),
        new("message_add", No, new Rest("POST", A + "/sessions/deleting/messages", """{"messages":[{"peer_id":"p1","content":"x"}]}"""),
            """{"workspace_id":"A","session_id":"deleting","messages":[{"peer_id":"p1","content":"x"}]}"""),

        new("session_remove_peers", WriteS1, new Rest("DELETE", A + "/sessions/s1/peers", """["p2","missing"]"""),
            """{"workspace_id":"A","session_id":"s1","peer_ids":["p2","missing"]}"""),
        new("session_remove_peers", WriteS2, new Rest("DELETE", A + "/sessions/s2/peers", "[]"), """{"workspace_id":"A","session_id":"s2","peer_ids":[]}"""),
        new("session_remove_peers", No, new Rest("DELETE", A + "/sessions/missing/peers", """["p1"]"""),
            """{"workspace_id":"A","session_id":"missing","peer_ids":["p1"]}"""),
        new("session_remove_peers", No, new Rest("DELETE", A + "/sessions/deleting/peers", """["p1"]"""),
            """{"workspace_id":"A","session_id":"deleting","peer_ids":["p1"]}"""),

        new("conclusion_create", Workspace, new Rest("POST", A + "/conclusions",
                """{"conclusions":[{"content":"p1 rides","observer_id":"p1","observed_id":"p1","session_id":"s1"},{"content":"p1 sings","observer_id":"p2","observed_id":"p1"}]}"""),
            """{"workspace_id":"A","conclusions":[{"content":"p1 rides","observer_id":"p1","observed_id":"p1","session_id":"s1"},{"content":"p1 sings","observer_id":"p2","observed_id":"p1"}]}"""),
        new("conclusion_create", No, new Rest("POST", A + "/conclusions", """{"conclusions":[]}"""), """{"workspace_id":"A","conclusions":[]}"""),
        new("conclusion_create", No, new Rest("POST", A + "/conclusions", """{"conclusions":[{"content":"x","observer_id":"p1","observed_id":"p1"},{"content":"","observer_id":"p1","observed_id":"p1"}]}"""),
            """{"workspace_id":"A","conclusions":[{"content":"x","observer_id":"p1","observed_id":"p1"},{"content":"","observer_id":"p1","observed_id":"p1"}]}"""),
        new("conclusion_create", No, new Rest("POST", A + "/conclusions", """{"conclusions":[{"content":"x","observer_id":"p1","observed_id":"missing"}]}"""),
            """{"workspace_id":"A","conclusions":[{"content":"x","observer_id":"p1","observed_id":"missing"}]}"""),
        new("conclusion_create", No, new Rest("POST", A + "/conclusions", """{"conclusions":[{"content":"x","observer_id":"p1","observed_id":"p1","session_id":"deleting"}]}"""),
            """{"workspace_id":"A","conclusions":[{"content":"x","observer_id":"p1","observed_id":"p1","session_id":"deleting"}]}"""),

        new("workspace_schedule_dream", Workspace, new Rest("POST", A + "/schedule_dream", """{"dream_type":"omni","observer":"p1"}"""),
            """{"workspace_id":"A","dream_type":"omni","observer":"p1"}"""),
        new("workspace_schedule_dream", Workspace, new Rest("POST", A + "/schedule_dream", """{"dream_type":"omni","observer":"p1"}"""),
            """{"workspace_id":"A","dream_type":"omni","observer":"p1"}"""),
        new("workspace_schedule_dream", Workspace, new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1","observed":"p2","rebuild":true,"session_id":"s2"}"""),
            """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","observed":"p2","rebuild":true,"session_id":"s2"}"""),
        new("workspace_schedule_dream", No, new Rest("POST", A + "/schedule_dream", """{"dream_type":"omni","observer":"p1","rebuild":true}"""),
            """{"workspace_id":"A","dream_type":"omni","observer":"p1","rebuild":true}"""),
        new("workspace_schedule_dream", No, new Rest("POST", A + "/schedule_dream", """{"dream_type":"omni","observer":"missing"}"""),
            """{"workspace_id":"A","dream_type":"omni","observer":"missing"}"""),
        new("workspace_schedule_dream", No, new Rest("POST", A + "/schedule_dream", """{"dream_type":"omni","observer":"p1","session_id":"deleting"}"""),
            """{"workspace_id":"A","dream_type":"omni","observer":"p1","session_id":"deleting"}"""),
        new("workspace_schedule_dream", No, new Rest("POST", "/v3/workspaces/missing/schedule_dream", """{"dream_type":"omni","observer":"p1"}"""),
            """{"workspace_id":"missing","dream_type":"omni","observer":"p1"}"""),

        new("conclusion_delete", Workspace, new Rest("DELETE", A + "/conclusions/{c2}"), """{"workspace_id":"A","conclusion_id":"{c2}"}"""),
        new("conclusion_delete", Workspace, new Rest("DELETE", A + "/conclusions/{c2}"), """{"workspace_id":"A","conclusion_id":"{c2}"}"""),
        new("conclusion_delete", Workspace, new Rest("DELETE", A + "/conclusions/missing"), """{"workspace_id":"A","conclusion_id":"missing"}"""),

        new("session_delete", Workspace, new Rest("DELETE", A + "/sessions/s1"), """{"workspace_id":"A","session_id":"s1"}"""),
        new("session_delete", Workspace, new Rest("DELETE", A + "/sessions/s1"), """{"workspace_id":"A","session_id":"s1"}"""),
        new("session_delete", No, new Rest("DELETE", A + "/sessions/missing"), """{"workspace_id":"A","session_id":"missing"}"""),
    ];

    [Theory]
    [InlineData("admin")]
    [InlineData("workspace")]
    [InlineData("other")]
    [InlineData("peer")]
    [InlineData("scoped-admin")]
    [InlineData("nonmember")]
    [InlineData("session")]
    [InlineData("wrong-session")]
    public async Task EveryWrite_MatchesRest_AndStoresTheSame_UnderAKey(string identity)
    {
        await using var sides = await Sides.Create();
        await AssertWritesMatchRest(sides, AuthHost.Key(identity), AuthHost.Key(identity), identity);
    }

    [Theory]
    [InlineData("Nachos.Admin", null, "admin")]
    [InlineData("Nachos.Workspace", "A", "workspace")]
    [InlineData("Nachos.Workspace", "B", "other")]
    public async Task EveryWrite_MatchesRest_AndStoresTheSame_UnderAnEntraToken(string role, string? workspace, string identity)
    {
        using OfflineEntra rest = new(), tool = new();
        await using var sides = await Sides.Create(rest, tool);
        if (workspace is not null)
        {
            await sides.Rest.Store.Grants.AddAsync(new("object-id", workspace, GrantRoles.Workspace), default);
            await sides.Tool.Store.Grants.AddAsync(new("object-id", workspace, GrantRoles.Workspace), default);
        }

        await AssertWritesMatchRest(sides, rest.Token(role), tool.Token(role), identity);
    }

    private static async Task AssertWritesMatchRest(Sides sides, string restToken, string toolToken, string identity)
    {
        await using var mcp = await sides.Tool.Connect(toolToken);
        var offered = (await mcp.ListToolsAsync()).Select(tool => tool.Name).ToHashSet();
        var before = await sides.State();
        foreach (var call in Writes)
        {
            var (name, outcome) = await sides.Make(call, restToken, mcp, offered);
            (outcome == "ok").ShouldBe(call.Allowed.Contains(identity), $"{name}: {outcome}");
            var after = await sides.State(name);
            if (outcome != "ok") after.ShouldBe(before, name + ": what is refused changes nothing");
            before = after;
        }

        await sides.Dreams();
    }

    /// <summary>
    /// The calls that change something on a host with the usual data, for the tools that say a repeated call changes nothing
    /// more. Every optional argument is given.
    /// </summary>
    private static readonly Dictionary<string, string> Repeatable = new()
    {
        ["peer_create"] = """{"workspace_id":"A","peer_id":"new","metadata":{"a":1}}""",
        ["peer_set_card"] = """{"workspace_id":"A","peer_id":"p1","peer_card":["new"],"target":"p2"}""",
        ["session_create"] = """{"workspace_id":"A","session_id":"new","metadata":{"a":1},"peers":[{"peer_id":"p1","observe_me":false,"observe_others":true},{"peer_id":"new"}]}""",
        ["session_add_peers"] = """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"p1","observe_me":false,"observe_others":true},{"peer_id":"new"}]}""",
        ["session_remove_peers"] = """{"workspace_id":"A","session_id":"s1","peer_ids":["p1"]}""",
        ["session_delete"] = """{"workspace_id":"A","session_id":"s1"}""",
        ["conclusion_delete"] = """{"workspace_id":"A","conclusion_id":"{c1}"}""",
    };

    [Fact]
    public async Task ATool_ThatSaysItIsIdempotent_ChangesNothingMoreTheSecondTime()
    {
        string[] idempotent;
        using (var any = McpHost.Create())
        {
            idempotent = [.. any.Tools().Where(tool => tool.ProtocolTool.Annotations!.IdempotentHint == true).Select(tool => tool.ProtocolTool.Name)];
        }

        idempotent.ShouldNotBeEmpty();
        foreach (var name in idempotent)
        {
            using var host = McpHost.Create();
            var seeded = await host.SeedAll();
            var tool = host.Tools().Single(tool => tool.ProtocolTool.Name == name);
            var reads = tool.ProtocolTool.Annotations!.ReadOnlyHint == true;
            var arguments = reads ? McpHost.Required(tool, seeded) : JsonNode.Parse(seeded.Fill(Repeatable[name]))!.AsObject();
            if (!reads)
            {
                tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject().Select(argument => argument.Name)
                    .ShouldBe(arguments.Select(argument => argument.Key), ignoreOrder: true, name);
            }

            await using var mcp = await host.Connect(AuthHost.Key("admin"));
            var before = await Everything();
            var first = await Result();
            var once = await Everything();
            var second = await Result();

            (await Everything()).ShouldBe(once, name);
            second.ShouldBe(first, name);
            (once == before).ShouldBe(reads, name + ": the first call must change something, or the second proves nothing");

            async Task<string> Everything() => (await Sides.Stored(host)).ToJsonString();
            async Task<string> Result()
            {
                var result = await mcp.CallToolAsync(name, arguments.ToDictionary(argument => argument.Key, argument => (object?)argument.Value));
                (result.IsError == true).ShouldBeFalse($"{name}: {result.StructuredContent}");
                return result.StructuredContent!.Value.GetRawText();
            }
        }
    }

    /// <summary>An optional argument that changes what is stored, over REST and through the tool, when the call is made twice.</summary>
    private static readonly (string Argument, Call Without, Call With)[] OptionalWrites =
    [
        ("metadata", new("peer_create", [], new Rest("POST", A + "/peers", """{"id":"new"}"""), """{"workspace_id":"A","peer_id":"new"}"""),
            new("peer_create", [], new Rest("POST", A + "/peers", """{"id":"new","metadata":{"a":1}}"""), """{"workspace_id":"A","peer_id":"new","metadata":{"a":1}}""")),
        ("target", new("peer_set_card", [], new Rest("PUT", A + "/peers/p1/card", """{"peer_card":["x"]}"""), """{"workspace_id":"A","peer_id":"p1","peer_card":["x"]}"""),
            new("peer_set_card", [], new Rest("PUT", A + "/peers/p1/card?target=p2", """{"peer_card":["x"]}"""), """{"workspace_id":"A","peer_id":"p1","peer_card":["x"],"target":"p2"}""")),
        ("peers", new("session_create", [], new Rest("POST", A + "/sessions", """{"id":"new"}"""), """{"workspace_id":"A","session_id":"new"}"""),
            new("session_create", [], new Rest("POST", A + "/sessions", """{"id":"new","peers":{"p1":{}}}"""), """{"workspace_id":"A","session_id":"new","peers":[{"peer_id":"p1"}]}""")),
        ("metadata", new("session_create", [], new Rest("POST", A + "/sessions", """{"id":"new"}"""), """{"workspace_id":"A","session_id":"new"}"""),
            new("session_create", [], new Rest("POST", A + "/sessions", """{"id":"new","metadata":{"a":1}}"""), """{"workspace_id":"A","session_id":"new","metadata":{"a":1}}""")),
        ("idempotency_key", new("message_add", [], new Rest("POST", A + "/sessions/s1/messages", """{"messages":[{"peer_id":"p1","content":"x"}]}"""),
                """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}]}"""),
            new("message_add", [], new Rest("POST", A + "/sessions/s1/messages", """{"messages":[{"peer_id":"p1","content":"x"}]}""", "key 1"),
                """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}],"idempotency_key":"key 1"}""")),
        ("observed", new("workspace_schedule_dream", [], new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1"}"""),
                """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1"}"""),
            new("workspace_schedule_dream", [], new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1","observed":"p2"}"""),
                """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","observed":"p2"}""")),
        ("rebuild", new("workspace_schedule_dream", [], new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1"}"""),
                """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1"}"""),
            new("workspace_schedule_dream", [], new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1","rebuild":true}"""),
                """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","rebuild":true}""")),
        ("session_id", new("workspace_schedule_dream", [], new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1"}"""),
                """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1"}"""),
            new("workspace_schedule_dream", [], new Rest("POST", A + "/schedule_dream", """{"dream_type":"card_refresh","observer":"p1","session_id":"s2"}"""),
                """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","session_id":"s2"}""")),
    ];

    [Fact]
    public async Task EveryOptionalArgumentOfAWrite_ChangesWhatIsStoredAsOverRest()
    {
        foreach (var (argument, without, with) in OptionalWrites)
        {
            JsonNode.Parse(with.Arguments)!.AsObject().Select(member => member.Key).Except(JsonNode.Parse(without.Arguments)!.AsObject().Select(member => member.Key))
                .ShouldBe([argument]);
            (await Twice(with)).ShouldNotBe(await Twice(without), $"{with.Tool} {argument}");
        }

        static async Task<string> Twice(Call call)
        {
            await using var sides = await Sides.Create();
            await using var mcp = await sides.Tool.Connect(AuthHost.Key("admin"));
            for (var i = 0; i < 2; i++) (await sides.Make(call, AuthHost.Key("admin"), mcp, [call.Tool])).Outcome.ShouldBe("ok");
            return await sides.State(call.Arguments) + await sides.Dreams();
        }
    }

    /// <summary>Two hosts with the same data, one written over REST and the other through the tools.</summary>
    private sealed class Sides(AuthHost rest, AuthHost tool, McpHost.Seeded restIds, McpHost.Seeded toolIds) : IAsyncDisposable
    {
        internal AuthHost Rest => rest;
        internal AuthHost Tool => tool;

        internal static async Task<Sides> Create(OfflineEntra? forRest = null, OfflineEntra? forTool = null)
        {
            AuthHost rest = McpHost.Create(entra: forRest), tool = McpHost.Create(entra: forTool);
            return new(rest, tool, await Seed(rest), await Seed(tool));

            static async Task<McpHost.Seeded> Seed(AuthHost host)
            {
                var seeded = await host.SeedAll();
                var admin = host.Rest(AuthHost.Key("admin"));
                await admin.GetOrCreateSessionAsync("A", "deleting", peers: new Dictionary<string, SessionPeerConfig> { ["p1"] = new() });
                await admin.DeleteSessionAsync("A", "deleting");
                return seeded;
            }
        }

        /// <summary>Makes the call on both sides and compares what they answer.</summary>
        /// <returns>The call, for messages, and "ok" or the code of the error.</returns>
        internal async Task<(string Name, string Outcome)> Make(Call call, string restToken, McpClient mcp, HashSet<string> offered)
        {
            var arguments = JsonNode.Parse(toolIds.Fill(call.Arguments))!.AsObject();
            var name = $"{call.Tool} {arguments.ToJsonString()}";
            var request = call.Requests.ShouldHaveSingleItem();
            var (status, answer) = await Send(rest, restToken, request.Method, restIds.Fill(request.Path), request.Body, request.Key);
            var wire = arguments.ToDictionary(argument => argument.Key, argument => (object?)argument.Value);
            if (!offered.Contains(call.Tool))
            {
                ((int)status).ShouldBe(401, $"{name} is allowed over REST but its tool is hidden");
                await Should.ThrowAsync<McpProtocolException>(async () => await mcp.CallToolAsync(call.Tool, wire));
                return (name, "unauthorized");
            }

            var result = await mcp.CallToolAsync(call.Tool, wire);
            var content = result.StructuredContent!.Value;
            var code = (int)status switch
            {
                200 or 201 or 202 or 204 => "ok",
                401 => "unauthorized",
                404 => "not_found",
                409 => "conflict",
                422 => "invalid",
                _ => throw new InvalidOperationException($"{name}: {status}"),
            };
            (result.IsError == true ? content.GetProperty("code").GetString() : "ok").ShouldBe(code, name + content);
            if (code == "ok")
            {
                var expected = Counterparts[call.Tool]([answer], arguments);
                (await Alike(tool, JsonObject.Create(content)!)).ShouldBe(await Alike(rest, expected), name);
            }
            else
            {
                var detail = answer.GetProperty("detail");
                content.GetProperty("detail").GetString()!.ShouldContain(
                    detail.ValueKind == JsonValueKind.String ? detail.GetString()! : detail[0].GetProperty("msg").GetString()!, Case.Sensitive, name);
            }

            return (name, code);
        }

        /// <summary>All that is stored, which must be the same on both sides.</summary>
        internal async Task<string> State(string because = "at the start")
        {
            var written = await Alike(tool, await Stored(tool));
            written.ShouldBe(await Alike(rest, await Stored(rest)), because);
            return written;
        }

        /// <summary>
        /// What each queued dream will do, which no route tells and which must be the same on both sides. Takes the dreams off
        /// the queue.
        /// </summary>
        internal async Task<string> Dreams()
        {
            var queued = await Taken(tool);
            queued.ShouldBe(await Taken(rest));
            return queued;

            static async Task<string> Taken(AuthHost host)
            {
                var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate };
                var taken = new List<string>();
                while (await host.Store.WorkQueue.TryAcquireAsync("test", policy, TimeSpan.FromMinutes(5), default) is { } lease)
                {
                    taken.AddRange(lease.Items.Select(item => new JsonObject(item.Payload.Where(entry => entry.Key != "enqueued_at")
                        .Select(entry => KeyValuePair.Create(entry.Key, entry.Value?.DeepClone()))).ToJsonString()));
                    await host.Store.WorkQueue.CompleteAsync(lease, default);
                }

                return string.Join('\n', taken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await rest.DisposeAsync();
            await tool.DisposeAsync();
        }

        /// <summary>The text of <paramref name="node"/> without what differs between two hosts: the ids a host chose, and its clock.</summary>
        private static async Task<string> Alike(AuthHost host, JsonObject node)
        {
            var admin = AuthHost.Key("admin");
            var text = node.ToJsonString();
            foreach (var list in new[] { "/conclusions/list", "/sessions/s1/messages/list", "/sessions/s2/messages/list" })
            {
                var items = (await Send(host, admin, "POST", A + list + "?size=100", "{}")).Item2.GetProperty("items");
                foreach (var (index, item) in items.EnumerateArray().Index())
                {
                    text = text.Replace(item.GetProperty("id").GetString()!, $"{list}#{index}", StringComparison.Ordinal);
                }
            }

            text = Regex.Replace(text, @"(?<=""uid"":"")[^""]*", "");
            text = Regex.Replace(text, @"(?<=""created_at"":"")[^""]*", match =>
                DateTimeOffset.Parse(Regex.Unescape(match.Value), CultureInfo.InvariantCulture) is { Year: < 2020 } time ? $"{time.UtcDateTime:O}" : "now");
            // Members in one order, since a result and an answer have their own.
            return Sorted(JsonNode.Parse(text)!).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        private static JsonNode Sorted(JsonNode node) => node switch
        {
            JsonObject map => new JsonObject(map.OrderBy(member => member.Key, StringComparer.Ordinal)
                .Select(member => KeyValuePair.Create(member.Key, member.Value is null ? null : Sorted(member.Value)))),
            JsonArray list => new JsonArray([.. list.Select(entry => entry is null ? null : Sorted(entry))]),
            _ => node.DeepClone(),
        };

        internal static async Task<JsonObject> Stored(AuthHost host)
        {
            var state = new JsonObject();
            var peers = await Read("POST", "/peers/list?size=100");
            var sessions = await Read("POST", "/sessions/list?size=100");
            await Read("POST", "/conclusions/list?size=100");
            await Read("GET", "/queue/status");
            await Read("GET", "/jobs");
            foreach (var observer in Ids(peers))
            {
                foreach (var target in new[] { observer, "p1", "p2" }.Distinct()) await Read("GET", $"/peers/{observer}/card?target={target}");
            }

            foreach (var session in Ids(sessions))
            {
                await Read("POST", $"/sessions/{session}/messages/list?size=100");
                foreach (var member in Ids(await Read("GET", $"/sessions/{session}/peers?size=100")))
                {
                    await Read("GET", $"/sessions/{session}/peers/{member}/config");
                }
            }

            return state;

            static IEnumerable<string> Ids(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()!);

            async Task<JsonElement> Read(string method, string path)
            {
                var (status, answer) = await Send(host, AuthHost.Key("admin"), method, A + path, method == "POST" ? "{}" : null);
                ((int)status).ShouldBe(200, path);
                state[path] = JsonSerializer.SerializeToNode(answer);
                return answer;
            }
        }
    }
}
