using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-11 through every tool: whatever is long in its answer, the result fits and says what is missing.</summary>
public sealed class McpLongResultTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly McpHost.Seeded Ids = new("m1", "m2", "c1", "c2");

    /// <param name="Tool">The tool.</param>
    /// <param name="Part">The member of its result that is long.</param>
    /// <param name="Answer">The answer of the client, made from the long texts.</param>
    /// <param name="Dropped">Whether an entry has no text that can be cut, so that a single one that is too long is left out.</param>
    private sealed record Long(string Tool, string Part, Func<string[], Task> Answer, bool Dropped = false);

    private static readonly Long[] Cases =
    [
        new("workspace_queue_status", "sessions", texts => Task.FromResult(new QueueStatus(1, 0, 0, 1,
            texts.ToDictionary(text => text, text => new SessionQueueStatus(text, 1, 0, 0, 1)))), Dropped: true),
        new("workspace_search", "messages", Messages),
        new("peer_get_card", "peer_card", texts => Task.FromResult(new PeerCardResponse(texts))),
        new("peer_list", "peers", Peers, Dropped: true),
        new("peer_list_sessions", "sessions", Sessions, Dropped: true),
        new("peer_chat", "content", texts => Task.FromResult(new DialecticResponse(string.Concat(texts)))),
        new("peer_get_context", "representation", texts => Task.FromResult(new PeerContext("p1", "p1", string.Concat(texts), ["short"]))),
        new("peer_get_context", "peer_card", texts => Task.FromResult(new PeerContext("p1", "p1", "short", texts))),
        new("peer_get_representation", "representation", texts => Task.FromResult(new RepresentationResponse(string.Concat(texts)))),
        new("peer_search", "messages", Messages),
        new("session_list", "sessions", Sessions, Dropped: true),
        new("session_list_peers", "peers", Peers, Dropped: true),
        new("session_search", "messages", Messages),
        new("message_list", "messages", texts => Page(texts, text => Message(text))),
        new("message_get", "content", texts => Task.FromResult(Message(string.Concat(texts)))),
        new("message_get", "metadata", texts => Task.FromResult(Message("short",
            new(texts.Select((text, i) => KeyValuePair.Create($"key{i}", (JsonNode?)text))))), Dropped: true),
        new("message_add", "messages", texts => Task.FromResult<IReadOnlyList<Message>>([.. texts.Select(text => Message("short") with { PeerId = text })]), Dropped: true),
        new("conclusion_create", "conclusions", texts => Task.FromResult<IReadOnlyList<Conclusion>>([.. texts.Select(text => Conclusion("short") with { Id = text })]), Dropped: true),
        new("conclusion_list", "conclusions", texts => Page(texts, text => Conclusion(text))),
        new("conclusion_query", "conclusions", texts => Task.FromResult<IReadOnlyList<Conclusion>>([.. texts.Select(text => Conclusion(text))])),
        new("conclusion_get", "content", texts => Task.FromResult(Conclusion(string.Concat(texts)))),
        new("conclusion_get", "source_ids", texts => Task.FromResult(Conclusion("short", sources: texts))),
        new("conclusion_get", "source_message_ids", texts => Task.FromResult(Conclusion("short", messages: texts))),
    ];

    private static Task<Page<T>> Page<T>(string[] texts, Func<string, T> entry) =>
        Task.FromResult(new Page<T>([.. texts.Select(entry)], texts.Length, 1, 20, 1));

    private static Task<Page<Peer>> Peers(string[] texts) => Page(texts, text => new Peer(text, "A", Now, [], [], "uid"));

    private static Task<Page<Session>> Sessions(string[] texts) => Page(texts, text => new Session(text, true, "A", [], [], Now, "uid"));

    private static Task<IReadOnlyList<Message>> Messages(string[] texts) => Task.FromResult<IReadOnlyList<Message>>([.. texts.Select(text => Message(text))]);

    private static Message Message(string content, JsonObject? metadata = null) => new("m1", content, "p1", "s1", metadata ?? [], Now, "A", 1);

    private static Conclusion Conclusion(string content, string[]? sources = null, string[]? messages = null) =>
        new("c1", content, "p1", "p1", "s1", "explicit", 1, sources ?? [], Now, messages);

    public static TheoryData<string, string, int, int> Shapes()
    {
        var data = new TheoryData<string, string, int, int>();
        foreach (var entry in Cases)
        {
            data.Add(entry.Tool, entry.Part, 40, 3_000);
            data.Add(entry.Tool, entry.Part, 1, 100_000);
            data.Add(entry.Tool, entry.Part, 3, 100_000);
        }

        return data;
    }

    // An id is never shortened, because that would make another id of it.
    [Theory]
    [InlineData("message_get", false)]
    [InlineData("conclusion_get", false)]
    [InlineData("session_create", true)]
    [InlineData("peer_create", true)]
    public async Task AnIdThatIsOneCharacterTooLong_GivesAnErrorInsteadOfTheResult(string name, bool changes)
    {
        var id = "x";
        using var host = McpHost.Create();
        host.AnswerToolsWith(() => name switch
        {
            "message_get" => Task.FromResult(Message("short") with { Id = id }),
            "conclusion_get" => Task.FromResult(Conclusion("short") with { Id = id }),
            "session_create" => Task.FromResult(new Session(id, true, "A", [], [], Now, "uid")),
            _ => Task.FromResult(new Peer(id, "A", Now, [], [], "uid")),
        });
        var tool = host.Tools().Single(tool => tool.ProtocolTool.Name == name);
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        id = new string('x', id.Length + ToolResult.MaxCharacters - Text(await Call()).Length);
        var whole = await Call();
        whole.IsError.ShouldNotBe(true);
        Text(whole).Length.ShouldBe(ToolResult.MaxCharacters);
        Text(whole).ShouldContain($"\"{id}\"");
        whole.StructuredContent!.Value.TryGetProperty("truncated", out _).ShouldBeFalse();

        id += "x";
        var result = await Call();
        result.IsError.ShouldBe(true);
        Text(result).Length.ShouldBeLessThan(2_000);
        var error = result.StructuredContent!.Value;
        error.GetProperty("code").GetString().ShouldBe("too_large");
        var detail = error.GetProperty("detail").GetString()!;
        detail.ShouldStartWith("The answer is too large.");
        detail.Contains("The change may have been made", StringComparison.Ordinal).ShouldBe(changes, detail);

        async Task<CallToolResult> Call() =>
            await mcp.CallToolAsync(name, McpHost.Required(tool, Ids).ToDictionary(a => a.Key, a => (object?)a.Value));
    }

    // Without a part to shorten, a result that is over the limit gets longer still, by the member that says so. With one, the
    // longest id that fits fills the result to the last character.
    [Fact]
    public void NextToAPartThatIsShortened_AnIdMayFillTheResultExactly()
    {
        int fits = 1, over = ToolResult.MaxCharacters;
        while (over - fits > 1)
        {
            var length = (fits + over) / 2;
            if (Result(length) is null) over = length;
            else fits = length;
        }

        var result = Result(fits).ShouldNotBeNull();
        Text(result).Length.ShouldBe(ToolResult.MaxCharacters);
        result.StructuredContent!.Value.GetProperty("id").GetString()!.Length.ShouldBe(fits);
        result.StructuredContent!.Value.GetProperty("cut").GetRawText().ShouldBe("""{"content":"chars"}""");

        static CallToolResult? Result(int length)
        {
            try
            {
                return ToolResult.Success(new() { ["id"] = new string('x', length), ["content"] = new string('y', 100_000) }, "content");
            }
            catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            {
                return null;
            }
        }
    }

    private static string Text(CallToolResult result) => result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text;

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task ALongPart_IsShortened_AndTheResultSaysSo(string name, string part, int count, int length)
    {
        var entry = Cases.Single(entry => entry.Tool == name && entry.Part == part);
        string[] texts = [.. Enumerable.Range(0, count).Select(i => $"{i} {new string('x', length)}")];
        using var host = McpHost.Create();
        host.AnswerToolsWith(() => entry.Answer(texts));
        var tool = host.Tools().Single(tool => tool.ProtocolTool.Name == name);
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        var result = await mcp.CallToolAsync(name, McpHost.Required(tool, Ids).ToDictionary(a => a.Key, a => (object?)a.Value));

        result.IsError.ShouldNotBe(true);
        result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text.Length.ShouldBeLessThanOrEqualTo(ToolResult.MaxCharacters);
        var json = result.StructuredContent!.Value;
        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        json.GetProperty("cut").GetRawText().ShouldBe($$"""{"{{part}}":"chars"}""");
        var kept = json.GetProperty(part);
        var left = kept.ValueKind switch
        {
            JsonValueKind.Array => kept.GetArrayLength(),
            JsonValueKind.Object => kept.EnumerateObject().Count(),
            _ => count,
        };
        if (kept.ValueKind == JsonValueKind.String)
        {
            kept.GetString()!.ShouldStartWith("0 x");
            kept.GetString()!.Length.ShouldBeGreaterThan(50_000);
        }
        else if (length == 100_000)
        {
            left.ShouldBe(entry.Dropped ? 0 : 1);
        }
        else
        {
            // Two copies of a session's id are in its entry of the queue.
            left.ShouldBeInRange(name == "workspace_queue_status" ? 5 : 15, count - 1);
        }

        if (left > 0) kept.GetRawText().ShouldContain("0 x");
        if (left == count)
        {
            json.TryGetProperty("omitted", out _).ShouldBeFalse();
        }
        else
        {
            json.GetProperty("omitted").GetRawText().ShouldBe($$"""{"{{part}}":{{count - left}}}""");
        }
    }

    private static readonly string[] LongList = [.. Enumerable.Range(0, 35).Select(i => $"{i} {new string('x', 1_000)}")];
    private static readonly string LongText = new('x', 35_000);

    /// <summary>Two long parts of which one has to be shortened, the more expendable one first.</summary>
    private static readonly Dictionary<string, (string Tool, Task Answer)> Pairs = new()
    {
        ["source_message_ids before source_ids"] = ("conclusion_get", Task.FromResult(Conclusion("short", LongList, LongList))),
        ["source_message_ids before content"] = ("conclusion_get", Task.FromResult(Conclusion(LongText, messages: LongList))),
        ["source_ids before content"] = ("conclusion_get", Task.FromResult(Conclusion(LongText, sources: LongList))),
        ["metadata before content"] = ("message_get", Task.FromResult(Message(LongText,
            new(LongList.Select((text, i) => KeyValuePair.Create($"key{i}", (JsonNode?)text)))))),
        ["representation before peer_card"] = ("peer_get_context", Task.FromResult(new PeerContext("p1", "p1", LongText, LongList))),
        ["messages before peer_representation"] = ("session_get_context", Context([.. LongList.Select(text => Message(text))], representation: LongText)),
        ["peer_representation before summary"] = ("session_get_context", Context([], LongText, LongText)),
        ["summary before peer_card"] = ("session_get_context", Context([], summary: LongText, card: LongList)),
    };

    private static Task<SessionContext> Context(Message[] messages, string? representation = null, string? summary = null, string[]? card = null) =>
        Task.FromResult(new SessionContext("s1", messages, summary is null ? null : new Summary(summary, "m1", "short", Now, 1), representation, card));

    public static TheoryData<string> PairNames() => [.. Pairs.Keys];

    [Theory]
    [MemberData(nameof(PairNames))]
    public async Task OfTwoLongParts_TheMoreExpendableOneGivesWay(string pair)
    {
        var (name, answer) = Pairs[pair];
        var parts = pair.Split(" before ");
        using var host = McpHost.Create();
        host.AnswerToolsWith(() => answer);
        var tool = host.Tools().Single(tool => tool.ProtocolTool.Name == name);
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        var result = await mcp.CallToolAsync(name, McpHost.Required(tool, Ids).ToDictionary(a => a.Key, a => (object?)a.Value));

        var json = result.StructuredContent!.Value;
        json.GetProperty("cut").GetRawText().ShouldBe($$"""{"{{parts[0]}}":"chars"}""");
        json.GetProperty(parts[1]).GetRawText().Length.ShouldBeGreaterThan(LongText.Length);
    }

    [Theory]
    [InlineData(61, false)]
    [InlineData(62, true)]
    [InlineData(63, true)]
    [InlineData(64, true)]
    public async Task DeepMetadata_IsReadWhole_OrLeftOutAndNamed(int levels, bool leftOut)
    {
        var logs = new LogCapture();
        using var host = McpHost.Create(logs: logs);
        await host.SeedAll();
        JsonNode nested = "deepest";
        for (var level = 0; level < levels; level++)
        {
            nested = level % 2 == 1 || level == levels - 1 ? new JsonObject { ["a"] = nested } : new JsonArray(nested);
        }

        var stored = await host.Rest(AuthHost.Key("admin")).CreateMessagesAsync("A", "s1", [new MessageCreate("kept", "p1", nested.AsObject())]);
        logs.Entries.Clear();
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        var result = await mcp.CallToolAsync("message_get",
            new Dictionary<string, object?> { ["workspace_id"] = "A", ["session_id"] = "s1", ["message_id"] = stored[0].Id });

        result.IsError.ShouldNotBe(true);
        var json = result.StructuredContent!.Value;
        JsonElement.DeepEquals(json, JsonElement.Parse(result.Content.OfType<TextContentBlock>().Single().Text)).ShouldBeTrue();
        json.GetProperty("content").GetString().ShouldBe("kept");
        if (leftOut)
        {
            json.GetProperty("metadata").ValueKind.ShouldBe(JsonValueKind.Null);
            json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
            json.GetProperty("cut").GetRawText().ShouldBe("""{"metadata":"depth"}""");
        }
        else
        {
            json.GetProperty("metadata").GetRawText().ShouldBe(nested.ToJsonString());
            json.TryGetProperty("truncated", out _).ShouldBeFalse();
        }

        json.TryGetProperty("omitted", out _).ShouldBeFalse();
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Warning);
        mcp.ServerInstructions.ShouldNotBeNull().ShouldContain("\"depth\": the part nests too deeply to be sent, so it is null, and only the REST API can read it");
    }

    [Fact]
    public void EveryTool_HasALongCase()
    {
        using var host = McpHost.Create();
        // An overview is a few numbers; ToolResultTests has the long parts of a session's context. The others give ids, at most a time.
        Cases.Select(entry => entry.Tool).Distinct().Concat(["workspace_inspect", "session_get_context",
                "peer_create", "peer_set_card", "session_create", "session_add_peers", "session_remove_peers",
                "session_delete", "conclusion_delete", "workspace_schedule_dream"])
            .ShouldBe(host.Tools().Select(tool => tool.ProtocolTool.Name), ignoreOrder: true);
    }
}
