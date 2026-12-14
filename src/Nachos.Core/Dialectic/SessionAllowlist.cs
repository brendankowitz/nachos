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
            canonical = StrictJsonData.ToCanonical(filters)!.AsObject();
        }
        catch (NachosValidationException error)
        {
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

    /// <summary>
    /// <c>session_id</c> and every allowlisted id, distinct: every session the request names, for the caller's access check.
    /// </summary>
    public static IReadOnlyList<string> NamedSessions(DialecticOptions options)
    {
        List<string> named = [];
        if (options.SessionId is not null)
        {
            named.Add(options.SessionId);
        }

        if (Parse(options.Filters) is { } allowlist)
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
        if (list.Count > MaxEntries)
        {
            throw Invalid(SessionLocation, $"At most {MaxEntries} sessions may be named.", "too_long");
        }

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
