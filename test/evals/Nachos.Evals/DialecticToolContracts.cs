using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Dialectic.Tools;

namespace Nachos.Evals;

/// <summary>
/// The argument contract of every dialectic tool, so a corpus cannot script a call that the real loop would answer with
/// an error instead of running. It applies each tool's own declared parameter schema
/// (<see cref="IDialecticTool.ParametersSchema"/>) plus the rules no schema states: the time window that
/// <c>get_messages_by_date_range</c> and <c>search_messages_temporal</c> read, and the loop not offering
/// <c>get_reasoning_chain</c> under a session allowlist (<see cref="DialecticToolset.For"/>).
/// </summary>
/// <remarks>
/// Core's argument readers (<c>ToolArguments</c>, <c>GetMessagesByDateRangeTool.ReadWindow</c>) are internal, so the
/// public declared schema is the contract checked, with Core's reading of an <c>integer</c> ported exactly
/// (<see cref="TryReadIntegral"/>); the window is read with the same <see cref="FilterParser"/> call the tools make. The
/// schema is applied as written, so a null optional argument, which a tool reads as absent, is rejected. A schema keyword
/// this class does not check throws, so a change to a tool's contract cannot pass unchecked.
/// </remarks>
internal static class DialecticToolContracts
{
    private const string InstantProblem = "must be an ISO 8601 date or date-time, such as 2026-01-31 or 2026-01-31T09:30:00Z.";

    private static readonly string[] WindowTools = [DialecticToolNames.GetMessagesByDateRange, DialecticToolNames.SearchMessagesTemporal];

    private static readonly Dictionary<string, JsonElement> Schemas = DeclaredSchemas();

    /// <summary>
    /// The schemas the registered tools declare, read from the tools an offline in-memory Nachos host resolves, as the
    /// runner hosts them; nothing is invoked and the host is disposed once they are read.
    /// </summary>
    private static Dictionary<string, JsonElement> DeclaredSchemas()
    {
        var services = new ServiceCollection();
        services.AddNachos(nachos => nachos.UseInMemory());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetServices<IDialecticTool>()
            .ToDictionary(tool => tool.Name, tool => tool.ParametersSchema.Clone(), StringComparer.Ordinal);
    }

    /// <summary>The tools whose contract is known.</summary>
    public static IReadOnlyCollection<string> Names => Schemas.Keys;

    /// <summary>Why the dialectic loop would not run this call; empty when it would.</summary>
    /// <param name="sessionScoped">Whether the question has a <c>session_id</c>, which the request reads as a session allowlist.</param>
    /// <exception cref="InvalidOperationException">The tool's schema uses a keyword this class does not check.</exception>
    public static IReadOnlyList<string> Problems(string tool, JsonObject arguments, bool sessionScoped)
    {
        if (!Schemas.TryGetValue(tool, out var schema))
        {
            return ["no dialectic tool has this name."];
        }

        if (sessionScoped && tool == DialecticToolNames.GetReasoningChain)
        {
            return [$"{tool} is not offered to a question with a session_id."];
        }

        var problems = SchemaProblems(schema, arguments);
        if (problems.Count == 0 && WindowTools.Contains(tool))
        {
            problems.AddRange(WindowProblems(arguments));
        }

        return problems;
    }

    private static List<string> SchemaProblems(JsonElement schema, JsonObject arguments)
    {
        RequireKnownKeywords(schema, "type", "properties", "required", "additionalProperties");
        if (schema.GetProperty("type").GetString() != "object"
            || !schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind != JsonValueKind.False)
        {
            throw Unchecked("a schema other than a closed object");
        }

        var properties = schema.GetProperty("properties");
        var required = schema.TryGetProperty("required", out var names)
            ? names.EnumerateArray().Select(name => name.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];
        var problems = new List<string>();
        foreach (var (name, _) in arguments)
        {
            if (!properties.TryGetProperty(name, out _))
            {
                problems.Add($"unknown argument '{name}'.");
            }
        }

        foreach (var property in properties.EnumerateObject())
        {
            if (!arguments.TryGetPropertyValue(property.Name, out var value))
            {
                if (required.Contains(property.Name))
                {
                    problems.Add($"{property.Name} is required.");
                }
            }
            else if (!Matches(property.Value, value))
            {
                problems.Add($"{property.Name} must be {Describe(property.Value)}.");
            }
        }

        return problems;
    }

    private static bool Matches(JsonElement schema, JsonNode? value)
    {
        RequireKnownKeywords(schema, "type", "description", "default", "minLength", "maxLength", "minimum", "maximum");
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        return schema.GetProperty("type").GetString() switch
        {
            "string" => kind == JsonValueKind.String
                && Within(schema, "minLength", "maxLength", value!.GetValue<string>().EnumerateRunes().Count()),
            // An integer is any integral JSON number however it is spelled (3, 3.0, 30e-1), read from its exact text as Core
            // reads one, so a fraction past decimal's precision is never rounded away.
            "integer" => kind == JsonValueKind.Number
                && TryReadIntegral(value!.ToJsonString(), out var number)
                && Within(schema, "minimum", "maximum", number),
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            var type => throw Unchecked($"type '{type}'"),
        };
    }

    /// <summary>
    /// Reads JSON number text whose value is an integer of at most 18 digits: Core's <c>ToolArguments.TryReadIntegral</c>,
    /// which is internal, ported unchanged so the corpus checker and the tools agree on every spelling.
    /// </summary>
    private static bool TryReadIntegral(string number, out long value)
    {
        value = 0;
        var negative = number.StartsWith('-');
        var unsigned = negative ? number[1..] : number;
        var e = unsigned.IndexOfAny(['e', 'E']);
        var exponent = 0;
        if (e >= 0 && !int.TryParse(unsigned.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return false;
        }

        var mantissa = e >= 0 ? unsigned[..e] : unsigned;
        var point = mantissa.IndexOf('.', StringComparison.Ordinal);
        var whole = point >= 0 ? mantissa[..point] : mantissa;
        var digits = whole + (point >= 0 ? mantissa[(point + 1)..] : "");
        // How many of the digits come before the decimal point once the exponent is applied.
        var integerDigits = (long)whole.Length + exponent;
        var significant = digits.TrimStart('0');
        integerDigits -= digits.Length - significant.Length;
        significant = significant.TrimEnd('0');
        if (significant.Length == 0)
        {
            return true;
        }

        if (significant.Length > integerDigits || integerDigits > 18)
        {
            return false;
        }

        value = long.Parse(significant, CultureInfo.InvariantCulture);
        for (var i = significant.Length; i < integerDigits; i++)
        {
            value *= 10;
        }

        value = negative ? -value : value;
        return true;
    }

    private static string Describe(JsonElement schema) => schema.GetProperty("type").GetString() switch
    {
        "string" => "a string" + Range(schema, "minLength", "maxLength", "of", " characters"),
        "integer" => "an integer" + Range(schema, "minimum", "maximum", "from", ""),
        _ => "true or false",
    };

    private static string Range(JsonElement schema, string minKeyword, string maxKeyword, string preposition, string unit) =>
        (Bound(schema, minKeyword), Bound(schema, maxKeyword)) switch
        {
            (null, null) => "",
            ({ } min, null) => $" of at least {min}{unit}",
            (null, { } max) => $" of at most {max}{unit}",
            ({ } min, { } max) => $" {preposition} {min} to {max}{unit}",
        };

    private static bool Within(JsonElement schema, string minKeyword, string maxKeyword, decimal value) =>
        !(Bound(schema, minKeyword) is { } min && value < min) && !(Bound(schema, maxKeyword) is { } max && value > max);

    private static decimal? Bound(JsonElement schema, string keyword) =>
        schema.TryGetProperty(keyword, out var bound) ? bound.GetDecimal() : null;

    /// <summary>The window rule the two time-window tools apply: at least one end, each an instant, after before before.</summary>
    private static List<string> WindowProblems(JsonObject arguments)
    {
        if (arguments["after"] is null && arguments["before"] is null)
        {
            return ["give after, before or both."];
        }

        var problems = new List<string>();
        var after = Instant(problems, arguments, "after");
        var before = Instant(problems, arguments, "before");
        if (after >= before)
        {
            problems.Add("after must be earlier than before.");
        }

        return problems;
    }

    private static DateTimeOffset? Instant(List<string> problems, JsonObject arguments, string name)
    {
        if (arguments[name] is not { } node)
        {
            return null;
        }

        try
        {
            // The call the tools make, so a window end is read exactly as a created_at filter reads it.
            if (FilterParser.Parse(new JsonObject { ["created_at"] = node.GetValue<string>() }, ResourceKind.Message)
                is FilterNode.Field { Value: { } instant })
            {
                return instant.GetValue<DateTimeOffset>();
            }
        }
        catch (NachosValidationException)
        {
        }

        problems.Add($"{name} {InstantProblem}");
        return null;
    }

    private static void RequireKnownKeywords(JsonElement schema, params ReadOnlySpan<string> known)
    {
        foreach (var keyword in schema.EnumerateObject())
        {
            if (!known.Contains(keyword.Name))
            {
                throw Unchecked($"the keyword '{keyword.Name}'");
            }
        }
    }

    private static InvalidOperationException Unchecked(string what) =>
        new($"A dialectic tool's parameter schema uses {what}, which {nameof(DialecticToolContracts)} does not check.");
}
