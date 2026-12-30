using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Api.Tests.Auth;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What the tools that change something promise beyond the outcome of their REST requests, which <see cref="McpMatrixTests"/> compares.</summary>
public sealed class McpWriteToolTests
{
    private static Task<JsonElement> Call(AuthHost host, string tool, JsonObject arguments) => Call(host, tool, arguments.ToJsonString());

    /// <summary>The arguments as text, because a JsonObject cannot hold everything a caller can write.</summary>
    private static async Task<JsonElement> Call(AuthHost host, string tool, string arguments)
    {
        using var content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"arguments":""" + arguments + ",\"name\":\"" + tool + "\"}}", Encoding.UTF8, "application/json");
        var (_, _, body) = await host.Post(AuthHost.Key("admin"), content);
        return JsonElement.Parse(body[body.IndexOf('{', StringComparison.Ordinal)..]).GetProperty("result");
    }

    private static string Code(JsonElement result)
    {
        if (!result.TryGetProperty("isError", out var error) || !error.GetBoolean()) return "ok";
        var content = result.GetProperty("structuredContent");
        return $"{content.GetProperty("code")}: {content.GetProperty("detail")}";
    }

    // INV-10 for the entries of a list: a setting that is not one must not be ignored either.
    [Fact]
    public async Task AnUndeclaredMemberOfAnEntry_IsRefusedByEveryTool_BeforeAnyRoute()
    {
        var reached = 0;
        using var host = McpHost.Create(_ =>
        {
            Interlocked.Increment(ref reached);
            return Task.CompletedTask;
        });
        var seeded = await host.SeedAll();
        var covered = new List<string>();
        foreach (var tool in host.Tools())
        {
            foreach (var argument in tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject())
            {
                if (!argument.Value.TryGetProperty("items", out var entry) || entry.GetProperty("type").GetString() == "string") continue;
                var name = $"{tool.ProtocolTool.Name} {argument.Name}";
                covered.Add(name);
                entry.GetProperty("type").GetString().ShouldBe("object", name);
                entry.GetProperty("additionalProperties").ValueKind.ShouldBe(JsonValueKind.False, name);
                foreach (var required in entry.GetProperty("required").EnumerateArray())
                {
                    entry.GetProperty("properties").GetProperty(required.GetString()!).GetProperty("type").GetString().ShouldBe("string", name);
                }

                var arguments = McpHost.Required(tool, seeded);
                var good = (arguments[argument.Name] ?? new JsonArray(new JsonObject { ["peer_id"] = "p1" })).AsArray()[0]!.AsObject();
                var first = entry.GetProperty("properties").EnumerateObject().First().Name;
                foreach (var (member, shown) in new[] { ("configuration", "configuration"), (first.ToUpperInvariant(), first.ToUpperInvariant()), ("", "(empty)") })
                {
                    var bad = (JsonObject)good.DeepClone();
                    bad[member] = null;
                    arguments[argument.Name] = new JsonArray(good.DeepClone(), bad);
                    Volatile.Write(ref reached, 0);
                    Code(await Call(host, tool.ProtocolTool.Name, arguments)).ShouldBe($"invalid: Unknown argument: {argument.Name}.1.{shown}.", name);
                    reached.ShouldBe(0, name);
                }
            }
        }

        covered.ShouldBe(["session_create peers", "session_add_peers peers", "message_add messages", "conclusion_create conclusions"], ignoreOrder: true);
    }

    private const string WrongForm = "invalid: An argument is missing or has the wrong form.";

    [Theory]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":[null]}""", "invalid: peers must not hold null.")]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":[{"peer_id":"a"},{"peer_id":"b"},{"peer_id":"a"}]}""", "invalid: peers names the same peer twice.")]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":["a"]}""", WrongForm)]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":{"a":{}}}""", WrongForm)]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":[{}]}""", WrongForm)]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":[{"peer_id":null}]}""", WrongForm)]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","peers":[{"peer_id":"a","observe_me":"yes"}]}""", WrongForm)]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","metadata":[1]}""", WrongForm)]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"n","metadata":{"a":1,"a":2}}""", "invalid: ")]
    [InlineData("session_create", """{"workspace_id":"A","session_id":"not an id"}""", "invalid: body.session_id: ")]
    [InlineData("peer_create", """{"workspace_id":"A","peer_id":"not an id"}""", "invalid: body.peer_id: ")]
    [InlineData("session_add_peers", """{"workspace_id":"A","session_id":"s1","peers":null}""", WrongForm)]
    [InlineData("session_add_peers", """{"workspace_id":"A","session_id":"s1","peers":[{"peer_id":"n"},{"peer_id":"n"}]}""", "invalid: peers names the same peer twice.")]
    [InlineData("session_remove_peers", """{"workspace_id":"A","session_id":"s1","peer_ids":["p1",null]}""", "invalid: ")]
    [InlineData("session_remove_peers", """{"workspace_id":"A","session_id":"s1","peer_ids":"p1"}""", WrongForm)]
    [InlineData("peer_set_card", """{"workspace_id":"A","peer_id":"p1","peer_card":[null]}""", "invalid: body.peer_card.0: ")]
    [InlineData("peer_set_card", """{"workspace_id":"A","peer_id":"p1","peer_card":null}""", WrongForm)]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[null]}""", "invalid: messages must not hold null.")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1"}]}""", "invalid: body.messages.0.content: ")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":null}]}""", "invalid: body.messages.0.content: ")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x","created_at":"yesterday"}]}""", WrongForm)]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x","metadata":{"a":1,"a":2}}]}""", "invalid: ")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}],"idempotency_key":""}""", "invalid: idempotency_key must contain")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}],"idempotency_key":" "}""", "invalid: idempotency_key must contain")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}],"idempotency_key":"a\nb"}""", "invalid: idempotency_key must contain")]
    [InlineData("message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}],"idempotency_key":"\u00e6"}""", "invalid: Idempotency-Key must contain")]
    [InlineData("conclusion_create", """{"workspace_id":"A","conclusions":[null]}""", "invalid: conclusions must not hold null.")]
    [InlineData("conclusion_create", """{"workspace_id":"A","conclusions":[{"content":"x","observer_id":"p1"}]}""", "invalid: observed_id must be")]
    [InlineData("conclusion_create", """{"workspace_id":"A","conclusions":[{"content":"x","observer_id":"p1","observed_id":null}]}""", "invalid: ")]
    [InlineData("workspace_schedule_dream", """{"workspace_id":"A","dream_type":"OMNI","observer":"p1"}""", "invalid: dream_type must be omni or card_refresh.")]
    [InlineData("workspace_schedule_dream", """{"workspace_id":"A","dream_type":null,"observer":"p1"}""", "invalid: ")]
    [InlineData("workspace_schedule_dream", """{"workspace_id":"A","dream_type":"omni","observer":null}""", WrongForm)]
    [InlineData("workspace_schedule_dream", """{"workspace_id":"A","dream_type":"card_refresh","observer":"p1","rebuild":"yes"}""", WrongForm)]
    [InlineData("session_delete", """{"workspace_id":"A","session_id":""}""", "invalid: ")]
    [InlineData("session_delete", """{"workspace_id":"A","session_id":null}""", WrongForm)]
    [InlineData("conclusion_delete", """{"workspace_id":"A","conclusion_id":null}""", WrongForm)]
    [InlineData("conclusion_delete", """{"workspace_id":"A"}""", WrongForm)]
    public async Task IllFormedArguments_AreTheCallersMistake_AndStoreNothing(string tool, string arguments, string error)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        await host.SeedAll();
        var before = await Stored(host);
        logs.Entries.Clear();

        Code(await Call(host, tool, arguments)).ShouldStartWith(error);

        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
        (await Stored(host)).ShouldBe(before);

        static async Task<string> Stored(AuthHost host)
        {
            var admin = host.Rest(AuthHost.Key("admin"));
            var all = new PageRequest(Size: 100);
            return JsonSerializer.Serialize(new object[]
            {
                await admin.ListPeersAsync("A", null, null, all), await admin.ListSessionsAsync("A", null, all),
                await admin.ListSessionPeersAsync("A", "s1", all), await admin.ListMessagesAsync("A", "s1", null, all),
                await admin.ListConclusionsAsync("A", null, all), await admin.GetPeerCardAsync("A", "p1"),
            });
        }
    }

    // The descriptions name REST's own limits, and a batch of the largest size gives an id for each entry, in order.
    [Fact]
    public async Task ABatch_HoldsAsMuchAsTheDescriptionsSay()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var admin = host.Rest(AuthHost.Key("admin"));

        var added = await Call(host, "message_add", Messages(100, 10));
        Code(added).ShouldBe("ok");
        var messages = added.GetProperty("structuredContent").GetProperty("messages").EnumerateArray().ToArray();
        messages.Length.ShouldBe(100);
        for (var i = 0; i < 100; i += 33)
        {
            (await admin.GetMessageAsync("A", "s1", messages[i].GetProperty("id").GetString()!)).Content.ShouldStartWith($"{i} ");
        }

        Code(await Call(host, "message_add", Messages(101, 10))).ShouldStartWith("invalid: body.messages: ");
        Code(await Call(host, "message_add", Messages(1, 25_000))).ShouldBe("ok");
        Code(await Call(host, "message_add", Messages(1, 25_001))).ShouldStartWith("invalid: ");
        (await admin.ListMessagesAsync("A", "s1", null, new())).Total.ShouldBe(102);

        var stated = await Call(host, "conclusion_create", Conclusions(100, 10));
        Code(stated).ShouldBe("ok");
        var conclusions = stated.GetProperty("structuredContent").GetProperty("conclusions").EnumerateArray().ToArray();
        conclusions.Length.ShouldBe(100);
        for (var i = 0; i < 100; i += 33)
        {
            (await admin.GetConclusionAsync("A", conclusions[i].GetProperty("id").GetString()!)).Content.ShouldStartWith($"{i} ");
        }

        Code(await Call(host, "conclusion_create", Conclusions(101, 10))).ShouldStartWith("invalid: body.conclusions: ");
        Code(await Call(host, "conclusion_create", Conclusions(1, 65_535))).ShouldBe("ok");
        Code(await Call(host, "conclusion_create", Conclusions(1, 65_536))).ShouldStartWith("invalid: ");
        (await admin.ListConclusionsAsync("A", null, new())).Total.ShouldBe(105);

        static string Text(int i, int length) => $"{i} ".PadRight(length, 'x');
        static JsonObject Messages(int count, int length) => new()
        {
            ["workspace_id"] = "A", ["session_id"] = "s1",
            ["messages"] = new JsonArray([.. Enumerable.Range(0, count).Select(i => new JsonObject { ["peer_id"] = "p1", ["content"] = Text(i, length) })]),
        };
        static JsonObject Conclusions(int count, int length) => new()
        {
            ["workspace_id"] = "A",
            ["conclusions"] = new JsonArray([.. Enumerable.Range(0, count).Select(i =>
                new JsonObject { ["observer_id"] = "p1", ["observed_id"] = "p1", ["content"] = Text(i, length) })]),
        };
    }

    [Fact]
    public async Task ASessionBeingDeleted_IsShownAsNotActive_AndTakesNothing()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        for (var i = 0; i < 2; i++)
        {
            (await Call(host, "session_delete", """{"workspace_id":"A","session_id":"s1"}""")).GetProperty("structuredContent").GetRawText()
                .ShouldBe("""{"workspace_id":"A","session_id":"s1","accepted":true}""");
        }

        (await Call(host, "session_list", """{"workspace_id":"A"}""")).GetProperty("structuredContent").GetProperty("sessions").EnumerateArray()
            .Single(session => session.GetProperty("id").GetString() == "s1").GetProperty("is_active").GetBoolean().ShouldBeFalse();
        Code(await Call(host, "message_add", """{"workspace_id":"A","session_id":"s1","messages":[{"peer_id":"p1","content":"x"}]}"""))
            .ShouldStartWith("conflict: ");
    }

    [Fact]
    public async Task ADream_IsCountedWhileItWaits_AndQueuedOnce()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var before = await Pending();
        for (var i = 0; i < 2; i++)
        {
            (await Call(host, "workspace_schedule_dream", """{"workspace_id":"A","dream_type":"omni","observer":"p1"}"""))
                .GetProperty("structuredContent").GetRawText()
                .ShouldBe("""{"workspace_id":"A","dream_type":"omni","observer":"p1","observed":"p1","accepted":true}""");
            (await Pending()).ShouldBe(before + 1);
        }

        host.Tools().Single(tool => tool.ProtocolTool.Name == "workspace_schedule_dream").ProtocolTool.InputSchema.GetProperty("properties")
            .GetProperty("dream_type").GetProperty("enum").GetRawText().ShouldBe("""["omni","card_refresh"]""");

        async Task<int> Pending() => (await Call(host, "workspace_queue_status", """{"workspace_id":"A"}"""))
            .GetProperty("structuredContent").GetProperty("pending_work_units").GetInt32();
    }

    [Theory]
    [InlineData("peer_create", "A peer that exists already is returned unchanged")]
    [InlineData("session_create", "A session that exists already is returned unchanged")]
    [InlineData("session_create", "The peers you give become its members in both cases")]
    [InlineData("session_add_peers", "the observe settings you give replace the ones it has")]
    [InlineData("session_remove_peers", "A peer's past stays")]
    [InlineData("peer_set_card", "Entries you leave out are gone")]
    [InlineData("message_add", "Repeating the call stores the messages twice, unless both calls have the same idempotency_key")]
    [InlineData("conclusion_create", "Repeating the call stores them again")]
    [InlineData("session_delete", "it finishes later, in the background")]
    [InlineData("conclusion_delete", "every conclusion that was reasoned only from it")]
    [InlineData("workspace_schedule_dream", "costs tokens. It can add conclusions, delete conclusions and rewrite the peer card")]
    public void TheDescriptions_SayWhatACallDoes(string tool, string text)
    {
        using var host = McpHost.Create();
        host.Tools().Single(registered => registered.ProtocolTool.Name == tool).ProtocolTool.Description.ShouldNotBeNull().ShouldContain(text);
    }
}
