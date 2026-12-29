using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Nachos.Mcp;

/// <summary>Turns a tool's JSON into a result, as structured content and as the same JSON in text for clients without it.</summary>
internal static class ToolResult
{
    /// <summary>The most characters of JSON one result holds.</summary>
    internal const int MaxCharacters = 60_000;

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
            // One share more than there are members, for everything else.
            var share = MaxCharacters / (trimmable.Length + 1);
            foreach (var name in trimmable)
            {
                var excess = Math.Min(Length(data) - MaxCharacters, Length(data[name]) - share);
                if (excess > 0)
                {
                    Trim(data, name, excess);
                }
            }

            text = data.ToJsonString(Json);
        }

        return new CallToolResult
        {
            IsError = isError,
            StructuredContent = JsonElement.Parse(text),
            Content = [new TextContentBlock { Text = text }],
        };
    }

    /// <summary>Shortens one member by at least <paramref name="excess"/> characters of JSON, or as far as it goes.</summary>
    private static void Trim(JsonObject owner, string name, int excess)
    {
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
                }

                if (excess > 0 && list.Count == 1)
                {
                    if (list[0] is JsonObject entry)
                    {
                        Trim(entry, "content", excess);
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
                }

                break;
            case JsonValue text:
                owner[name] = Cut(text, excess);
                break;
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
