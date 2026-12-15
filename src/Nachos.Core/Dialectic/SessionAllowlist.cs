using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Json;
using Nachos.Core.Validation;

namespace Nachos.Core.Dialectic;

/// <summary>
/// The chat <c>filters</c> object: a fail-closed session allowlist whose only key is <c>session_id</c>, holding a
/// string, a list of strings, or <c>{"in": [strings]}</c>.
/// </summary>
public static class SessionAllowlist
{
    /// <summary>Most entries one request may submit, counted before duplicates collapse.</summary>
    public const int MaxEntries = 100;

    private static readonly object[] FiltersLocation = ["body", "filters"];
    private static readonly object[] SessionLocation = ["body", "filters", "session_id"];

    internal static void CheckRaw(JsonElement filters)
    {
        CheckSize(JsonMarshal.GetRawUtf8Value(filters).Length);
        try
        {
            if (filters.ValueKind == JsonValueKind.Object && filters.TryGetProperty("session_id", out var sessions))
            {
                CheckRawEntries(sessions);
            }
        }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException)
        {
            // JsonElement's property lookup can decode malformed escaped names before the binder's name walk.
            throw Invalid(FiltersLocation, "Invalid JSON property name.", "json_invalid", error);
        }
    }

    /// <summary>The distinct allowlisted session names in first-seen order; null when no allowlist is requested.</summary>
    /// <exception cref="RequestValidationException">The filters are not a valid allowlist; the location names the offender.</exception>
    public static IReadOnlyList<string>? Parse(JsonObject? filters)
    {
        if (filters is null)
        {
            return null;
        }

        // Walk a canonical copy: enumerating a JSON-backed object that repeats a name throws the framework's ArgumentException.
        JsonObject canonical;
        try
        {
            CheckSize(ChatJsonSize.Measure(filters));
            CheckEntries(filters);
            canonical = StrictJsonData.ToCanonical(filters)!.AsObject();
        }
        catch (NachosValidationException error)
        {
            throw Invalid(FiltersLocation, "filters must be valid JSON data without repeated names.", "value_error", error);
        }
        catch (Exception error) when (error is (ArgumentException or InvalidOperationException) and not ObjectDisposedException)
        {
            // Inspecting a lazy JsonObject can decode invalid property names before strict canonicalization.
            throw Invalid(FiltersLocation, "filters must be valid JSON data without repeated names.", "value_error", error);
        }

        JsonNode? sessions = null;
        var named = false;
        foreach (var (key, value) in canonical)
        {
            if (key != "session_id")
            {
                throw Invalid([.. FiltersLocation, key], "Only session_id is supported in filters.", "extra_forbidden");
            }

            sessions = value;
            named = true;
        }

        return named ? Distinct(ReadSessions(sessions)) : null;
    }

    private static void CheckEntries(JsonObject filters)
    {
        foreach (var (key, value) in filters)
        {
            if (key != "session_id") continue;
            if (value is JsonObject wrapper)
            {
                foreach (var (name, members) in wrapper)
                {
                    if (name == "in") CheckEntries(members);
                }
            }
            else
            {
                CheckEntries(value);
            }
            return;
        }
    }

    private static void CheckEntries(JsonNode? value)
    {
        if (value is JsonArray array) CheckCount(array.Count);
        if (value is JsonValue scalar && scalar.TryGetValue<JsonElement>(out var element)) CheckRawEntries(element);
    }

    private static void CheckRawEntries(JsonElement sessions)
    {
        if (sessions.ValueKind == JsonValueKind.Object && sessions.TryGetProperty("in", out var members))
        {
            sessions = members;
        }
        if (sessions.ValueKind == JsonValueKind.Array) CheckCount(sessions.GetArrayLength());
    }

    private static void CheckCount(int count)
    {
        if (count > MaxEntries)
        {
            throw Invalid(SessionLocation, $"At most {MaxEntries} sessions may be named.", "too_long");
        }
    }

    private static void CheckSize(int bytes)
    {
        if (bytes > ChatJsonSize.MaxMemberBytes)
        {
            throw Invalid(FiltersLocation, $"filters must not exceed {ChatJsonSize.MaxMemberBytes} UTF-8 bytes.", "too_long");
        }
    }

    /// <summary>
    /// <c>session_id</c> and every allowlisted id, distinct: every session the request names, for the caller's access check.
    /// </summary>
    public static IReadOnlyList<string> NamedSessions(DialecticOptions options) =>
        NamedSessions(options.SessionId, Parse(options.Filters));

    internal static IReadOnlyList<string> NamedSessions(string? sessionId, IReadOnlyList<string>? allowlist)
    {
        List<string> named = [];
        if (sessionId is not null)
        {
            named.Add(sessionId);
        }

        if (allowlist is not null)
        {
            named.AddRange(allowlist);
        }

        return Distinct(named);
    }

    private static List<string> ReadSessions(JsonNode? value)
    {
        switch (value)
        {
            case JsonArray list:
                return ReadIds(list, SessionLocation);
            case JsonObject wrapper:
                foreach (var (key, _) in wrapper)
                {
                    if (key != "in")
                    {
                        throw Invalid([.. SessionLocation, key], "Only in is supported beside session_id.", "extra_forbidden");
                    }
                }

                if (wrapper["in"] is JsonArray members)
                {
                    return ReadIds(members, [.. SessionLocation, "in"]);
                }

                throw Invalid(wrapper.ContainsKey("in") ? [.. SessionLocation, "in"] : SessionLocation,
                    "in must be a list of session ids.", "list_type");
            default:
                return [ReadId(value, SessionLocation)];
        }
    }

    private static List<string> ReadIds(JsonArray list, object[] location)
    {
        CheckCount(list.Count);

        List<string> ids = new(list.Count);
        for (var index = 0; index < list.Count; index++)
        {
            ids.Add(ReadId(list[index], [.. location, index]));
        }

        return ids;
    }

    private static string ReadId(JsonNode? node, object[] location)
    {
        if (node is not JsonValue value || !value.TryGetValue(out string? id))
        {
            throw Invalid(location, "Input should be a valid string or a list of strings.", "string_type");
        }

        try
        {
            IdValidator.Validate(id, "session_id");
        }
        catch (NachosValidationException error)
        {
            throw Invalid(location, error.Detail, "string_pattern_mismatch", error);
        }

        return id;
    }

    private static string[] Distinct(IEnumerable<string> ids) => [.. ids.Distinct(StringComparer.Ordinal)];

    private static RequestValidationException Invalid(IReadOnlyList<object> location, string message, string type,
        Exception? inner = null) => new([new ValidationError(location, message, type)], inner);
}
