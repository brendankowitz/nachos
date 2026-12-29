using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>The per-result size cap.</summary>
public sealed class ToolResultTests
{
    private static JsonElement Read(CallToolResult result)
    {
        var text = result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text;
        text.Length.ShouldBeLessThanOrEqualTo(ToolResult.MaxCharacters);
        var json = JsonElement.Parse(text);
        JsonElement.DeepEquals(json, result.StructuredContent!.Value).ShouldBeTrue();
        return json;
    }

    private static JsonObject Message(int id, string content) => new() { ["id"] = $"m{id}", ["content"] = content };

    [Fact]
    public void AResultThatFits_IsUnchanged()
    {
        var exact = new JsonObject { ["text"] = "" };
        exact["text"] = new string('x', ToolResult.MaxCharacters - exact.ToJsonString().Length);

        var json = Read(ToolResult.Success(exact, "text"));

        json.GetRawText().Length.ShouldBe(ToolResult.MaxCharacters);
        json.TryGetProperty("truncated", out _).ShouldBeFalse();
    }

    // One, two and more UTF-16 units, and characters JSON must escape; the shift moves the cut over every position in a pair.
    [Theory]
    [InlineData("x")]
    [InlineData("é")]
    [InlineData("😀")]
    [InlineData("a😀")]
    [InlineData("\"\n\u0001")]
    public void LongText_IsCutBetweenCharacters_AndUsesTheRoom(string unit)
    {
        for (var shift = 0; shift < 14; shift++)
        {
            var full = new string('s', shift) + string.Concat(Enumerable.Repeat(unit, 70_000));
            var json = Read(ToolResult.Success(new JsonObject { ["id"] = "p", ["text"] = full }, "text"));

            json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
            json.GetProperty("id").GetString().ShouldBe("p");
            var text = json.GetProperty("text").GetString()!;
            full.StartsWith(text, StringComparison.Ordinal).ShouldBeTrue();
            char.IsHighSurrogate(text[^1]).ShouldBeFalse();
            text.Length.ShouldBeGreaterThan(9_000);
        }
    }

    [Fact]
    public void Messages_LoseTheOldestFirst_BeforeAnythingElseIsCut()
    {
        var messages = new JsonArray([.. Enumerable.Range(0, 100).Select(i => Message(i, new string('x', 1_000)))]);
        var json = Read(ToolResult.Success(new JsonObject { ["peer_representation"] = "kept", ["messages"] = messages },
            "messages", "peer_representation"));

        var ids = json.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToArray();
        ids.Length.ShouldBeInRange(50, 60);
        ids.ShouldBe(Enumerable.Range(100 - ids.Length, ids.Length).Select(i => $"m{i}"));
        json.GetProperty("peer_representation").GetString().ShouldBe("kept");
    }

    [Fact]
    public void WhenEverythingIsLong_TheResultStillFits()
    {
        var json = Read(ToolResult.Success(new JsonObject
        {
            ["summary"] = Message(0, new string('"', 100_000)),
            ["peer_representation"] = new string('\u0002', 100_000),
            ["peer_card"] = new JsonArray(new string('a', 100_000), new string('b', 100_000)),
            ["messages"] = new JsonArray(Message(1, new string('x', 100_000)), Message(2, new string('y', 100_000))),
        }, "messages", "peer_representation", "summary", "peer_card"));

        json.GetProperty("messages").EnumerateArray().Single().GetProperty("id").GetString().ShouldBe("m2");
        json.GetProperty("peer_card").EnumerateArray().Single().GetString()!.ShouldStartWith("a");
    }

    [Fact]
    public void KeyedEntries_AreDroppedWhole()
    {
        var sessions = new JsonObject(Enumerable.Range(0, 2_000).Select(i =>
            KeyValuePair.Create($"session-{i}", (JsonNode?)new JsonObject { ["pending_work_units"] = i, ["session_id"] = $"session-{i}" })));
        var json = Read(ToolResult.Success(new JsonObject { ["total"] = 1, ["sessions"] = sessions }, "sessions"));

        json.GetProperty("total").GetInt32().ShouldBe(1);
        json.GetProperty("sessions").EnumerateObject().Count().ShouldBeInRange(500, 1_999);
    }

    // Session ids are chosen by callers, so one may equal a member name of ours.
    [Fact]
    public void KeyedEntries_NamedLikeOurMembers_AreStillEntries()
    {
        string[] names = ["content", "summary", "messages", "sessions", "peer_card", "peer_representation", "truncated"];
        var sessions = new JsonObject(names.Concat(Enumerable.Range(0, 2_000).Select(i => $"session-{i}")).Select(name =>
            KeyValuePair.Create(name, (JsonNode?)new JsonObject { ["session_id"] = name, ["total_work_units"] = 1 })));

        var json = Read(ToolResult.Success(new JsonObject { ["sessions"] = sessions }, "sessions")).GetProperty("sessions");

        json.EnumerateObject().Count().ShouldBeInRange(500, 1_999);
        foreach (var name in names)
        {
            json.GetProperty(name).GetProperty("session_id").GetString().ShouldBe(name);
        }
    }

    [Fact]
    public void AHugeMember_LeavesTheOthersAShare()
    {
        var messages = new JsonArray([.. Enumerable.Range(0, 100).Select(i => Message(i, new string('x', 1_000)))]);
        var json = Read(ToolResult.Success(new JsonObject
        {
            ["peer_representation"] = new string('r', 500_000),
            ["messages"] = messages,
        }, "messages", "peer_representation"));

        json.GetProperty("messages").GetArrayLength().ShouldBeInRange(15, 25);
        json.GetProperty("messages").EnumerateArray().Last().GetProperty("id").GetString().ShouldBe("m99");
        json.GetProperty("peer_representation").GetString()!.Length.ShouldBeGreaterThan(20_000);
    }

    [Fact]
    public async Task ASessionOverTheCap_KeepsItsNewestMessages()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var text = string.Concat(Enumerable.Repeat("remembering 😀 ", 160));
        for (var batch = 0; batch < 2; batch++)
        {
            await host.Rest(AuthHost.Key("admin")).CreateMessagesAsync("A", "s1",
                [.. Enumerable.Range(0, 20).Select(i => new MessageCreate($"{batch * 20 + i} {text}", "p1"))]);
        }

        await using var mcp = await host.Connect(AuthHost.Key("session"));
        var json = Read(await mcp.CallToolAsync("session_get_context",
            new Dictionary<string, object?> { ["workspace_id"] = "A", ["session_id"] = "s1", ["tokens"] = 20_000 }));

        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        json.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!.ShouldStartWith("39 remembering");
    }
}
