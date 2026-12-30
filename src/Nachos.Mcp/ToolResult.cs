using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;

namespace Nachos.Mcp;

/// <summary>
/// Turns a tool's JSON into a result, as structured content and as the same JSON in text for clients without it. A result that
/// had to be shortened says so in <c>truncated</c>, names each shortened part and the reason in <c>cut</c>, and gives in
/// <c>omitted</c> how many entries each list or map lost.
/// </summary>
internal static partial class ToolResult
{
    /// <summary>The most characters of JSON one result holds.</summary>
    internal const int MaxCharacters = 60_000;

    /// <summary>The reason in <c>cut</c> for a part shortened to keep to <see cref="MaxCharacters"/>.</summary>
    private const string Characters = "chars";

    /// <summary>
    /// The most objects and arrays inside each other in one member. JSON readers commonly stop at 64 levels, the SDK's client
    /// among them, and the message around the member takes three: itself, its result and the structured content.
    /// </summary>
    internal const int MaxDepth = 61;

    /// <summary>The reason in <c>cut</c> for a part that is null because it nests deeper than <see cref="MaxDepth"/>.</summary>
    private const string Depth = "depth";

    // The result is JSON for a model, never markup, so text outside ASCII is not worth escaping (it would cost six times its length).
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A member that may be shortened. A list loses its last entries, or its first when it keeps its end.</summary>
    internal readonly record struct Part(string Name, bool KeepsEnd = false)
    {
        public static implicit operator Part(string name) => new(name);
    }

    /// <param name="data">The result.</param>
    /// <param name="trimmable">
    /// The members to shorten when the result is over <see cref="MaxCharacters"/>, the most expendable first. Each keeps an
    /// equal share, so that one huge member does not empty the others. Everything else must be small (ids and counts), so
    /// that shortening these always makes it fit.
    /// </param>
    public static CallToolResult Success(JsonObject data, params Part[] trimmable) => Create(data, trimmable, isError: false);

    public static CallToolResult Error(string code, string detail) =>
        Create(new JsonObject { ["code"] = code, ["detail"] = detail }, ["detail"], isError: true);

    private static CallToolResult Create(JsonObject data, Part[] trimmable, bool isError)
    {
        JsonObject cut = [], omitted = [];
        // First, because a part nested too deeply cannot be written at all.
        foreach (var (name, _) in trimmable)
        {
            if (NestsDeeper(data[name], MaxDepth))
            {
                data[name] = null;
                cut[name] = Depth;
            }
        }

        var text = Write(data);
        if (cut.Count > 0 || text.Length > MaxCharacters)
        {
            data["truncated"] = true;
            // At their longest for now, so that shortening leaves room for them.
            data["cut"] = new JsonObject(trimmable.Select(part => KeyValuePair.Create(part.Name, (JsonNode?)Characters)));
            data["omitted"] = new JsonObject(trimmable.Select(part => KeyValuePair.Create(part.Name, (JsonNode?)int.MaxValue)));
            // One share more than there are members, for everything else.
            var share = MaxCharacters / (trimmable.Length + 1);
            foreach (var (name, keepsEnd) in trimmable)
            {
                var excess = Math.Min(Length(data) - MaxCharacters, Length(data[name]) - share);
                if (excess <= 0)
                {
                    continue;
                }

                cut[name] = Characters;
                if (Trim(data, name, excess, keepsEnd) is > 0 and var dropped)
                {
                    omitted[name] = dropped;
                }
            }

            Report("cut", cut);
            Report("omitted", omitted);
            text = Write(data);
        }

        return new CallToolResult
        {
            IsError = isError,
            StructuredContent = JsonElement.Parse(text),
            Content = [new TextContentBlock { Text = text }],
        };

        void Report(string member, JsonObject parts)
        {
            if (parts.Count > 0)
            {
                data[member] = parts;
            }
            else
            {
                data.Remove(member);
            }
        }
    }

    private static bool NestsDeeper(JsonNode? node, int levels) => node switch
    {
        JsonObject map => levels == 0 || map.Any(entry => NestsDeeper(entry.Value, levels - 1)),
        JsonArray list => levels == 0 || list.Any(entry => NestsDeeper(entry, levels - 1)),
        _ => false,
    };

    /// <summary>Shortens one member by at least <paramref name="excess"/> characters of JSON, or as far as it goes.</summary>
    /// <returns>How many entries were dropped from the member.</returns>
    private static int Trim(JsonObject owner, string name, int excess, bool keepsEnd = false)
    {
        var dropped = 0;
        switch (owner[name])
        {
            case JsonArray list:
                while (excess > 0 && list.Count > 1)
                {
                    var index = keepsEnd ? 0 : list.Count - 1;
                    excess -= Length(list[index]) + 1;
                    list.RemoveAt(index);
                    dropped++;
                }

                if (excess > 0 && list.Count == 1)
                {
                    if (list[0] is JsonObject entry)
                    {
                        if (entry["content"] is JsonValue content && Length(content) - 2 >= excess)
                        {
                            Trim(entry, "content", excess);
                        }
                        else
                        {
                            // Its length is not in its text, and cutting an id would make another id of it.
                            list.RemoveAt(0);
                            dropped++;
                        }
                    }
                    else
                    {
                        list[0] = Cut(list[0]!, excess);
                    }
                }

                break;
            // By our own member name: the keys of the other objects are session ids, and those can be anything.
            case JsonObject summary when name == "summary":
                Trim(summary, "content", excess);
                break;
            case JsonObject map:
                while (excess > 0 && map.Count > 0)
                {
                    var (key, value) = map.GetAt(map.Count - 1);
                    excess -= Length(JsonValue.Create(key)) + Length(value) + 2;
                    map.RemoveAt(map.Count - 1);
                    dropped++;
                }

                break;
            case JsonValue text:
                owner[name] = Cut(text, excess);
                break;
        }

        return dropped;
    }

    /// <summary>The longest start of <paramref name="value"/> that is at least <paramref name="excess"/> characters shorter as JSON.</summary>
    private static string Cut(JsonNode value, int excess)
    {
        var text = value.GetValue<string>();
        var room = Length(value) - 2 - excess;
        Span<char> encoded = stackalloc char[12];
        var kept = 0;
        // A rune at a time, so a surrogate pair is kept or dropped whole.
        foreach (var rune in text.EnumerateRunes())
        {
            // As Write has it: a whole pair is written as it is.
            var written = rune.Utf16SequenceLength;
            if (rune.IsBmp)
            {
                Json.Encoder!.Encode(text.AsSpan(kept, 1), encoded, out _, out written);
            }

            if (written > room)
            {
                break;
            }

            room -= written;
            kept += rune.Utf16SequenceLength;
        }

        return text[..kept];
    }

    private static int Length(JsonNode? node) => node is null ? "null".Length : Write(node).Length;

    /// <summary>The JSON of a result, on whose length every limit here is counted.</summary>
    private static string Write(JsonNode node) => WholePairs(node.ToJsonString(Json));

    /// <summary>
    /// Writes each escaped surrogate pair as the character it is. The framework escapes every character outside the BMP, such
    /// as an emoji, which makes it six times as long, and JSON does not need that.
    /// </summary>
    internal static string WholePairs(string json) => Escape().Replace(json, escape => escape.Groups["high"] is { Success: true } high
        ? new string([Half(high), Half(escape.Groups["low"])])
        : escape.Value);

    private static char Half(Group digits) => (char)ushort.Parse(digits.ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    // Any other escape is matched too, so that the second backslash of an escaped one is not taken for the start of the next.
    [GeneratedRegex(@"\\(u(?<high>D[89AB][0-9A-F]{2})\\u(?<low>D[C-F][0-9A-F]{2})|.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Escape();
}
