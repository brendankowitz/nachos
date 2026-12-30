using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Api.Tests.Auth;
using Nachos.Core.Validation;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>The per-result size cap, and INV-11: a shortened result says what it left out.</summary>
public sealed class ToolResultTests
{
    private static readonly string[] LossMembers = ["omitted", "cut"];

    private static JsonElement Read(CallToolResult result)
    {
        var text = result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text;
        text.Length.ShouldBeLessThanOrEqualTo(ToolResult.MaxCharacters);
        var json = JsonElement.Parse(text);
        JsonElement.DeepEquals(json, result.StructuredContent!.Value).ShouldBeTrue();
        // The three members come together: a result is complete, or it says what is missing.
        var parts = Names(json, "cut").ToArray();
        Names(json, "omitted").ShouldBeSubsetOf(parts);
        json.TryGetProperty("truncated", out var truncated).ShouldBe(parts.Length > 0);
        if (parts.Length > 0) truncated.ValueKind.ShouldBe(JsonValueKind.True);
        foreach (var part in parts) json.TryGetProperty(part, out _).ShouldBeTrue(part);
        return json;

        static IEnumerable<string> Names(JsonElement json, string member)
        {
            if (!json.TryGetProperty(member, out var value)) return [];
            value.EnumerateObject().ShouldNotBeEmpty();
            return value.EnumerateObject().Select(part => part.Name);
        }
    }

    /// <summary>Exactly what the result says it lost, such as <c>messages:3 summary:chars</c>.</summary>
    private static string Lost(JsonElement json) => string.Join(' ', LossMembers
        .Where(member => json.TryGetProperty(member, out _))
        .SelectMany(member => json.GetProperty(member).EnumerateObject().Select(part => $"{part.Name}:{part.Value}")));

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
            Lost(json).ShouldBe("text:chars");
            json.GetProperty("id").GetString().ShouldBe("p");
            var text = json.GetProperty("text").GetString()!;
            full.StartsWith(text, StringComparison.Ordinal).ShouldBeTrue();
            char.IsHighSurrogate(text[^1]).ShouldBeFalse();
            text.Length.ShouldBeGreaterThan(9_000);
        }
    }

    // Counted in allocations, which are the same on every machine. Only what the result keeps is written, however much was left out.
    [Theory]
    [InlineData("tea ")]
    [InlineData("\"")]
    [InlineData("\u0001")]
    [InlineData("a\n")]
    [InlineData("é")]
    [InlineData("😀")]
    public void ALongResult_IsMeasuredWithoutWritingIt(string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit, 25_000 / unit.Length));
        // The first call also pays for what is loaded once.
        Allocated(1);
        var few = Allocated(3);
        var many = Allocated(100);

        few.ShouldBeLessThan(3_000_000);
        // What the nodes of 97 more messages take to walk, not their 2.4 million characters.
        (many - few).ShouldBeLessThan(200_000);

        long Allocated(int count)
        {
            var data = new JsonObject { ["messages"] = new JsonArray([.. Enumerable.Range(0, count).Select(i => Message(i, text))]) };
            // An entry of its own, so that every count is over the limit and cut in the same place.
            data["summary"] = Message(0, new string('s', 100_000));
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = ToolResult.Success(data, "messages", "summary");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Read(result).GetProperty("truncated").GetBoolean().ShouldBeTrue();
            return allocated;
        }
    }

    [Fact]
    public void Messages_LoseTheOldestFirst_BeforeAnythingElseIsCut()
    {
        var messages = new JsonArray([.. Enumerable.Range(0, 100).Select(i => Message(i, new string('x', 1_000)))]);
        var json = Read(ToolResult.Success(new JsonObject { ["peer_representation"] = "kept", ["messages"] = messages },
            new("messages", KeepsEnd: true), "peer_representation"));

        var ids = json.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToArray();
        ids.Length.ShouldBeInRange(50, 60);
        Lost(json).ShouldBe($"messages:{100 - ids.Length} messages:chars");
        ids.ShouldBe(Enumerable.Range(100 - ids.Length, ids.Length).Select(i => $"m{i}"));
        json.GetProperty("peer_representation").GetString().ShouldBe("kept");
    }

    // The tool decides, not the name of the member.
    [Theory]
    [InlineData("messages", false)]
    [InlineData("messages", true)]
    [InlineData("conclusions", false)]
    [InlineData("conclusions", true)]
    public void AList_LosesItsLastEntries_UnlessTheToolKeepsItsEnd(string name, bool keepsEnd)
    {
        var entries = new JsonArray([.. Enumerable.Range(0, 100).Select(i => Message(i, new string('x', 1_000)))]);
        var data = new JsonObject { [name] = entries };

        var json = Read(keepsEnd ? ToolResult.Success(data, new ToolResult.Part(name, KeepsEnd: true)) : ToolResult.Success(data, name));

        var ids = json.GetProperty(name).EnumerateArray().Select(entry => entry.GetProperty("id").GetString()).ToArray();
        ids.Length.ShouldBeInRange(25, 60);
        ids.ShouldBe(Enumerable.Range(keepsEnd ? 100 - ids.Length : 0, ids.Length).Select(i => $"m{i}"));
        Lost(json).ShouldBe($"{name}:{100 - ids.Length} {name}:chars");
    }

    // The length can be in the text, which is cut, or elsewhere, and then no part of the entry can stay.
    [Theory]
    [InlineData(1, 100_000, 1, "entries:chars")]
    [InlineData(100_000, 100, 0, "entries:1 entries:chars")]
    [InlineData(100_000, 100_000, 0, "entries:1 entries:chars")]
    [InlineData(100_000, null, 0, "entries:1 entries:chars")]
    public void OneOversizedEntry_IsCutInItsContent_OrLeftOut(int id, int? content, int kept, string lost)
    {
        var entry = new JsonObject { ["id"] = new string('i', id) };
        if (content is { } length) entry["content"] = new string('x', length);

        var json = Read(ToolResult.Success(new JsonObject { ["entries"] = new JsonArray(entry) }, "entries"));

        json.GetProperty("entries").GetArrayLength().ShouldBe(kept);
        Lost(json).ShouldBe(lost);
    }

    // Any part, also one that would be too long, next to parts that are only too long.
    [Fact]
    public void APartNestedTooDeeply_IsNull_WhateverItsKind()
    {
        JsonNode Nested(int levels) => levels == 1 ? new JsonArray(new string('x', 70_000)) : new JsonArray(Nested(levels - 1));
        var json = Read(ToolResult.Success(new JsonObject
        {
            ["list"] = Nested(ToolResult.MaxDepth + 1),
            ["map"] = new JsonObject { ["a"] = 1, ["b"] = Nested(ToolResult.MaxDepth) },
            ["text"] = new string('y', 70_000),
        }, "list", "map", "text"));

        Lost(json).ShouldBe("list:depth map:depth text:chars");
        json.GetProperty("list").ValueKind.ShouldBe(JsonValueKind.Null);
        json.GetProperty("map").ValueKind.ShouldBe(JsonValueKind.Null);
        json.GetProperty("text").GetString()!.Length.ShouldBeGreaterThan(9_000);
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
        }, new("messages", KeepsEnd: true), "peer_representation", "summary", "peer_card"));

        Lost(json).ShouldBe("messages:1 peer_card:1 messages:chars peer_representation:chars summary:chars peer_card:chars");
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
        var kept = json.GetProperty("sessions").EnumerateObject().Count();
        kept.ShouldBeInRange(500, 1_999);
        Lost(json).ShouldBe($"sessions:{2_000 - kept} sessions:chars");
    }

    // Around the limit, where the members that report the loss could themselves pass it.
    // The texts are those whose length as JSON is not their own: escapes of both lengths, pairs, halves of pairs, and texts that
    // look like escapes.
    [Theory]
    [InlineData("")]
    [InlineData("\"\\\n\t")]
    [InlineData("\u0001\u2028\uFFFF")]
    [InlineData("😀é😀")]
    [InlineData("\\uD83D\\uDE00")]
    [InlineData("halves")]
    public void AResultOfAnySizeNearTheLimit_Fits_AndIsCompleteExactlyWhenItSaysSo(string special)
    {
        // Not an attribute's argument, because it is no text that UTF-8 can hold.
        if (special == "halves") special = "\uD83D\uD83D\uDE00\uDE00\uD83D";
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        for (var size = ToolResult.MaxCharacters - 300; size < ToolResult.MaxCharacters + 300; size++)
        {
            ToolResult.Part[] parts = [new("messages", KeepsEnd: true), "peer_representation", "summary", "peer_card"];
            var data = new JsonObject
            {
                ["messages"] = new JsonArray([.. Enumerable.Range(0, 15).Select(i => Message(i, new string('x', 1_000)))]),
                ["peer_representation"] = new string('r', 14_000),
                ["summary"] = Message(0, new string('s', 14_000)),
                ["peer_card"] = new JsonArray([.. Enumerable.Range(0, 12).Select(i => (JsonNode?)new string('c', 1_000))]),
                ["empty"] = new JsonArray(new JsonObject(), new JsonArray(), null, true, 1.5, DateTimeOffset.UnixEpoch),
                [special + "name"] = special,
                ["rest"] = "",
            };
            data["rest"] = new string('z', size - ToolResult.WholePairs(data.ToJsonString(relaxed)).Length);

            var json = Read(ToolResult.Success(data, parts));

            json.TryGetProperty("truncated", out _).ShouldBe(size > ToolResult.MaxCharacters, $"{size}");
        }
    }

    [Fact]
    public void ALongErrorDetail_SaysThatItWasCut() =>
        Lost(Read(ToolResult.Error("invalid", new string('x', 70_000)))).ShouldBe("detail:chars");

    [Fact]
    public async Task TheInstructionsAndTheDescription_SayWhichMessagesAreLeftOut()
    {
        using var host = McpHost.Create();
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        mcp.ServerInstructions.ShouldNotBeNull().ShouldContain("session_get_context lose the oldest first, every other list its last entries");
        foreach (var member in new[] { "\"truncated\"", "\"cut\"", "\"omitted\"" }) mcp.ServerInstructions.ShouldContain(member);
        (await mcp.ListToolsAsync()).Single(tool => tool.Name == "session_get_context").Description.ShouldContain("the oldest messages are left out first");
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
        }, new("messages", KeepsEnd: true), "peer_representation"));

        json.GetProperty("messages").GetArrayLength().ShouldBeInRange(15, 25);
        json.GetProperty("messages").EnumerateArray().Last().GetProperty("id").GetString().ShouldBe("m99");
        json.GetProperty("peer_representation").GetString()!.Length.ShouldBeGreaterThan(20_000);
        Lost(json).ShouldBe($"messages:{100 - json.GetProperty("messages").GetArrayLength()} messages:chars peer_representation:chars");
    }

    [Fact]
    public async Task AQueueWithManySessions_IsCappedThroughTheTool()
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var admin = host.Rest(AuthHost.Key("admin"));
        for (var i = 0; i < 400; i++)
        {
            var session = $"session-{i}-{new string('x', 100)}";
            await admin.GetOrCreateSessionAsync("A", session);
            await host.Store.Messages.AppendAsync("A", session,
                new([new("p1", "text", 1, null, null)], Summary: new(1, 1)), default);
        }

        var json = await Capped(host, "admin", "workspace_queue_status", new() { ["workspace_id"] = "A" });

        var kept = json.GetProperty("sessions").EnumerateObject().Count();
        kept.ShouldBeInRange(100, 399);
        var all = (await admin.GetQueueStatusAsync("A")).Sessions!.Count;
        Lost(json).ShouldBe($"sessions:{all - kept} sessions:chars");
        json.GetProperty("total_work_units").GetInt64().ShouldBeGreaterThanOrEqualTo(400);
    }

    // The largest card that the API accepts fits in a result if its text is plain. Two kinds of card do not fit:
    // "quotes" is as large as the API accepts, but of quotation marks, which take two characters each in the result;
    // "stored" was written to the store directly and is larger than the API accepts.
    [Theory]
    [InlineData("quotes")]
    [InlineData("stored")]
    public async Task ALongCard_IsCappedThroughTheTool(string kind)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        string[] entries = [.. Enumerable.Range(0, InputLimits.MaxPeerCardEntries).Select(i => kind == "quotes"
            ? $"{i} ".PadRight(InputLimits.MaxPeerCardCharacters / InputLimits.MaxPeerCardEntries, '"')
            : $"{i} {new string('x', 900)}")];
        if (kind == "quotes")
        {
            await host.Rest(AuthHost.Key("admin")).SetPeerCardAsync("A", "p1", entries);
        }
        else
        {
            await host.Store.PeerCards.SetAsync("A", "p1", "p1", entries, PeerCardAuthor.Api, default);
        }

        var json = await Capped(host, "peer", "peer_get_card", new() { ["workspace_id"] = "A", ["peer_id"] = "p1" });

        var kept = json.GetProperty("peer_card").EnumerateArray().Select(entry => entry.GetString()!).ToArray();
        kept.Length.ShouldBeInRange(50, 99);
        Lost(json).ShouldBe($"peer_card:{entries.Length - kept.Length} peer_card:chars");
        kept[..^1].ShouldBe(entries[..(kept.Length - 1)]);
        entries[kept.Length - 1].ShouldStartWith(kept[^1].TrimEnd('…'));
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("messages")]
    [InlineData("peer_representation")]
    [InlineData("peer_card")]
    public async Task EachLongPartOfAContext_IsCappedThroughTheTool(string part)
    {
        string[] entries = [.. Enumerable.Range(0, 40).Select(i => $"start {i} {new string('x', 3_000)}")];
        var text = string.Join('\n', entries);
        var now = DateTimeOffset.UnixEpoch;
        using var host = McpHost.Create();
        host.AnswerToolsWith(() => Task.FromResult(new SessionContext("s1",
            part == "messages" ? [.. entries.Select((entry, i) => new Message($"m{i}", entry, "p1", "s1", [], now, "A", 1))] : [],
            part == "summary" ? new Summary(text, "m0", "short", now, 1) : null,
            part == "peer_representation" ? text : null,
            part == "peer_card" ? entries : null)));

        var json = await Capped(host, "workspace", "session_get_context", new() { ["workspace_id"] = "A", ["session_id"] = "s1" });

        var kept = json.GetProperty(part);
        Lost(json).ShouldBe(kept.ValueKind == JsonValueKind.Array ? $"{part}:{entries.Length - kept.GetArrayLength()} {part}:chars" : $"{part}:chars");
        switch (part)
        {
            case "summary":
                kept.GetProperty("content").GetString()!.ShouldStartWith("start 0 ");
                kept.GetProperty("content").GetString()!.Length.ShouldBeGreaterThan(40_000);
                break;
            case "messages":
                kept.EnumerateArray().Last().GetProperty("content").GetString()!.ShouldStartWith("start 39 ");
                break;
            case "peer_representation":
                kept.GetString()!.ShouldStartWith("start 0 ");
                break;
            case "peer_card":
                kept[0].GetString()!.ShouldStartWith("start 0 ");
                break;
        }
    }

    private static async Task<JsonElement> Capped(AuthHost host, string identity, string tool, Dictionary<string, object?> arguments)
    {
        await using var mcp = await host.Connect(AuthHost.Key(identity));
        var json = Read(await mcp.CallToolAsync(tool, arguments));
        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        json.GetRawText().Length.ShouldBeGreaterThan(40_000);
        return json;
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
        Lost(json).ShouldStartWith("messages:");
    }
}
