using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Nachos.Mcp;

/// <summary>
/// Turns a tool's JSON into a result, as structured content and as the same JSON in text for clients without it. A result that
/// had to be shortened says so in <c>truncated</c>, names each shortened part and the reason in <c>cut</c>, and gives in
/// <c>omitted</c> how many entries each list or map lost.
/// </summary>
internal static class ToolResult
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
    /// equal share, so that one huge member does not empty the others. Everything else should be small (ids and counts), so
    /// that shortening these makes it fit.
    /// </param>
    /// <exception cref="HttpRequestException">
    /// The result is too long all the same. It is the failure of an answer that is too large, which <see cref="ToolErrors"/> maps.
    /// </exception>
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

        if (cut.Count > 0 || Length(data) > MaxCharacters)
        {
            data["truncated"] = true;
            // At their longest for now, so that shortening leaves room for them.
            data["cut"] = new JsonObject(trimmable.Select(part => KeyValuePair.Create(part.Name, (JsonNode?)Characters)));
            data["omitted"] = new JsonObject(trimmable.Select(part => KeyValuePair.Create(part.Name, (JsonNode?)int.MaxValue)));
            // One share more than there are members, for everything else.
            var share = MaxCharacters / (trimmable.Length + 1);
            var length = Length(data);
            foreach (var (name, keepsEnd) in trimmable)
            {
                var before = Length(data[name]);
                var excess = Math.Min(length - MaxCharacters, before - share);
                if (excess <= 0)
                {
                    continue;
                }

                cut[name] = Characters;
                if (Trim(data, name, excess, keepsEnd) is > 0 and var dropped)
                {
                    omitted[name] = dropped;
                }

                length += Length(data[name]) - before;
            }

            Report("cut", cut);
            Report("omitted", omitted);
        }

        // What may not be shortened comes from the server too, which can send ids of any length.
        if (Length(data) > MaxCharacters)
        {
            throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "The result is too large.");
        }

        // Only now, so that what was left out is never written.
        var text = WholePairs(data.ToJsonString(Json));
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
            // As WholePairs has it: a pair is written as it is.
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

    /// <summary>
    /// The number of characters <see cref="Create"/> writes for a node. It is counted and not taken from the text, because a part
    /// can be many times longer than the result it is shortened for.
    /// </summary>
    private static int Length(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null".Length;
            case JsonObject map:
                // The braces, and a colon and a comma for each member but the last comma.
                var members = map.Count == 0 ? 2 : 1;
                foreach (var (name, value) in map)
                {
                    members += Length(name) + Length(value) + 2;
                }

                return members;
            case JsonArray list:
                var entries = list.Count == 0 ? 2 : 1;
                foreach (var entry in list)
                {
                    entries += Length(entry) + 1;
                }

                return entries;
            case JsonValue value when value.TryGetValue<string>(out var text):
                return Length(text);
            default:
                return node.ToJsonString(Json).Length;
        }
    }

    /// <summary>The same for a text, with its quotation marks.</summary>
    private static int Length(string text)
    {
        Span<char> encoded = stackalloc char[512];
        var length = 2;
        for (var rest = text.AsSpan(); !rest.IsEmpty;)
        {
            Json.Encoder!.Encode(rest, encoded, out var read, out var written);
            length += written;
            rest = rest[read..];
        }

        // WholePairs makes two characters of the twelve of an escaped pair.
        for (var at = 0; at < text.Length - 1; at++)
        {
            var next = text.AsSpan(at, text.Length - 1 - at).IndexOfAnyInRange('\uD800', '\uDBFF');
            if (next < 0)
            {
                break;
            }

            at += next;
            if (char.IsLowSurrogate(text[at + 1]))
            {
                length -= 10;
                at++;
            }
        }

        return length;
    }

    /// <summary>
    /// Writes each escaped surrogate pair as the character it is. The framework escapes every character outside the BMP, such
    /// as an emoji, which makes it six times as long, and JSON does not need that.
    /// </summary>
    internal static string WholePairs(string json)
    {
        var text = new StringBuilder(json.Length);
        var rest = json.AsSpan();
        while (rest.IndexOf('\\') is >= 0 and var escape)
        {
            text.Append(rest[..escape]);
            rest = rest[escape..];
            if (Half(rest) is { } high && char.IsHighSurrogate(high) && Half(rest[6..]) is { } low && char.IsLowSurrogate(low))
            {
                text.Append(high).Append(low);
                rest = rest[12..];
            }
            else
            {
                // With the character after it, so that the second backslash of an escaped one is not taken for the start of the next.
                text.Append(rest[..2]);
                rest = rest[2..];
            }
        }

        return text.Append(rest).ToString();

        static char? Half(ReadOnlySpan<char> escape) =>
            escape.Length >= 6 && escape is ['\\', 'u', ..] && ushort.TryParse(escape[2..6], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var half)
                ? (char)half
                : null;
    }
}
