using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nachos.Core.Dialectic.StructuredOutput;

/// <summary>Where and why a value broke a <see cref="SchemaNode"/>; <paramref name="Path"/> is a suffix such as <c>.a[0].b</c>.</summary>
internal sealed record Violation(string Path, string Message)
{
    private const int MaxSegment = 40;

    /// <summary>
    /// The value may conform, but normalization passed the size or work limit. Unions report it
    /// rather than trying another alternative, because the one tried first might be the match.
    /// </summary>
    public bool TooLarge { get; init; }

    public bool UnsupportedNumber { get; init; }

    public bool Fatal => TooLarge || UnsupportedNumber;

    public static Violation Mismatch { get; } = new("", "");

    public static string Shorten(string text, int limit)
    {
        if (text.Length <= limit)
        {
            return text;
        }

        var end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + "...";
    }

    public Violation Under(string segment) => this with { Path = segment + Path };

    public static string Property(string name)
    {
        var shown = Shorten(name, MaxSegment);
        return shown.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? "." + shown
            : "[" + JsonSerializer.Serialize(shown) + "]";
    }

    public static string Index(int index) => "[" + index.ToString(CultureInfo.InvariantCulture) + "]";

    public string Reason => Shorten("$" + Path + ": " + Message, 300);
}

internal sealed class WorkLimitException : Exception
{
    public WorkLimitException() : base("structured output work limit exceeded")
    {
    }
}

/// <summary>
/// One non-refundable ledger per operation. The 8 MiB ceiling counts only serialized normalization copies
/// and inserted defaults. The separate weighted allowance charges 16 units per visit, linear text/number
/// work and 128 per cloned non-null node for JsonNode, backing storage and collection slots.
/// Chat admission caps source bytes separately, budgets inlining and rendering at 16,777,216 units and
/// scopes each default check to a smaller allowance on that same ledger.
/// At 384 units per allowed output byte, a two-byte array entry gets 768 units. The highest observed
/// marginal cost in the compact single-branch fixtures is about 520 units per entry (parse a default,
/// compare, copy, recheck and render), projecting to about 272 million units at 1 MiB. This estimate
/// is not a worst-case guarantee: nesting, repeated copies and alternatives can cost more.
/// </summary>
internal sealed class NormalizationWork(JsonSerializerOptions? options = null, long allowance = 384L * SchemaNode.MaxSerializedBytes)
{
    private const int MaxBytes = 8 * 1024 * 1024;

    // Cache only schema defaults: retaining trial inputs here would keep discarded trees alive.
    private Dictionary<(string Name, JsonNode? Value), long>? _memberSizes;
    private long _remaining = MaxBytes;
    private long _minimumRemaining;

    public JsonSerializerOptions? Options { get; } = options;

    public long Remaining { get; private set; } = allowance;

    public void Spend(long units)
    {
        if (units > Remaining - _minimumRemaining)
        {
            Remaining = _minimumRemaining;
            throw new WorkLimitException();
        }

        Remaining -= units;
    }

    // Narrow the weighted allowance without resetting the shared copy-byte ledger or refunding work.
    public T WithAllowance<T>(long units, Func<T> operation)
    {
        var previousMinimum = _minimumRemaining;
        _minimumRemaining = Math.Max(previousMinimum, Remaining - units);
        try
        {
            return operation();
        }
        finally
        {
            _minimumRemaining = previousMinimum;
        }
    }

    public void Visit(string? text = null) => Spend(16L + (text?.Length ?? 0));

    // Preflight framework operations, which otherwise do an entire traversal before the caller can charge it.
    public void ChargeTree(JsonNode? value, bool cloning = false)
    {
        Spend(cloning && value is not null ? 128 : 16);
        switch (value)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    Visit(name);
                    ChargeTree(child, cloning);
                }

                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    ChargeTree(child, cloning);
                }

                break;
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                Spend(scalar.GetValue<string>().Length);
                break;
            case JsonValue scalar when scalar.TryGetValue<JsonElement>(out var element):
                Spend(JsonMarshal.GetRawUtf8Value(element).Length);
                break;
        }
    }

    public static Violation Overflow(string path = "") =>
        new(path, $"cumulative normalization copies and default insertions exceed {MaxBytes} bytes") { TooLarge = true };

    public string Serialize(JsonNode? value)
    {
        ChargeTree(value);
        var text = value?.ToJsonString(Options) ?? "null";
        Spend(text.Length);
        return text;
    }

    public long SizeOf(JsonNode? value) => Encoding.UTF8.GetByteCount(Serialize(value));

    public JsonNode? Clone(JsonNode? value)
    {
        ChargeTree(value, cloning: true);
        return value?.DeepClone();
    }

    public T? Copy<T>(T input) where T : JsonNode =>
        TryCharge(SizeOf(input)) ? (T)Clone(input)! : null;

    // The quoted name, colon and immutable default, without the target-dependent separating comma.
    public long MemberSize(string name, JsonNode? value)
    {
        Visit(name);
        _memberSizes ??= [];
        if (!_memberSizes.TryGetValue((name, value), out var bytes))
        {
            bytes = JsonEncodedText.Encode(name, Options?.Encoder).EncodedUtf8Bytes.Length + 3L + SizeOf(value);
            _memberSizes.Add((name, value), bytes);
        }

        return bytes;
    }

    public bool TryCharge(long bytes)
    {
        if (bytes > _remaining)
        {
            return false;
        }

        _remaining -= bytes;
        return true;
    }
}

/// <summary>
/// The retained UTF-8 size of a value being normalized. Each default is
/// charged before it is copied in, so filling in defaults stops before it builds more than the limit.
/// <see cref="Used"/> starts at what the caller charged for the input (nothing, when only the additions are bounded).
/// </summary>
/// <remarks>
/// A union tries its alternatives inside a trial (<see cref="BeginTrial"/> to <see cref="EndTrial"/>), rewinding what a
/// failed alternative filled in. While any trial is open the work in progress may run to the limit past what was kept
/// when the outermost trial began, so an alternative that fails is not refused for growth an output will never hold;
/// the caller then charges what the union kept, against the real limit once no trial is open. Only actual copies and
/// insertions charge <see cref="NormalizationWork"/>, not these transfers. One budget per normalization; not thread-safe.
/// </remarks>
internal sealed class NormalizationBudget(long limit, NormalizationWork work, string? sizeError = null)
{
    private long _floor;
    private int _trials;

    public long Used { get; private set; }

    public NormalizationWork Work { get; } = work;

    public bool TryCharge(long bytes)
    {
        if (Used + bytes - _floor > limit)
        {
            return false;
        }

        Used += bytes;
        return true;
    }

    /// <summary>Charges the new member before copying either the containing object or the default.</summary>
    public Violation? AddDefault(JsonObject input, ref JsonObject? target, string name, JsonNode? value)
    {
        var bytes = ((target ?? input).Count > 0 ? 1 : 0) + Work.MemberSize(name, value);
        if (!TryCharge(bytes))
        {
            return Overflow(Violation.Property(name));
        }

        if (!Work.TryCharge(bytes))
        {
            return NormalizationWork.Overflow(Violation.Property(name));
        }

        target ??= input.Count == 0 ? new JsonObject() : Work.Copy(input);
        if (target is null)
        {
            return NormalizationWork.Overflow();
        }

        target[name] = Work.Clone(value);
        return null;
    }

    /// <returns>The mark to pass to <see cref="Rewind"/> and <see cref="EndTrial"/>.</returns>
    public long BeginTrial()
    {
        if (_trials++ == 0)
        {
            _floor = Used;
        }

        return Used;
    }

    public void Rewind(long mark) => Used = mark;

    /// <summary>Closes the trial begun at <paramref name="start"/> and gives back what was charged in it.</summary>
    /// <returns>The bytes the trial kept, for the caller to charge if it keeps the result.</returns>
    public long EndTrial(long start)
    {
        var kept = Used - start;
        Used = start;
        if (--_trials == 0)
        {
            _floor = 0;
        }

        return kept;
    }

    public Violation Overflow(string path) =>
        new(path, sizeError ?? "filling in defaults makes it larger than " + limit.ToString(CultureInfo.InvariantCulture) + " bytes") { TooLarge = true };
}

/// <summary>
/// Kind separates strings, numbers, true, false and null. Numbers use signed significant digits times 10^Scale.
/// A 38-digit exponent fits Int128 with room for any mantissa adjustment; no floating point or unbounded arithmetic.
/// </summary>
internal readonly record struct ScalarKey(JsonValueKind Kind, string? Text = null, Int128 Scale = default)
{
    public const string ExponentError = "numeric exponent exceeds 38 significant digits";

    public static ScalarKey? Create(JsonNode? value, NormalizationWork work)
    {
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        work.Visit();
        if (kind == JsonValueKind.String)
        {
            var text = value!.GetValue<string>();
            work.Spend(text.Length);
            return new(kind, text);
        }

        if (kind != JsonValueKind.Number)
        {
            return new(kind);
        }

        var number = work.Serialize(value);
        var negative = number.StartsWith('-');
        var body = number.AsSpan(negative ? 1 : 0);
        var e = body.IndexOfAny('e', 'E');
        Int128 scale = 0;
        if (e >= 0)
        {
            var exponent = body[(e + 1)..];
            var digits = exponent[0] is '+' or '-' ? exponent[1..] : exponent;
            digits = digits.TrimStart('0');
            if (digits.Length > 38)
            {
                return null;
            }

            foreach (var digit in digits)
            {
                scale = scale * 10 + (digit - '0');
            }

            if (exponent[0] == '-')
            {
                scale = -scale;
            }

            body = body[..e];
        }

        var dot = body.IndexOf('.');
        if (dot >= 0)
        {
            scale -= body.Length - dot - 1;
            body = string.Concat(body[..dot], body[(dot + 1)..]);
        }

        body = body.TrimStart('0');
        if (body.IsEmpty)
        {
            return new(kind, "0");
        }

        var significant = body.TrimEnd('0');
        return new(kind, negative ? string.Concat("-", significant) : significant.ToString(), scale + (body.Length - significant.Length));
    }
}

/// <summary>Preserve declaration order and spelling for rendering and candidates, not for membership checks.</summary>
internal sealed class ScalarSet(IReadOnlyList<JsonNode?> values, HashSet<ScalarKey> keys)
{
    public IReadOnlyList<JsonNode?> Values { get; } = values;

    public bool IncludesNull { get; } = keys.Contains(new ScalarKey(JsonValueKind.Null));

    public bool Contains(ScalarKey key, NormalizationWork work)
    {
        work.Visit(key.Text);
        return keys.Contains(key);
    }
}

/// <summary>
/// One node of the supported response-format subset, with references already inlined. It checks and normalizes a value
/// (<see cref="Check"/>), produces candidate instances (<see cref="Candidates"/>) and writes itself back out as the
/// canonical schema JSON (<see cref="ToJson"/>), which parses to an equal node.
/// </summary>
/// <remarks>
/// Absence and JSON null are different things throughout: an omitted property is never in the tree, and a null in the
/// tree is a real value. <see cref="HasDefault"/> says a default exists, so <c>default: null</c> is a default.
/// </remarks>
internal sealed record SchemaNode
{
    public const int MaxCandidates = 8;
    private const int MaxCombinations = 64;

    /// <summary>The most UTF-8 bytes an expanded schema or a normalized value may take.</summary>
    public const int MaxSerializedBytes = 1_048_576;

    /// <summary>The supported constraint keywords, kept as hints for the model and never enforced.</summary>
    public static readonly IReadOnlyList<string> HintKeywords =
    [
        "minItems", "maxLength", "minimum", "pattern", "format",
    ];

    public static readonly IReadOnlyList<string> TypeNames = ["string", "number", "integer", "boolean", "null", "object", "array"];

    /// <summary>Allowed JSON types; empty means any.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    public OrderedDictionary<string, SchemaNode> Properties { get; init; } = new();

    public IReadOnlyList<string> Required
    {
        get;
        init
        {
            field = value;
            _requiredNames = new(value, StringComparer.Ordinal);
        }
    } = [];

    private readonly HashSet<string> _requiredNames = new(StringComparer.Ordinal);

    public SchemaNode? Items { get; init; }

    public ScalarSet? EnumValues { get; init; }

    public ScalarSet? Constant { get; init; }

    public IReadOnlyList<SchemaNode>? AnyOf { get; init; }

    public IReadOnlyList<SchemaNode>? OneOf { get; init; }

    public bool AdmitsNull { get; init; }

    public bool HasDefault { get; init; }

    /// <summary>The default as normalized by this node, so applying it never changes it again.</summary>
    public JsonNode? Default { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<KeyValuePair<string, JsonNode?>> Hints { get; init; } = [];

    public static SchemaNode Any { get; } = new() { AdmitsNull = true };

    // ---- value kinds ---------------------------------------------------------------------------------------------

    private static JsonValueKind KindOf(JsonNode? node) => node?.GetValueKind() ?? JsonValueKind.Null;

    private static string KindName(JsonNode? node) => KindOf(node) switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.Array => "array",
        _ => "object",
    };

    // ---- checking and normalizing --------------------------------------------------------------------------------

    /// <summary>
    /// Checks <paramref name="value"/> against this node as it will be emitted: <see cref="Check"/> is repeated on its
    /// own normalized copy until the copy no longer changes. A default supplied by one <c>anyOf</c>/<c>oneOf</c>
    /// alternative can make the value match a different set of alternatives than the input did, so a single pass could
    /// validate a value other than the one returned. Each pass only adds properties from this finite schema, so the
    /// repetition ends; and every addition is charged to <paramref name="budget"/>, so a pass that charged nothing
    /// changed nothing.
    /// </summary>
    /// <returns>The first violation of the value or of a normalized form of it (<see cref="Violation.TooLarge"/> when the
    /// budget ran out), or <c>null</c> when <paramref name="normalized"/> conforms and is unchanged by normalizing again.</returns>
    public Violation? Conform(JsonNode? value, NormalizationBudget budget, out JsonNode? normalized, bool diagnose = true)
    {
        var current = value;
        while (true)
        {
            var used = budget.Used;
            var violation = Check(current, budget, out normalized, diagnose);
            if (violation is not null)
            {
                return violation;
            }

            if (budget.Used == used)
            {
                return null;
            }

            current = normalized;
        }
    }

    /// <summary>
    /// Returns the input itself if unchanged, otherwise a detached copy with missing defaults added in declaration
    /// order. A branch never writes to its input: other alternatives may still need the original value.
    /// </summary>
    /// <returns>The first violation, or <c>null</c> when the value conforms.</returns>
    private Violation? Check(JsonNode? value, NormalizationBudget budget, out JsonNode? normalized, bool diagnose)
    {
        normalized = null;
        var work = budget.Work;
        work.Visit();
        var needsInteger = KindOf(value) == JsonValueKind.Number && Types.Contains("integer");
        ScalarKey key = default;
        if (needsInteger || EnumValues is not null || Constant is not null)
        {
            if (ScalarKey.Create(value, work) is not { } scalar)
            {
                return new Violation("", ScalarKey.ExponentError) { UnsupportedNumber = true };
            }

            key = scalar;
        }

        if (Types.Count > 0 && !Types.Contains(KindName(value)) && !(needsInteger && key.Scale >= 0))
        {
            return diagnose ? new Violation("", "expected " + string.Join(" or ", Types) + ", got " + KindName(value)) : Violation.Mismatch;
        }

        if (EnumValues?.Contains(key, work) == false || Constant?.Contains(key, work) == false)
        {
            return diagnose ? new Violation("", "not one of the allowed values") : Violation.Mismatch;
        }

        JsonNode? result;
        switch (value)
        {
            case JsonObject obj:
                var objectViolation = CheckObject(obj, budget, out result, diagnose);
                if (objectViolation is not null)
                {
                    return objectViolation;
                }

                break;
            case JsonArray array when Items is not null:
                var arrayViolation = CheckArray(array, Items, budget, out result, diagnose);
                if (arrayViolation is not null)
                {
                    return arrayViolation;
                }

                break;
            default:
                result = value;
                break;
        }

        if (AnyOf is not null)
        {
            Violation? last = null;
            JsonNode? matched = null;
            var found = false;
            var start = budget.BeginTrial();
            for (var i = 0; i < AnyOf.Count; i++)
            {
                // Only the final mismatch can be included in the caller's reason.
                last = AnyOf[i].Check(result, budget, out matched, diagnose && i == AnyOf.Count - 1);
                if (last is null)
                {
                    found = true;
                    break;
                }

                if (last.Fatal)
                {
                    break;
                }

                budget.Rewind(start);
            }

            var kept = budget.EndTrial(start);
            if (last is { Fatal: true })
            {
                return last;
            }

            if (!found)
            {
                return diagnose ? new Violation("", "matches none of the anyOf alternatives (" + last!.Reason + ")") : Violation.Mismatch;
            }

            if (!budget.TryCharge(kept))
            {
                return budget.Overflow("");
            }

            result = matched;
        }

        if (OneOf is not null)
        {
            JsonNode? only = null;
            var matches = 0;
            var start = budget.BeginTrial();
            foreach (var branch in OneOf)
            {
                var mark = budget.Used;
                var violation = branch.Check(result, budget, out var branchResult, diagnose: false);
                if (violation is { Fatal: true })
                {
                    budget.EndTrial(start);
                    return violation;
                }

                if (violation is null)
                {
                    // The match stays charged while the rest are tried, since it is kept alive meanwhile.
                    matches++;
                    only = branchResult;
                }
                else
                {
                    budget.Rewind(mark);
                }
            }

            var kept = budget.EndTrial(start);
            if (matches != 1)
            {
                return diagnose ? new Violation("", matches == 0 ? "matches none of the oneOf alternatives" : "matches more than one oneOf alternative") : Violation.Mismatch;
            }

            if (!budget.TryCharge(kept))
            {
                return budget.Overflow("");
            }

            result = only;
        }

        normalized = result;
        return null;
    }

    private Violation? CheckObject(JsonObject input, NormalizationBudget budget, out JsonNode? normalized, bool diagnose)
    {
        normalized = null;
        JsonObject? result = null;
        foreach (var (name, child) in input)
        {
            budget.Work.Visit(name);
            if (Properties.TryGetValue(name, out var schema))
            {
                var violation = schema.Check(child, budget, out var childResult, diagnose);
                if (violation is not null)
                {
                    return diagnose || violation.Fatal ? violation.Under(Violation.Property(name)) : violation;
                }

                if (!ReferenceEquals(child, childResult))
                {
                    result ??= budget.Work.Copy(input);
                    if (result is null)
                    {
                        return NormalizationWork.Overflow();
                    }

                    result[name] = childResult;
                }
            }
        }

        // Missing required properties are reported before any default is copied in, in the order they always were.
        foreach (var (name, schema) in Properties)
        {
            budget.Work.Visit(name);
            if (!schema.HasDefault && !input.ContainsKey(name) && _requiredNames.Contains(name))
            {
                return diagnose ? new Violation(Violation.Property(name), "required property is missing") : Violation.Mismatch;
            }
        }

        foreach (var name in Required)
        {
            budget.Work.Visit(name);
            if (!Properties.ContainsKey(name) && !input.ContainsKey(name))
            {
                return diagnose ? new Violation(Violation.Property(name), "required property is missing") : Violation.Mismatch;
            }
        }

        foreach (var (name, schema) in Properties)
        {
            budget.Work.Visit(name);
            if (schema.HasDefault && !input.ContainsKey(name) && budget.AddDefault(input, ref result, name, schema.Default) is { } violation)
            {
                return violation;
            }
        }

        normalized = result ?? input;
        return null;
    }

    private static Violation? CheckArray(JsonArray input, SchemaNode items, NormalizationBudget budget, out JsonNode? normalized, bool diagnose)
    {
        normalized = null;
        JsonArray? result = null;
        for (var i = 0; i < input.Count; i++)
        {
            var violation = items.Check(input[i], budget, out var itemResult, diagnose);
            if (violation is not null)
            {
                return diagnose || violation.Fatal ? violation.Under(Violation.Index(i)) : violation;
            }

            if (!ReferenceEquals(input[i], itemResult))
            {
                result ??= budget.Work.Copy(input);
                if (result is null)
                {
                    return NormalizationWork.Overflow();
                }

                result[i] = itemResult;
            }
        }

        normalized = result ?? input;
        return null;
    }

    // ---- canonical schema JSON -----------------------------------------------------------------------------------

    /// <summary>
    /// The node as schema JSON in one fixed key order, with every reference already inlined and no definitions. Parsing
    /// the result gives a node that writes the same JSON again.
    /// </summary>
    public JsonObject ToJson(NormalizationWork work)
    {
        work.Visit();
        var json = new JsonObject();
        if (Types.Count == 1)
        {
            json["type"] = Types[0];
        }
        else if (Types.Count > 1)
        {
            json["type"] = new JsonArray(Types.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
        }

        if (Description is not null)
        {
            json["description"] = Description;
        }

        if (Properties.Count > 0)
        {
            var properties = new JsonObject();
            foreach (var (name, child) in Properties)
            {
                work.Visit(name);
                properties[name] = child.ToJson(work);
            }

            json["properties"] = properties;
        }

        if (Required.Count > 0)
        {
            json["required"] = new JsonArray(Required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
        }

        if (Items is not null)
        {
            json["items"] = Items.ToJson(work);
        }

        if (EnumValues is not null)
        {
            json["enum"] = new JsonArray(EnumValues.Values.Select(work.Clone).ToArray());
        }

        if (Constant is not null)
        {
            json["const"] = work.Clone(Constant.Values[0]);
        }

        if (AnyOf is not null)
        {
            json["anyOf"] = new JsonArray(AnyOf.Select(b => (JsonNode?)b.ToJson(work)).ToArray());
        }

        if (OneOf is not null)
        {
            json["oneOf"] = new JsonArray(OneOf.Select(b => (JsonNode?)b.ToJson(work)).ToArray());
        }

        if (HasDefault)
        {
            json["default"] = work.Clone(Default);
        }

        foreach (var (key, value) in Hints)
        {
            json[key] = work.Clone(value);
        }

        return json;
    }

    // ---- candidate instances -------------------------------------------------------------------------------------

    internal sealed class Search(NormalizationWork work)
    {
        public NormalizationWork Work { get; } = work;

        public Dictionary<SchemaNode, IReadOnlyList<JsonNode?>> Memo { get; } = new(ReferenceEqualityComparer.Instance);
    }

    // No trial, validation, or new work allowance after exhaustion. The expanded schema already bounds
    // depth and the selected literals. Account for the object syntax too: undeclared required names add
    // ":null" not present in the schema. If they don't fit, leave the remaining properties missing.
    public JsonObject FirstRootCandidate(Search search)
    {
        // The root is always an object: its first candidate is its default or combination zero
        // of its required children. Once a combination exists all those children are memoized.
        var remaining = MaxSerializedBytes;
        return (JsonObject)FirstChoice(search, ref remaining)!;
    }

    private JsonNode? FirstChoice(Search search, ref int remaining)
    {
        // Null is considered separately; type names are distinct and retain declaration order.
        var type = Types switch
        {
            ["null", var next, ..] => next,
            ["null"] or [] => null,
            _ => Types[0],
        };
        JsonNode? choice;
        if (search.Memo.TryGetValue(this, out var known))
        {
            choice = known[0];
        }
        else if (HasDefault)
        {
            choice = Default;
        }
        else if (AdmitsNull)
        {
            choice = null;
        }
        else if (type == "object")
        {
            var result = new JsonObject();
            remaining -= 2;
            foreach (var name in RequiredInOrder())
            {
                remaining -= JsonEncodedText.Encode(name, search.Work.Options?.Encoder).EncodedUtf8Bytes.Length + (result.Count == 0 ? 3 : 4);
                if (remaining < 0)
                {
                    break;
                }

                var child = (Properties.GetValueOrDefault(name) ?? Any).FirstChoice(search, ref remaining);
                if (remaining < 0)
                {
                    break;
                }

                result.Add(name, child);
            }

            return result;
        }
        else if (type is null && (AnyOf ?? OneOf) is { } branches)
        {
            return branches[0].FirstChoice(search, ref remaining);
        }
        else
        {
            choice = type switch
            {
                "string" => JsonValue.Create(string.Empty),
                "number" or "integer" => JsonValue.Create(0),
                "boolean" => JsonValue.Create(false),
                "array" => new JsonArray(),
                _ => EnumValues?.Values is [var first, ..] ? first : Constant?.Values[0],
            };
        }

        remaining -= choice is null ? 4 : Encoding.UTF8.GetByteCount(choice.ToJsonString(search.Work.Options));
        return remaining < 0 ? null : choice?.DeepClone();
    }

    /// <summary>
    /// Up to <see cref="MaxCandidates"/> distinct values that satisfy this node, best first: the default, then null when
    /// admitted, then the minimal value of each type and a few distinct alternatives, then the union branches' candidates,
    /// then the enum members. When none satisfies the node the first candidate is returned unchanged, so the caller gets
    /// a value that fails validation rather than nothing. Values are shared; clone before inserting them in a tree.
    /// </summary>
    public IReadOnlyList<JsonNode?> Candidates(Search search, bool root = false)
    {
        var work = search.Work;
        work.Visit();
        if (search.Memo.TryGetValue(this, out var cached))
        {
            return cached;
        }

        var valid = new List<JsonNode?>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        JsonNode? first = null;

        foreach (var candidate in RawCandidates(search))
        {
            var text = work.Serialize(candidate);
            work.Visit(text);
            if (!seen.Add(text))
            {
                continue;
            }

            if (seen.Count == 1)
            {
                first = candidate;
            }

            var budget = new NormalizationBudget(MaxSerializedBytes, work);
            if (!budget.TryCharge(Encoding.UTF8.GetByteCount(text)))
            {
                continue;
            }

            var violation = Conform(candidate, budget, out _, diagnose: false);
            if (violation is { Fatal: true })
            {
                throw new WorkLimitException();
            }

            if (violation is null)
            {
                valid.Add(candidate);
                if (root || valid.Count == MaxCandidates)
                {
                    break;
                }
            }
        }

        if (valid.Count == 0)
        {
            valid.Add(first);
        }

        // The root fallback must use its first raw choice, not a later match or an oversized result.
        if (!root)
        {
            search.Memo.Add(this, valid);
        }

        return valid;
    }

    private IEnumerable<JsonNode?> RawCandidates(Search search)
    {
        var work = search.Work;
        if (HasDefault)
        {
            yield return Default;
        }

        if (AdmitsNull)
        {
            yield return null;
        }

        var extra = (EnumValues?.Values.Count ?? Constant?.Values.Count ?? 0) + 1;
        foreach (var type in Types)
        {
            switch (type)
            {
                case "string":
                    yield return JsonValue.Create(string.Empty);
                    for (var i = 0; i < extra; i++)
                    {
                        yield return JsonValue.Create(i < 26 ? ((char)('a' + i)).ToString() : "s" + i.ToString(CultureInfo.InvariantCulture));
                    }

                    break;
                case "integer":
                    for (var i = 0; i <= extra; i++)
                    {
                        yield return JsonValue.Create(i);
                    }

                    break;
                case "number":
                    yield return JsonValue.Create(0);
                    for (var i = 0; i < extra; i++)
                    {
                        yield return JsonValue.Create(i + 0.5);
                    }

                    break;
                case "boolean":
                    yield return JsonValue.Create(false);
                    yield return JsonValue.Create(true);
                    break;
                case "array":
                    yield return new JsonArray();
                    if (Items is not null)
                    {
                        foreach (var item in Items.Candidates(search))
                        {
                            yield return new JsonArray(work.Clone(item));
                        }
                    }

                    break;
                case "object":
                    foreach (var instance in RequiredOnlyInstances(search))
                    {
                        yield return instance;
                    }

                    break;
            }
        }

        foreach (var branch in (AnyOf ?? []).Concat(OneOf ?? []))
        {
            foreach (var candidate in branch.Candidates(search))
            {
                yield return candidate;
            }
        }

        foreach (var member in EnumValues?.Values ?? [])
        {
            yield return member;
        }

        if (Constant is not null)
        {
            yield return Constant.Values[0];
        }
    }

    private IEnumerable<string> RequiredInOrder(NormalizationWork? work = null)
    {
        foreach (var name in Properties.Keys)
        {
            work?.Visit(name);
            if (_requiredNames.Contains(name))
            {
                yield return name;
            }
        }

        foreach (var name in Required)
        {
            work?.Visit(name);
            if (!Properties.ContainsKey(name))
            {
                yield return name;
            }
        }
    }

    /// <summary>
    /// Objects holding only the required properties, one per combination of those properties' candidates (the last
    /// property varying fastest), at most <see cref="MaxCombinations"/> of them.
    /// </summary>
    private IEnumerable<JsonObject> RequiredOnlyInstances(Search search)
    {
        var work = search.Work;
        var names = RequiredInOrder(work).ToList();
        var candidates = names.Select(n => Properties.TryGetValue(n, out var schema) ? schema.Candidates(search) : Any.Candidates(search)).ToList();

        var total = 1L;
        foreach (var list in candidates)
        {
            total = Math.Min(total * list.Count, MaxCombinations);
        }

        for (var index = 0L; index < total; index++)
        {
            var instance = new JsonObject();
            var rest = index;
            var chosen = new JsonNode?[names.Count];
            for (var i = names.Count - 1; i >= 0; i--)
            {
                chosen[i] = candidates[i][(int)(rest % candidates[i].Count)];
                rest /= candidates[i].Count;
            }

            for (var i = 0; i < names.Count; i++)
            {
                work.Visit(names[i]);
                instance[names[i]] = work.Clone(chosen[i]);
            }

            yield return instance;
        }
    }
}
