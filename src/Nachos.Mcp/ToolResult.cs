using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Nachos.Mcp;

/// <summary>
/// Turns a tool's JSON into a result, as structured content and as the same JSON in text for clients without it. A result that
/// had to be shortened says so in <c>truncated</c>, and names each part that lost something: <c>cut</c> has the parts whose
/// text ends early, <c>omitted</c> the number of entries dropped from a list or map. A part can be in both.
/// </summary>
internal static class ToolResult
{
    /// <summary>The most characters of JSON one result holds.</summary>
    internal const int MaxCharacters = 60_000;

    /// <summary>What a part in <c>cut</c> lost: characters at its end.</summary>
    private const string Characters = "chars";

    // The result is JSON for a model, never markup, so text outside ASCII is not worth escaping (it would cost six times its length).
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="data">The result.</param>
    /// <param name="trimmable">
    /// The members to shorten when the result is over <see cref="MaxCharacters"/>, the most expendable first. Each keeps an
    /// equal share, so that one huge member does not empty the others. Everything else must be small (ids and counts), so
    /// that shortening these always makes it fit.
    /// </param>
    public static CallToolResult Success(JsonObject data, params string[] trimmable) => Create(data, trimmable, isError: false);

    public static CallToolResult Error(string code, string detail) =>
        Create(new JsonObject { ["code"] = code, ["detail"] = detail }, ["detail"], isError: true);

    private static CallToolResult Create(JsonObject data, string[] trimmable, bool isError)
    {
        var text = data.ToJsonString(Json);
        if (text.Length > MaxCharacters)
        {
            data["truncated"] = true;
            // At their longest for now, so that shortening leaves room for them.
            data["cut"] = new JsonObject(trimmable.Select(name => KeyValuePair.Create(name, (JsonNode?)Characters)));
            data["omitted"] = new JsonObject(trimmable.Select(name => KeyValuePair.Create(name, (JsonNode?)int.MaxValue)));
            JsonObject cut = [], omitted = [];
            // One share more than there are members, for everything else.
            var share = MaxCharacters / (trimmable.Length + 1);
            foreach (var name in trimmable)
            {
                var excess = Math.Min(Length(data) - MaxCharacters, Length(data[name]) - share);
                if (excess <= 0)
                {
                    continue;
                }

                var (dropped, textCut) = Trim(data, name, excess);
                if (dropped > 0)
                {
                    omitted[name] = dropped;
                }

                if (textCut)
                {
                    cut[name] = Characters;
                }
            }

            Report("cut", cut);
            Report("omitted", omitted);
            text = data.ToJsonString(Json);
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

    /// <summary>Shortens one member by at least <paramref name="excess"/> characters of JSON, or as far as it goes.</summary>
    /// <returns>How many entries were dropped, and whether text was cut, in the member or in what is left of it.</returns>
    private static (int Dropped, bool TextCut) Trim(JsonObject owner, string name, int excess)
    {
        var dropped = 0;
        switch (owner[name])
        {
            case JsonArray list:
                // Messages are oldest first and the newest matter most; any other list keeps its start.
                var fromStart = name == "messages";
                while (excess > 0 && list.Count > 1)
                {
                    var index = fromStart ? 0 : list.Count - 1;
                    excess -= Length(list[index]) + 1;
                    list.RemoveAt(index);
                    dropped++;
                }

                if (excess <= 0 || list.Count == 0)
                {
                    return (dropped, false);
                }

                if (list[0] is JsonObject entry)
                {
                    return (dropped, Trim(entry, "content", excess).TextCut);
                }

                list[0] = Cut(list[0]!, excess);
                return (dropped, true);
            // By our own member name: the keys of the other objects are session ids, and those can be anything.
            case JsonObject summary when name == "summary":
                return Trim(summary, "content", excess);
            case JsonObject map:
                while (excess > 0 && map.Count > 0)
                {
                    var (key, value) = map.GetAt(map.Count - 1);
                    excess -= Length(JsonValue.Create(key)) + Length(value) + 2;
                    map.RemoveAt(map.Count - 1);
                    dropped++;
                }

                return (dropped, false);
            case JsonValue text:
                owner[name] = Cut(text, excess);
                return (0, true);
            default:
                return (0, false);
        }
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
            Json.Encoder!.Encode(text.AsSpan(kept, rune.Utf16SequenceLength), encoded, out _, out var written);
            if (written > room)
            {
                break;
            }

            room -= written;
            kept += rune.Utf16SequenceLength;
        }

        return text[..kept];
    }

    private static int Length(JsonNode? node) => node?.ToJsonString(Json).Length ?? "null".Length;
}
