using System.Globalization;
using System.Numerics;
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

    public Violation Under(string segment) => this with { Path = segment + Path };

    public static string Property(string name)
    {
        var shown = name.Length > MaxSegment ? name[..MaxSegment] + "..." : name;
        return shown.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? "." + shown
            : "[" + JsonSerializer.Serialize(shown) + "]";
    }

    public static string Index(int index) => "[" + index.ToString(CultureInfo.InvariantCulture) + "]";

    public string Reason => "$" + Path + ": " + Message;
}

/// <summary>
/// Cumulative UTF-8 bytes of default insertions and copies in one parse or validation. Discarding a trial frees
/// space in the result but cannot undo the work. Only read-only inputs are sized, using this operation's encoder.
/// </summary>
internal sealed class NormalizationWork(JsonSerializerOptions? options = null)
{
    private const int MaxBytes = 8 * 1024 * 1024;

    // Cache only schema defaults: retaining trial inputs here would keep discarded trees alive.
    private Dictionary<(string Name, JsonNode? Value), long>? _memberSizes;
    private long _remaining = MaxBytes;

    public static Violation Overflow(string path = "") =>
        new(path, $"cumulative normalization copies and default insertions exceed {MaxBytes} bytes") { TooLarge = true };

    public long SizeOf(JsonNode? value) => value is null ? 4 : Encoding.UTF8.GetByteCount(value.ToJsonString(options));

    public T? Copy<T>(T input) where T : JsonNode =>
        TryCharge(SizeOf(input)) ? (T)input.DeepClone() : null;

    // The quoted name, colon and immutable default, without the target-dependent separating comma.
    public long MemberSize(string name, JsonNode? value)
    {
        _memberSizes ??= [];
        if (!_memberSizes.TryGetValue((name, value), out var bytes))
        {
            bytes = JsonEncodedText.Encode(name, options?.Encoder).EncodedUtf8Bytes.Length + 3L + SizeOf(value);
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

        target[name] = value?.DeepClone();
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
        "minItems", "maxItems", "uniqueItems", "minLength", "maxLength", "pattern", "format", "minimum", "maximum",
        "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minProperties", "maxProperties",
    ];

    public static readonly IReadOnlyList<string> TypeNames = ["string", "number", "integer", "boolean", "null", "object", "array"];

    /// <summary>Allowed JSON types; empty means any.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    public OrderedDictionary<string, SchemaNode> Properties { get; init; } = new();

    public IReadOnlyList<string> Required { get; init; } = [];

    public SchemaNode? Items { get; init; }

    public IReadOnlyList<JsonNode?>? EnumValues { get; init; }

    public IReadOnlyList<SchemaNode>? AnyOf { get; init; }

    public IReadOnlyList<SchemaNode>? OneOf { get; init; }

    public bool HasDefault { get; init; }

    /// <summary>The default as normalized by this node, so applying it never changes it again.</summary>
    public JsonNode? Default { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<KeyValuePair<string, JsonNode?>> Hints { get; init; } = [];

    public static SchemaNode Any { get; } = new();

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

    /// <summary>
    /// True when the number denotes a whole number (<c>1</c>, <c>1.0</c>, <c>1e2</c>, <c>10e-1</c>), judged exactly on
    /// the written digits so neither precision nor exponent range is lost to a numeric conversion.
    /// </summary>
    public static bool IsIntegral(JsonNode number) => ExactNumber.Parse(number.ToJsonString()).IsIntegral;

    /// <summary>
    /// A JSON number as sign, significant digits (no leading or trailing zeros) and the decimal weight of the first
    /// digit. The weight is a <see cref="BigInteger"/>, so an exponent of any size costs only its own length and two
    /// spellings of one value are equal. Zero has sign 0 whatever its spelling.
    /// </summary>
    private readonly record struct ExactNumber(int Sign, string Digits, BigInteger Weight)
    {
        /// <summary>Weight of the last significant digit is not negative: no fractional part remains.</summary>
        public bool IsIntegral => Sign == 0 || Weight - (Digits.Length - 1) >= 0;

        /// <param name="text">A number as <see cref="JsonNode.ToJsonString"/> writes it (JSON number grammar).</param>
        public static ExactNumber Parse(string text)
        {
            var negative = text.StartsWith('-');
            var body = negative ? text.AsSpan(1) : text.AsSpan();
            var exponentAt = body.IndexOfAny('e', 'E');
            var exponent = exponentAt < 0
                ? BigInteger.Zero
                : BigInteger.Parse(body[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var mantissa = exponentAt < 0 ? body : body[..exponentAt];
            var dot = mantissa.IndexOf('.');
            var integerLength = dot < 0 ? mantissa.Length : dot;
            var all = dot < 0 ? mantissa.ToString() : string.Concat(mantissa[..dot], mantissa[(dot + 1)..]);

            var significant = all.TrimStart('0');
            var leadingZeros = all.Length - significant.Length;
            significant = significant.TrimEnd('0');
            return significant.Length == 0
                ? new ExactNumber(0, string.Empty, BigInteger.Zero)
                : new ExactNumber(negative ? -1 : 1, significant, exponent + integerLength - 1 - leadingZeros);
        }
    }

    private static bool TypeMatches(string type, JsonNode? value)
    {
        var kind = KindOf(value);
        return type switch
        {
            "string" => kind == JsonValueKind.String,
            "number" => kind == JsonValueKind.Number,
            "integer" => kind == JsonValueKind.Number && IsIntegral(value!),
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "null" => kind == JsonValueKind.Null,
            "object" => kind == JsonValueKind.Object,
            "array" => kind == JsonValueKind.Array,
            _ => false,
        };
    }

    /// <summary>Equality of two enum-eligible values: same kind, and for numbers exactly the same numeric value.</summary>
    public static bool SameValue(JsonNode? a, JsonNode? b)
    {
        var kind = KindOf(a);
        if (kind != KindOf(b))
        {
            return false;
        }

        return kind switch
        {
            JsonValueKind.String => string.Equals(a!.GetValue<string>(), b!.GetValue<string>(), StringComparison.Ordinal),
            JsonValueKind.Number => ExactNumber.Parse(a!.ToJsonString()) == ExactNumber.Parse(b!.ToJsonString()),
            _ => true,
        };
    }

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
    public Violation? Conform(JsonNode? value, NormalizationBudget budget, out JsonNode? normalized)
    {
        var current = value;
        while (true)
        {
            var used = budget.Used;
            var violation = Check(current, budget, out normalized);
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
    public Violation? Check(JsonNode? value, NormalizationBudget budget, out JsonNode? normalized)
    {
        normalized = null;
        if (Types.Count > 0 && !Types.Any(type => TypeMatches(type, value)))
        {
            return new Violation("", "expected " + string.Join(" or ", Types) + ", got " + KindName(value));
        }

        if (EnumValues is not null && !EnumValues.Any(member => SameValue(member, value)))
        {
            return new Violation("", "not one of the allowed values");
        }

        JsonNode? result;
        switch (value)
        {
            case JsonObject obj:
                var objectViolation = CheckObject(obj, budget, out result);
                if (objectViolation is not null)
                {
                    return objectViolation;
                }

                break;
            case JsonArray array when Items is not null:
                var arrayViolation = CheckArray(array, Items, budget, out result);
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
            foreach (var branch in AnyOf)
            {
                last = branch.Check(result, budget, out matched);
                if (last is null)
                {
                    found = true;
                    break;
                }

                if (last.TooLarge)
                {
                    break;
                }

                budget.Rewind(start);
            }

            var kept = budget.EndTrial(start);
            if (last is { TooLarge: true })
            {
                return last;
            }

            if (!found)
            {
                return new Violation("", "matches none of the anyOf alternatives (" + last!.Reason + ")");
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
                var violation = branch.Check(result, budget, out var branchResult);
                if (violation is { TooLarge: true })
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
                return new Violation("", matches == 0 ? "matches none of the oneOf alternatives" : "matches more than one oneOf alternative");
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

    private Violation? CheckObject(JsonObject input, NormalizationBudget budget, out JsonNode? normalized)
    {
        normalized = null;
        JsonObject? result = null;
        foreach (var (name, child) in input)
        {
            if (Properties.TryGetValue(name, out var schema))
            {
                var violation = schema.Check(child, budget, out var childResult);
                if (violation is not null)
                {
                    return violation.Under(Violation.Property(name));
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
            if (!schema.HasDefault && !input.ContainsKey(name) && Required.Contains(name))
            {
                return new Violation(Violation.Property(name), "required property is missing");
            }
        }

        foreach (var name in Required)
        {
            if (!Properties.ContainsKey(name) && !input.ContainsKey(name))
            {
                return new Violation(Violation.Property(name), "required property is missing");
            }
        }

        foreach (var (name, schema) in Properties)
        {
            if (schema.HasDefault && !input.ContainsKey(name) && budget.AddDefault(input, ref result, name, schema.Default) is { } violation)
            {
                return violation;
            }
        }

        normalized = result ?? input;
        return null;
    }

    private static Violation? CheckArray(JsonArray input, SchemaNode items, NormalizationBudget budget, out JsonNode? normalized)
    {
        normalized = null;
        JsonArray? result = null;
        for (var i = 0; i < input.Count; i++)
        {
            var violation = items.Check(input[i], budget, out var itemResult);
            if (violation is not null)
            {
                return violation.Under(Violation.Index(i));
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
    public JsonObject ToJson()
    {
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
                properties[name] = child.ToJson();
            }

            json["properties"] = properties;
        }

        if (Required.Count > 0)
        {
            json["required"] = new JsonArray(Required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
        }

        if (Items is not null)
        {
            json["items"] = Items.ToJson();
        }

        if (EnumValues is not null)
        {
            json["enum"] = new JsonArray(EnumValues.Select(v => v?.DeepClone()).ToArray());
        }

        if (AnyOf is not null)
        {
            json["anyOf"] = new JsonArray(AnyOf.Select(b => (JsonNode?)b.ToJson()).ToArray());
        }

        if (OneOf is not null)
        {
            json["oneOf"] = new JsonArray(OneOf.Select(b => (JsonNode?)b.ToJson()).ToArray());
        }

        if (HasDefault)
        {
            json["default"] = Default?.DeepClone();
        }

        foreach (var (key, value) in Hints)
        {
            json[key] = value?.DeepClone();
        }

        return json;
    }

    // ---- candidate instances -------------------------------------------------------------------------------------

    /// <summary>
    /// Up to <see cref="MaxCandidates"/> distinct values that satisfy this node, best first: the default, then null when
    /// admitted, then the minimal value of each type and a few distinct alternatives, then the union branches' candidates,
    /// then the enum members. When none satisfies the node the first candidate is returned unchanged, so the caller gets
    /// a value that fails validation rather than nothing. Values are shared; clone before inserting them in a tree.
    /// </summary>
    public IReadOnlyList<JsonNode?> Candidates()
    {
        var raw = new List<JsonNode?>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(JsonNode? candidate)
        {
            if (seen.Add(candidate?.ToJsonString() ?? "null"))
            {
                raw.Add(candidate);
            }
        }

        if (HasDefault)
        {
            Add(Default);
        }

        if (Conform(null, new NormalizationBudget(MaxSerializedBytes, new NormalizationWork()), out _) is null)
        {
            Add(null);
        }

        var extra = (EnumValues?.Count ?? 0) + 1;
        foreach (var type in Types)
        {
            switch (type)
            {
                case "string":
                    Add(JsonValue.Create(string.Empty));
                    for (var i = 0; i < extra; i++)
                    {
                        Add(JsonValue.Create(i < 26 ? ((char)('a' + i)).ToString() : "s" + i.ToString(CultureInfo.InvariantCulture)));
                    }

                    break;
                case "integer":
                    for (var i = 0; i <= extra; i++)
                    {
                        Add(JsonValue.Create(i));
                    }

                    break;
                case "number":
                    Add(JsonValue.Create(0));
                    for (var i = 0; i < extra; i++)
                    {
                        Add(JsonValue.Create(i + 0.5));
                    }

                    break;
                case "boolean":
                    Add(JsonValue.Create(false));
                    Add(JsonValue.Create(true));
                    break;
                case "array":
                    Add(new JsonArray());
                    if (Items is not null)
                    {
                        foreach (var item in Items.Candidates())
                        {
                            Add(new JsonArray(item?.DeepClone()));
                        }
                    }

                    break;
                case "object":
                    foreach (var instance in RequiredOnlyInstances())
                    {
                        Add(instance);
                    }

                    break;
            }
        }

        foreach (var branch in (AnyOf ?? []).Concat(OneOf ?? []))
        {
            foreach (var candidate in branch.Candidates())
            {
                Add(candidate);
            }
        }

        foreach (var member in EnumValues ?? [])
        {
            Add(member);
        }

        if (raw.Count == 0)
        {
            return [null];
        }

        var valid = new List<JsonNode?>();
        foreach (var candidate in raw)
        {
            if (Conform(candidate, new NormalizationBudget(MaxSerializedBytes, new NormalizationWork()), out _) is null)
            {
                valid.Add(candidate);
                if (valid.Count == MaxCandidates)
                {
                    break;
                }
            }
        }

        return valid.Count > 0 ? valid : [raw[0]];
    }

    /// <summary>
    /// Objects holding only the required properties, one per combination of those properties' candidates (the last
    /// property varying fastest), at most <see cref="MaxCombinations"/> of them.
    /// </summary>
    private IEnumerable<JsonObject> RequiredOnlyInstances()
    {
        var names = Properties.Keys.Where(k => Required.Contains(k)).Concat(Required.Where(r => !Properties.ContainsKey(r))).ToList();
        var candidates = names.Select(n => Properties.TryGetValue(n, out var schema) ? schema.Candidates() : Any.Candidates()).ToList();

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
                instance[names[i]] = chosen[i]?.DeepClone();
            }

            yield return instance;
        }
    }
}
