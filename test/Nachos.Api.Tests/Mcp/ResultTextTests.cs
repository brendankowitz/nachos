using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>How the text of a result is written, and what that leaves room for.</summary>
public sealed class ResultTextTests
{
    private const string Emoji = "\U0001F600";
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] Pieces =
    [
        Emoji, "\U00010000", "\U0010FFFF", "\ud83d", "\ude00", "a", "\u00e9", "\u4e2d", "\"", "\\", "\n", "\0", "\u001f", "\u007f", "\u2028", "\ufffd", "<", "\\ud83d\\ude00", "\\uD83D", "\\uDE00", "\\\\uD83D\\uDE00", "\\u",
    ];

    private static string Text(CallToolResult result) => result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text;

    // The framework's own encoder is the measure: the same text, but for the pairs.
    [Fact]
    public void AnyText_IsWrittenAsTheFrameworkWould_ExceptForWholePairs()
    {
        for (var seed = 0; seed < 2_000; seed++)
        {
            var random = new Random(seed);
            var text = string.Concat(Enumerable.Range(0, random.Next(20)).Select(_ => Pieces[random.Next(Pieces.Length)]));
            // Read from an answer, a value is written from its UTF-8 bytes; made here, from its characters.
            var read = JsonNode.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { [text] = text }))!;
            var data = new JsonObject { ["read"] = read, ["made"] = text };

            var written = Text(ToolResult.Success((JsonObject)data.DeepClone()));

            var expected = data.ToJsonString(Relaxed);
            foreach (var pair in Pieces.Where(piece => piece.Length == 2 && char.IsSurrogatePair(piece, 0)))
            {
                expected = expected.Replace(string.Concat(pair.Select(half => $"\\u{(int)half:X4}")), pair, StringComparison.Ordinal);
            }

            written.ShouldBe(expected, $"seed {seed}");
            var parsed = JsonElement.Parse(written);
            parsed.GetProperty("made").GetString().ShouldBe(Whole(text), $"seed {seed}");
            parsed.GetProperty("read").EnumerateObject().Single().Value.GetString().ShouldBe(Whole(text), $"seed {seed}");
        }
    }

    [Theory]
    [InlineData("a" + Emoji + "\u00e9\u4e2d", "a" + Emoji + "\u00e9\u4e2d")]
    [InlineData("HIGH", """\uFFFD""")]
    [InlineData("LOW" + Emoji + "HIGH", """\uFFFD""" + Emoji + """\uFFFD""")]
    [InlineData("\"\\\n\0\u001f" + Emoji, """\"\\\n\u0000\u001F""" + Emoji)]
    [InlineData("""\uD83D\uDE00""", """\\uD83D\\uDE00""")]
    [InlineData("""\\uD83D""" + Emoji + """\uDE00""", """\\\\uD83D""" + Emoji + """\\uDE00""")]
    [InlineData("""\uD83DLOW\""" + Emoji, """\\uD83D\uFFFD\\""" + Emoji)]
    public void OnlyWhatMustBeEscaped_IsEscaped(string text, string written) =>
        Text(ToolResult.Success(new JsonObject { ["text"] = Halves(text) })).ShouldBe($$"""{"text":"{{written}}"}""");

    // Whatever stands around it, only a pair of two whole escapes is a character.
    [Theory]
    [InlineData("""\uD83D\uDE00""", Emoji)]
    [InlineData("""\ud83d\ude00""", Emoji)]
    [InlineData("""\\\uD83D\uDE00""", """\\""" + Emoji)]
    [InlineData("""\\uD83D\uDE00""", """\\uD83D\uDE00""")]
    [InlineData("""\uD83D\\uDE00""", """\uD83D\\uDE00""")]
    [InlineData("""\uDE00\uD83D""", """\uDE00\uD83D""")]
    [InlineData("""\uD83D\uD83D\uDE00\uDE00""", """\uD83D""" + Emoji + """\uDE00""")]
    [InlineData("""\uD83D\n\uDE00\u0041""", """\uD83D\n\uDE00\u0041""")]
    public void OnlyAnEscapedPair_BecomesACharacter(string json, string written) => ToolResult.WholePairs(json).ShouldBe(written);

    /// <summary>Puts half a pair where the text names one: an attribute is stored as UTF-8, which cannot hold it.</summary>
    private static string Halves(string text) =>
        text.Replace("HIGH", "\ud83d", StringComparison.Ordinal).Replace("LOW", "\ude00", StringComparison.Ordinal);

    /// <summary>The text as Unicode has it: half a pair is not a character, and U+FFFD takes its place.</summary>
    private static string Whole(string text) => string.Concat(text.EnumerateRunes());

    [Theory]
    [InlineData(Emoji)]
    [InlineData("a" + Emoji)]
    [InlineData("HIGH")]
    [InlineData("LOW\"HIGHx")]
    [InlineData("\u0001")]
    [InlineData("\"\\\n" + Emoji + "\u00e9HIGHx")]
    public void ATextAroundTheLimit_IsWhole_OrCutAfterAWholeCharacter_WithNoRoomLeft(string unit)
    {
        unit = Halves(unit);
        var length = Text(ToolResult.Success(new JsonObject { ["text"] = unit })).Length - """{"text":""}""".Length;
        var fits = (ToolResult.MaxCharacters - """{"text":""}""".Length) / length;
        for (var count = fits - 2; count <= fits + 2; count++)
        {
            for (var shift = 0; shift <= length; shift++)
            {
                var full = new string('s', shift) + string.Concat(Enumerable.Repeat(unit, count));
                var whole = shift + (count * length) + """{"text":""}""".Length <= ToolResult.MaxCharacters;

                var written = Text(ToolResult.Success(new JsonObject { ["text"] = full }, "text"));

                written.Length.ShouldBeLessThanOrEqualTo(ToolResult.MaxCharacters);
                var json = JsonElement.Parse(written);
                json.TryGetProperty("cut", out _).ShouldBe(!whole);
                var text = json.GetProperty("text").GetString()!;
                if (whole)
                {
                    text.ShouldBe(Whole(full));
                }
                else
                {
                    Whole(full).StartsWith(text, StringComparison.Ordinal).ShouldBeTrue();
                    text.EnumerateRunes().Count(rune => rune == Rune.ReplacementChar).ShouldBe(full[..text.Length].EnumerateRunes().Count(rune => rune == Rune.ReplacementChar));
                    written.Length.ShouldBeGreaterThan(ToolResult.MaxCharacters - 100);
                }
            }
        }
    }

    // A list and a map lose whole entries, whose length is counted as it is written too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Entries_AreDroppedOnlyUntilTheRestFits(bool list)
    {
        var text = string.Concat(Enumerable.Repeat(Emoji, 500));
        JsonNode entries = list
            ? new JsonArray([.. Enumerable.Range(0, 100).Select(i => new JsonObject { ["id"] = i, ["content"] = text })])
            : new JsonObject(Enumerable.Range(0, 100).Select(i => KeyValuePair.Create($"{i}", (JsonNode?)text)));

        var written = Text(ToolResult.Success(new JsonObject { ["entries"] = entries }, "entries"));

        written.Length.ShouldBeInRange(ToolResult.MaxCharacters - 1_200, ToolResult.MaxCharacters);
        JsonElement.Parse(written).GetProperty("omitted").GetProperty("entries").GetInt32().ShouldBeInRange(40, 45);
    }

    [Theory]
    [InlineData(Emoji, 12_500, true)]
    [InlineData("x", 25_000, true)]
    [InlineData("\u0001", 25_000, false)]
    public async Task ALongMessage_IsReadAsItIsStored_AndSaysWhenItIsShortened(string unit, int count, bool whole)
    {
        using var host = McpHost.Create();
        await host.SeedAll();
        var full = string.Concat(Enumerable.Repeat(unit, count));
        var stored = (await host.Rest(AuthHost.Key("admin")).CreateMessagesAsync("A", "s1", [new MessageCreate(full, "p1")]))[0];
        stored.Content.ShouldBe(full);
        await using var mcp = await host.Connect(AuthHost.Key("admin"));

        var result = await mcp.CallToolAsync("message_get",
            new Dictionary<string, object?> { ["workspace_id"] = "A", ["session_id"] = "s1", ["message_id"] = stored.Id });

        var json = result.StructuredContent!.Value;
        JsonElement.DeepEquals(json, JsonElement.Parse(Text(result))).ShouldBeTrue();
        var text = json.GetProperty("content").GetString()!;
        full.ShouldStartWith(text);
        (text.Length == full.Length).ShouldBe(whole);
        json.TryGetProperty("cut", out var cut).ShouldBe(!whole);
        if (!whole) cut.GetProperty("content").GetString().ShouldBe("chars");
        var description = host.Tools().Single(tool => tool.ProtocolTool.Name == "message_get").ProtocolTool.Description!;
        description.ShouldContain("A very long text can be shortened; cut then names content");
        description.ShouldNotContain("full");
    }
}
