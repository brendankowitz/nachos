using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Json;

namespace Nachos.Core.Dialectic.StructuredOutput;

/// <summary>
/// A client-supplied <c>response_format</c> JSON schema, restricted to the subset Nachos can both send to a model and
/// enforce on its output: typed scalars, objects with properties, arrays with items, enums, <c>const</c>, <c>anyOf</c>/<c>oneOf</c>,
/// type lists, <c>required</c>, <c>default</c>, <c>description</c> and non-recursive local <c>$ref</c>s. Parsing
/// rejects unknown keywords and unsupported assertions with a 422. Annotation-only keywords (including
/// <c>discriminator</c>, <c>example</c>, <c>contentMediaType</c>, <c>contentEncoding</c> and <c>x-*</c>)
/// and a boolean <c>additionalProperties</c> are ignored, not forwarded in <see cref="ModelSchema"/>.
/// Discriminated unions are checked by their branches and <c>const</c> values, not the mapping.
/// </summary>
/// <remarks>
/// <para>
/// <b>Limits.</b> The root is depth 1 and at most 20 levels and 500 nodes are accepted, both measured on the tree after
/// references are inlined and enforced while inlining, so a small document cannot expand into a huge one. The
/// expanded <see cref="ModelSchema"/> is also capped at 1,048,576 UTF-8 bytes and 64 JSON levels (defaults and hints
/// are arbitrary JSON and count); the size is charged while inlining, before a repeated payload is copied again.
/// Defaults are written normalized, and filling in their own defaults is charged before each copy, so it stops at the
/// cap; a replaced or shadowed default is not written but must fit the cap alone once normalized.
/// Following <c>$ref</c> chains of definitions that are themselves only references costs at most 50,000 steps, and
/// each chain is walked once per parse. A parse limit violation is a 422 at <c>["body", "response_format"]</c>
/// or at the offending path.
/// </para>
/// <para>
/// <b>Work.</b> Chat admission charges the canonical source walk to max(65,536, 384 × admitted source bytes)
/// weighted units and inlining and rendering to a separate 16,777,216 units. Default normalization draws from
/// the same inlining ledger, with at most max(16,384, 64 × serialized default bytes) per check.
/// Other parses, output validation and candidate search retain their independent 402,653,184-unit allowance.
/// Separately, normalization copies and default insertions are limited to 8,388,608 serialized UTF-8 bytes per
/// operation. Neither charge is refunded for discarded alternatives.
/// These are accounting limits, not guarantees about memory, elapsed time or acceptance of every in-size input.
/// </para>
/// <para>
/// <b>References.</b> Beside a <c>$ref</c> only <c>description</c>, <c>default</c> (which override the definition's) and
/// ignored keywords are allowed; a supported assertion or hint (<c>type</c>, <c>properties</c>, <c>enum</c>,
/// <c>maxLength</c>, ...) there is rejected at its path rather than silently dropped.
/// </para>
/// <para>
/// <b>Omitted versus null.</b> A property that is absent from an output stays absent; one that is present as JSON null
/// is a null value. A property with a default takes it when absent, required or not. A null member of a union admits
/// an explicit null but never makes a property optional. Integral numbers (<c>1</c>, <c>1.0</c>, <c>1e2</c>) are
/// integers, so they match <c>integer</c> and <c>number</c> alike when unions are matched. Exact comparisons
/// support up to 38 significant exponent digits.
/// </para>
/// <para>
/// <b>Constraints.</b> Only <c>minItems</c>, <c>maxLength</c>, <c>pattern</c>, <c>minimum</c> and <c>format</c> are kept as hints in
/// <see cref="ModelSchema"/> and never enforced.
/// </para>
/// </remarks>
public sealed class ResponseFormatSchema
{
    private const int MaxDepth = 20;
    private const int MaxNodes = 500;
    private const int MaxJsonDepth = 64;
    private const int MaxSchemaBytes = SchemaNode.MaxSerializedBytes;
    private const int MaxChatSourceBytes = 256 * 1024;
    private const int MaxResolutionSteps = 50_000;
    private const long AdmissionInliningWorkLimit = 16 * 1024 * 1024;

    private static readonly object[] Location = ["body", "response_format"];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly JsonSerializerOptions OutputOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SchemaNode _root;

    private ResponseFormatSchema(SchemaNode root, NormalizationWork work)
    {
        _root = root;
        ModelSchema = Serialize(root.ToJson(work), work);
    }

    /// <summary>
    /// The schema to send to the model: the normalized inline form, with references inlined, no definitions and
    /// constraint keywords kept as hints. Parsing it again yields the same schema and the same form.
    /// </summary>
    public JsonElement ModelSchema { get; }

    /// <summary>The final, exact check of the expanded schema's JSON depth and serialized size.</summary>
    private static JsonElement Serialize(JsonObject schema, NormalizationWork work)
    {
        byte[] bytes;
        try
        {
            work.ChargeTree(schema);
            bytes = JsonSerializer.SerializeToUtf8Bytes(schema);
            work.Spend(bytes.Length);
        }
        catch (JsonException)
        {
            throw Reject(Location, $"the schema is nested deeper than {MaxJsonDepth} JSON levels once references are inlined", "unsupported");
        }

        return bytes.Length > MaxSchemaBytes
            ? throw Reject(Location, $"the schema is larger than {MaxSchemaBytes} bytes once references are inlined", "unsupported")
            : JsonSerializer.Deserialize<JsonElement>(bytes);
    }

    /// <summary>Parses <paramref name="responseFormat"/>, the client's schema object, into the supported subset.</summary>
    /// <exception cref="RequestValidationException">The schema is malformed or outside the subset (422).</exception>
    public static ResponseFormatSchema Parse(JsonObject responseFormat) => Parse(responseFormat, new NormalizationWork());

    internal static void CheckSourceSize(int bytes)
    {
        if (bytes > MaxChatSourceBytes)
        {
            throw Reject(Location, $"the response_format source is larger than {MaxChatSourceBytes} UTF-8 bytes", "unsupported");
        }
    }

    internal static long AdmissionAllowance(int admittedSourceBytes) =>
        Math.Clamp(384L * admittedSourceBytes, 65_536L, 384L * MaxChatSourceBytes);

    internal static long AdmissionDefaultAllowance(long defaultBytes) => Math.Max(16_384L, 64 * defaultBytes);

    internal static ResponseFormatSchema ParseForChat(
        JsonObject responseFormat, int? rawSourceBytes = null, Func<long, long>? defaultAllowance = null)
    {
        int sourceBytes;
        try
        {
            sourceBytes = rawSourceBytes ?? ChatJsonSize.Measure(responseFormat, MaxChatSourceBytes);
            CheckSourceSize(sourceBytes);
        }
        catch (NachosValidationException ex)
        {
            throw Reject(Location, ex.Detail);
        }

        // Repeated payloads can be cheap in the source yet legitimate in the expanded form. The parser
        // checks the expanded node and byte limits during inlining, independently of the source walk.
        return Parse(responseFormat, new NormalizationWork(allowance: AdmissionInliningWorkLimit),
            new NormalizationWork(allowance: AdmissionAllowance(sourceBytes)), defaultAllowance ?? AdmissionDefaultAllowance);
    }

    internal static ResponseFormatSchema Parse(JsonObject responseFormat, NormalizationWork work) =>
        Parse(responseFormat, work, work, null);

    private static ResponseFormatSchema Parse(
        JsonObject responseFormat, NormalizationWork work, NormalizationWork sourceWork, Func<long, long>? defaultAllowance)
    {
        try
        {
            var canonical = StrictJsonData.ToCanonical(responseFormat)!.AsObject();
            sourceWork.ChargeTree(canonical);
            return new ResponseFormatSchema(new Parser(canonical, work, defaultAllowance).ParseRoot(), work);
        }
        catch (WorkLimitException ex)
        {
            throw Reject(Location, ex.Message, "unsupported");
        }
        catch (NachosValidationException ex)
        {
            throw Reject(Location, ex.Detail);
        }
    }

    /// <summary>
    /// Rejects raw output over 8,388,608 UTF-8 bytes before trimming, stripping one surrounding code fence or parsing.
    /// Rejects JSON over 1,048,576 compact UTF-8 bytes before building a tree, ignoring only formatting whitespace.
    /// Strict data checks such as duplicate-name detection apply to inputs that pass this preflight.
    /// The normalized output may take at most 1,048,576 UTF-8 bytes; filling in defaults stops as soon as it would pass
    /// that, so a short output cannot expand into a huge one.
    /// </summary>
    /// <returns>
    /// <see cref="StructuredOutputResult.Valid"/> with the exact normalized JSON that was validated (validating that
    /// text again returns it unchanged), or <see cref="StructuredOutputResult.Invalid"/> with a short reason that names
    /// the JSON path.
    /// </returns>
    public StructuredOutputResult Validate(string output) => Validate(output, new NormalizationWork(OutputOptions));

    internal StructuredOutputResult Validate(string output, NormalizationWork work, int maxRawBytes = 8 * SchemaNode.MaxSerializedBytes)
    {
        // UTF-8 takes at least one byte per UTF-16 code unit. Reject obvious excess before scanning the string.
        if (output.Length > maxRawBytes || Encoding.UTF8.GetByteCount(output) > maxRawBytes)
        {
            return new StructuredOutputResult.Invalid($"$: raw output is larger than {maxRawBytes} UTF-8 bytes");
        }

        try
        {
            return ValidateCore(output, work);
        }
        catch (WorkLimitException ex)
        {
            return new StructuredOutputResult.Invalid("$: " + ex.Message);
        }
    }

    private StructuredOutputResult ValidateCore(string output, NormalizationWork work)
    {
        const string NotAnObject = "output must be a JSON object";
        var tooLarge = new StructuredOutputResult.Invalid($"output is larger than {SchemaNode.MaxSerializedBytes} bytes");
        JsonNode? parsed;
        try
        {
            // The raw byte cap bounds the work of trimming, transcoding and both parser passes.
            var text = StripFence(output.AsSpan());
            var utf8 = new byte[StrictUtf8.GetByteCount(text)];
            StrictUtf8.GetBytes(text, utf8);
            if (CompactSizeExceedsLimit(utf8, out var root))
            {
                return root == JsonTokenType.StartObject ? tooLarge : new StructuredOutputResult.Invalid(NotAnObject);
            }

            parsed = StrictJsonData.ToCanonical(JsonNode.Parse(utf8));
        }
        catch (Exception ex) when (ex is JsonException or NachosValidationException or EncoderFallbackException)
        {
            return new StructuredOutputResult.Invalid("output is not a valid JSON document");
        }

        if (parsed is not JsonObject)
        {
            return new StructuredOutputResult.Invalid(NotAnObject);
        }

        var budget = new NormalizationBudget(SchemaNode.MaxSerializedBytes, work);
        if (!budget.TryCharge(work.SizeOf(parsed)))
        {
            return tooLarge;
        }

        var violation = _root.Conform(parsed, budget, out var normalized);
        if (violation is not null)
        {
            return new StructuredOutputResult.Invalid(violation.Reason);
        }

        // The budget bounds the work; this is the exact check of what is returned.
        var content = work.Serialize(normalized);
        return Encoding.UTF8.GetByteCount(content) > SchemaNode.MaxSerializedBytes
            ? tooLarge
            : new StructuredOutputResult.Valid(content);
    }

    private static bool CompactSizeExceedsLimit(ReadOnlySpan<byte> utf8, out JsonTokenType root)
    {
        var reader = new Utf8JsonReader(utf8);
        reader.Read();
        root = reader.TokenType;
        var size = 0;
        var previousEnd = 0;
        do
        {
            // Between tokens the reader skips only whitespace and a possible comma.
            // For a property name it also consumes the colon (and any space before it).
            var start = (int)reader.TokenStartIndex;
            if (utf8[previousEnd..start].Contains((byte)','))
            {
                size++;
            }

            size += reader.TokenType switch
            {
                JsonTokenType.PropertyName => reader.ValueSpan.Length + 3, // quotes and colon
                JsonTokenType.String => reader.ValueSpan.Length + 2, // quotes
                JsonTokenType.StartObject or JsonTokenType.EndObject or JsonTokenType.StartArray or JsonTokenType.EndArray => 1,
                _ => reader.ValueSpan.Length,
            };
            previousEnd = (int)reader.BytesConsumed;
        }
        while (reader.Read()); // Finish reading even if oversized so a malformed tail still reports a JSON error.

        return size > SchemaNode.MaxSerializedBytes;
    }

    /// <summary>
    /// The smallest instance of the schema: required properties only, each the first valid candidate. If no candidate
    /// validates (an unsatisfiable schema, or one whose valid instances are all outside the bounded search) the
    /// first candidate is returned. Work exhaustion also returns the first choice, without further search.
    /// As for any model answer, <see cref="Validate(string)"/> decides whether the result is usable.
    /// </summary>
    public JsonObject MinimalInstance() => MinimalInstance(new NormalizationWork(OutputOptions));

    internal JsonObject MinimalInstance(NormalizationWork work)
    {
        var search = new SchemaNode.Search(work);
        try
        {
            var candidate = _root.Candidates(search, root: true)[0];
            return (JsonObject)work.Clone(candidate)!;
        }
        catch (WorkLimitException)
        {
            return _root.FirstRootCandidate(search);
        }
    }

    private static ReadOnlySpan<char> StripFence(ReadOnlySpan<char> output)
    {
        var text = output.Trim();
        if (text.Length < 6 || !text.StartsWith("```", StringComparison.Ordinal) || !text.EndsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        var inner = text[3..^3];
        var tag = 0;
        while (tag < inner.Length && (char.IsAsciiLetterOrDigit(inner[tag]) || inner[tag] is '-' or '_' or '+' or '.'))
        {
            tag++;
        }

        return inner[tag..].Trim();
    }

    private static RequestValidationException Reject(IReadOnlyList<object> location, string message, string type = "value_error") =>
        new([new ValidationError(location, message, type)]);

    private static object[] At(IReadOnlyList<object> path, params object[] more) => [.. path, .. more];

    private static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>Turns the (canonical) document into a <see cref="SchemaNode"/> tree, inlining references.</summary>
    private sealed class Parser(JsonObject document, NormalizationWork work, Func<long, long>? defaultAllowance)
    {
        private static readonly string[] ReferenceSiblings = ["type", "properties", "required", "items", "enum", "const", "anyOf", "oneOf", .. SchemaNode.HintKeywords];

        private static readonly HashSet<string> AllowedKeywords = new(StringComparer.Ordinal)
        {
            "$ref", "$defs", "definitions", "description", "default", "additionalProperties",
            "title", "examples", "$comment", "$schema", "$id", "deprecated", "readOnly", "writeOnly",
            "discriminator", "example", "contentMediaType", "contentEncoding",
        };

        private readonly Dictionary<string, Resolution> _resolutions = new(StringComparer.Ordinal);
        private readonly List<Resolution> _active = [];
        private readonly NormalizationWork _work = work;
        private readonly HashSet<JsonObject> _checkedKeywords = new(ReferenceEqualityComparer.Instance);
        private int _nodes;
        private int _steps;

        // A lower bound of the expanded schema's serialized size, charged before a payload is cloned or inlined again.
        // It counts only what is certain to be written (strings, enum and default values, hints, names), so a schema
        // within the limit is never rejected by it; Serialize makes the exact check on the finished form.
        private long _bytes;

        public SchemaNode ParseRoot()
        {
            var root = ParseNode(document, Location, 1);
            if (root.Types is not ["object"])
            {
                throw Reject(At(Location, "type"), "the schema must have type \"object\"");
            }

            return root;
        }

        private SchemaNode ParseNode(JsonNode? json, IReadOnlyList<object> path, int depth, bool descriptionReplaced = false, bool defaultReplaced = false)
        {
            _work.Visit();
            if (json is not JsonObject schema)
            {
                throw Reject(path, "a schema must be a JSON object");
            }

            RejectUnsupported(schema, path);
            if (schema.TryGetPropertyValue("$ref", out var reference))
            {
                return ParseReference(schema, reference, path, depth);
            }

            if (depth > MaxDepth)
            {
                throw Reject(path, $"schemas nested deeper than {MaxDepth} levels are not supported", "unsupported");
            }

            if (++_nodes > MaxNodes)
            {
                throw Reject(path, $"schemas with more than {MaxNodes} nodes are not supported", "unsupported");
            }

            // What the schema itself writes is charged, before its children are parsed, but a description the caller is
            // about to replace is not part of the expanded form and is neither charged nor kept.
            var facts = FactsOf(schema, path);
            Charge(facts.PayloadBytes + (descriptionReplaced ? 0 : facts.DescriptionBytes));
            var properties = ParseProperties(schema, path, depth);
            var items = ParseItems(schema, path, depth);
            var anyOf = ParseUnion(schema, "anyOf", path, depth);
            var oneOf = ParseUnion(schema, "oneOf", path, depth);
            var node = new SchemaNode
            {
                Types = facts.Types,
                Description = descriptionReplaced ? null : facts.Description,
                Properties = properties,
                Required = facts.Required,
                Items = items,
                EnumValues = facts.EnumValues,
                Constant = facts.Constant,
                AnyOf = anyOf,
                OneOf = oneOf,
                // Null cannot acquire defaults. Resolve its priority bottom-up so an exhausted search
                // need not try any union alternatives to choose between null and a typed value.
                AdmitsNull = (facts.Types.Count == 0 || facts.Types.Contains("null")) &&
                    facts.EnumValues?.IncludesNull != false && facts.Constant?.IncludesNull != false &&
                    (anyOf is null || anyOf.Any(branch => branch.AdmitsNull)) &&
                    (oneOf is null || oneOf.Count(branch => branch.AdmitsNull) == 1),
                Hints = facts.Hints,
            };

            if (!schema.TryGetPropertyValue("default", out var value))
            {
                return node;
            }

            if (!defaultReplaced)
            {
                return WithDefault(node, value, path);
            }

            // A default that is replaced is still checked (once), but it is not part of the expanded form.
            if (!facts.ReplacedDefaultChecked)
            {
                NormalizeAloneDefault(node, value, path);
                facts.ReplacedDefaultChecked = true;
            }

            return node;
        }

        /// <summary>
        /// What one canonical schema object says about itself apart from its child schemas, read and validated once however
        /// often the object is parsed again as an inlined reference target. Shared, never mutated.
        /// </summary>
        private sealed class Facts
        {
            public required List<string> Types { get; init; }

            public required string? Description { get; init; }

            public required IReadOnlyList<string> Required { get; init; }

            public required ScalarSet? EnumValues { get; init; }

            public required ScalarSet? Constant { get; init; }

            public required IReadOnlyList<KeyValuePair<string, JsonNode?>> Hints { get; init; }

            /// <summary>What these facts add to the expanded form beyond the description: enum, hints, property and required names.</summary>
            public required long PayloadBytes { get; init; }

            public required long DescriptionBytes { get; init; }

            public bool ReplacedDefaultChecked { get; set; }
        }

        private readonly Dictionary<JsonObject, Facts> _facts = new(ReferenceEqualityComparer.Instance);

        private Facts FactsOf(JsonObject schema, IReadOnlyList<object> path)
        {
            if (_facts.TryGetValue(schema, out var known))
            {
                return known;
            }

            var types = ParseTypes(schema, path);
            var description = ParseDescription(schema, path);
            var required = ParseRequired(schema, path);
            var enumValues = ParseValues(schema, "enum", path);
            var constant = ParseValues(schema, "const", path);
            var hints = SchemaNode.HintKeywords
                .Where(schema.ContainsKey)
                .Select(keyword => new KeyValuePair<string, JsonNode?>(keyword, _work.Clone(schema[keyword])))
                .ToList();

            var payload = required.Sum(StringSize) + hints.Sum(hint => _work.SizeOf(hint.Value));
            if (enumValues is not null)
            {
                payload += enumValues.Values.Sum(_work.SizeOf) + 2;
            }

            if (constant is not null)
            {
                payload += _work.SizeOf(constant.Values[0]);
            }

            if (schema["properties"] is JsonObject properties)
            {
                payload += properties.Sum(property => StringSize(property.Key));
            }

            var facts = new Facts
            {
                Types = types,
                Description = description,
                Required = required,
                EnumValues = enumValues,
                Constant = constant,
                Hints = hints,
                PayloadBytes = payload,
                DescriptionBytes = description is null ? 0 : StringSize(description),
            };
            _facts[schema] = facts;
            return facts;
        }

        private void Charge(long bytes)
        {
            _bytes += bytes;
            if (_bytes > MaxSchemaBytes)
            {
                throw Reject(Location, $"the schema is larger than {MaxSchemaBytes} bytes once references are inlined", "unsupported");
            }
        }

        /// <summary>The serialized size of a string including its quotes (the default encoder, as <see cref="ModelSchema"/> uses).</summary>
        private long StringSize(string text)
        {
            _work.Visit(text);
            return JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length + 2L;
        }

        private void RejectUnsupported(JsonObject schema, IReadOnlyList<object> path)
        {
            if (!_checkedKeywords.Add(schema))
            {
                return;
            }

            foreach (var (key, _) in schema)
            {
                _work.Visit(key);
                if (!AllowedKeywords.Contains(key) && !ReferenceSiblings.Contains(key) && !key.StartsWith("x-", StringComparison.Ordinal))
                {
                    throw RequestValidationException.Unsupported(At(path, key));
                }
            }

            if (!schema.TryGetPropertyValue("additionalProperties", out var value))
            {
                return;
            }

            if (value is JsonObject)
            {
                throw RequestValidationException.Unsupported(At(path, "additionalProperties"));
            }

            if (value is not JsonValue flag || flag.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Reject(At(path, "additionalProperties"), "additionalProperties must be a boolean");
            }
        }

        private static void RejectReferenceSiblings(JsonObject schema, IReadOnlyList<object> path)
        {
            foreach (var key in ReferenceSiblings)
            {
                if (schema.ContainsKey(key))
                {
                    throw Reject(At(path, key), key + " cannot be combined with $ref; put it in the referenced definition", "unsupported");
                }
            }
        }

        /// <summary>
        /// A <c>$ref</c> resolved once: the definition it names, followed through any definitions that are themselves
        /// only a reference (aliases), with what those aliases add. It is shared by every use of the same reference.
        /// </summary>
        private sealed class Resolution
        {
            public required string Text { get; init; }

            /// <summary>The terminal (non-alias) definition, as <c>$defs/Name</c>; two references with the same key are the same schema.</summary>
            public required string Key { get; init; }

            public required JsonNode? Target { get; init; }

            public required IReadOnlyList<object> TargetPath { get; init; }

            /// <summary>The alias this reference names, or null when it names the terminal definition itself.</summary>
            public JsonObject? Alias { get; init; }

            public IReadOnlyList<object> AliasPath { get; init; } = [];

            /// <summary>The reference this alias points to, or null at the terminal definition.</summary>
            public Resolution? Next { get; init; }

            /// <summary>The nearest alias description (the one that wins), if any.</summary>
            public string? Description { get; init; }

            /// <summary>The nearest alias default (the one that wins), if any.</summary>
            public bool HasDefault { get; init; }

            public JsonNode? DefaultValue { get; init; }

            public IReadOnlyList<object> DefaultPath { get; init; } = [];

            /// <summary>Whether the defaults of this alias and those beyond it have been checked against the target.</summary>
            public bool Validated { get; set; }

            public IEnumerable<string> Texts()
            {
                for (var current = this; current is not null; current = current.Next)
                {
                    yield return current.Text;
                }
            }
        }

        private SchemaNode ParseReference(JsonObject schema, JsonNode? reference, IReadOnlyList<object> path, int depth)
        {
            RejectReferenceSiblings(schema, path);
            var referencePath = At(path, "$ref");
            var resolution = Resolve(AsString(reference) ?? throw Reject(referencePath, "$ref must be a string"), referencePath);

            var cycleStart = _active.FindIndex(active => active.Key == resolution.Key);
            if (cycleStart >= 0)
            {
                var chain = _active.Skip(cycleStart).SelectMany(active => active.Texts());
                throw Reject(referencePath, "recursive $ref is not supported: " + Describe(chain, resolution.Text), "unsupported");
            }

            _active.Add(resolution);
            SchemaNode node;
            var description = ParseDescription(schema, path) ?? resolution.Description;
            var hasUseDefault = schema.TryGetPropertyValue("default", out var useDefault);
            try
            {
                // The effective description and default are settled first, so the target's own are not charged or copied.
                node = ParseNode(resolution.Target, resolution.TargetPath, depth, description is not null, hasUseDefault || resolution.HasDefault);
            }
            finally
            {
                _active.RemoveAt(_active.Count - 1);
            }

            CheckAliasDefaults(resolution, node);
            if (description is not null)
            {
                Charge(StringSize(description));
                node = node with { Description = description };
            }

            if (hasUseDefault)
            {
                return WithDefault(node, useDefault, path);
            }

            return resolution.HasDefault ? WithDefault(node, resolution.DefaultValue, resolution.DefaultPath) : node;
        }

        /// <summary>
        /// Follows <paramref name="text"/> through alias definitions in a loop, not by recursion, so a long flat chain
        /// costs neither stack nor depth. Every hop is cached, so a chain is walked once however often it is used,
        /// and the walk is bounded by <see cref="MaxResolutionSteps"/>.
        /// </summary>
        private Resolution Resolve(string text, IReadOnlyList<object> referencePath)
        {
            _work.Visit(text);
            if (_resolutions.TryGetValue(text, out var known))
            {
                return known;
            }

            var hops = new List<(string Text, string Key, JsonObject? Alias, IReadOnlyList<object> Path, JsonNode? Target)>();
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            Resolution? tail;
            var current = text;
            var currentPath = referencePath;
            while (true)
            {
                _work.Visit(current);
                if (_resolutions.TryGetValue(current, out tail))
                {
                    break;
                }

                if (seen.TryGetValue(current, out var start))
                {
                    throw Reject(currentPath, "recursive $ref is not supported: " + Describe(hops.Skip(start).Select(hop => hop.Text), current), "unsupported");
                }

                if (++_steps > MaxResolutionSteps)
                {
                    throw Reject(currentPath, $"following more than {MaxResolutionSteps} definitions to resolve $ref is not supported", "unsupported");
                }

                var (container, name) = SplitReference(current) ?? throw RequestValidationException.Unsupported(currentPath);
                if (document[container] is not JsonObject definitions || !definitions.TryGetPropertyValue(name, out var target))
                {
                    throw Reject(currentPath, $"{current} does not name a definition");
                }

                var targetPath = At(Location, container, name);
                seen[current] = hops.Count;
                if (target is not JsonObject alias || !alias.TryGetPropertyValue("$ref", out var next))
                {
                    hops.Add((current, container + "/" + name, null, targetPath, target));
                    break;
                }

                RejectUnsupported(alias, targetPath);
                RejectReferenceSiblings(alias, targetPath);
                hops.Add((current, container + "/" + name, alias, targetPath, target));
                currentPath = At(targetPath, "$ref");
                current = AsString(next) ?? throw Reject(currentPath, "$ref must be a string");
            }

            // Built from the end of the chain back, so each hop sees what lies beyond it.
            var resolved = tail;
            for (var i = hops.Count - 1; i >= 0; i--)
            {
                var (hopText, key, alias, path, target) = hops[i];
                if (alias is null)
                {
                    resolved = new Resolution { Text = hopText, Key = key, Target = target, TargetPath = path };
                }
                else
                {
                    var beyond = resolved!;
                    var hasDefault = alias.TryGetPropertyValue("default", out var defaultValue);
                    resolved = new Resolution
                    {
                        Text = hopText,
                        Key = beyond.Key,
                        Target = beyond.Target,
                        TargetPath = beyond.TargetPath,
                        Alias = alias,
                        AliasPath = path,
                        Next = beyond,
                        Description = ParseDescription(alias, path) ?? beyond.Description,
                        HasDefault = hasDefault || beyond.HasDefault,
                        DefaultValue = hasDefault ? defaultValue : beyond.DefaultValue,
                        DefaultPath = hasDefault ? path : beyond.DefaultPath,
                    };
                }

                _resolutions[hopText] = resolved;
            }

            return resolved!;
        }

        /// <summary>Checks, once per alias, that its default (even a shadowed one) suits the definition it ends at; innermost first.</summary>
        private void CheckAliasDefaults(Resolution resolution, SchemaNode node)
        {
            var pending = new List<Resolution>();
            for (var current = resolution; current is not null && !current.Validated; current = current.Next)
            {
                current.Validated = true;
                pending.Add(current);
            }

            for (var i = pending.Count - 1; i >= 0; i--)
            {
                if (pending[i].Alias is { } alias && alias.TryGetPropertyValue("default", out var value))
                {
                    NormalizeAloneDefault(node, value, pending[i].AliasPath);
                }
            }
        }

        /// <summary>A reference chain as texts joined by arrows, shortened when very long, closing on <paramref name="closing"/>.</summary>
        private static string Describe(IEnumerable<string> chain, string closing)
        {
            const int Shown = 10;
            var head = chain.Take(Shown + 1).ToList();
            return string.Join(" -> ", head.Take(Shown)) + (head.Count > Shown ? " -> ..." : string.Empty) + " -> " + closing;
        }

        /// <summary>Decode the URI fragment once, then split and unescape the two JSON Pointer tokens.</summary>
        private static (string Container, string Name)? SplitReference(string reference)
        {
            if (!reference.StartsWith('#'))
            {
                return null;
            }

            if (reference.Contains('%', StringComparison.Ordinal))
            {
                var bytes = StrictUtf8.GetBytes(reference);
                var written = 0;
                for (var i = 0; i < bytes.Length; i++)
                {
                    if (bytes[i] != '%')
                    {
                        bytes[written++] = bytes[i];
                        continue;
                    }

                    if (bytes.Length - i < 3 || !char.IsAsciiHexDigit((char)bytes[i + 1]) || !char.IsAsciiHexDigit((char)bytes[i + 2]))
                    {
                        return null;
                    }

                    bytes[written++] = (byte)((Uri.FromHex((char)bytes[i + 1]) << 4) | Uri.FromHex((char)bytes[i + 2]));
                    i += 2;
                }

                try
                {
                    reference = StrictUtf8.GetString(bytes, 0, written);
                }
                catch (DecoderFallbackException)
                {
                    return null;
                }
            }

            if (reference.Split('/', 3) is not ["#", "$defs" or "definitions", { Length: > 0 } token] parts
                || token.Contains('/', StringComparison.Ordinal))
            {
                return null;
            }

            for (var i = 0; i < token.Length; i++)
            {
                if (token[i] == '~' && (++i == token.Length || token[i] is not ('0' or '1')))
                {
                    return null;
                }
            }

            return (parts[1], token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
        }

        private SchemaNode WithDefault(SchemaNode node, JsonNode? value, IReadOnlyList<object> path)
        {
            // The normalized value (defaults filled in) is what is kept and written, so what it adds may use only the room
            // the schema has left.
            var source = _work.SizeOf(value);
            Charge(source);
            var normalized = NormalizeDefault(node, value, path, source, MaxSchemaBytes - _bytes, $"the schema is larger than {MaxSchemaBytes} bytes once references are inlined");
            Charge(_work.SizeOf(normalized) - source);
            // An unchanged default still belongs to the canonical document. Do not retain that entire tree.
            if (normalized?.Parent is not null)
            {
                normalized = _work.Copy(normalized) ?? throw Reject(Location, NormalizationWork.Overflow().Message, "unsupported");
            }

            return node with { HasDefault = true, Default = normalized };
        }

        /// <summary>Checks a default that is not written (one that is replaced or shadowed): its normalized form alone must fit the limit.</summary>
        private void NormalizeAloneDefault(SchemaNode node, JsonNode? value, IReadOnlyList<object> path)
        {
            var source = _work.SizeOf(value);
            NormalizeDefault(node, value, path, source, MaxSchemaBytes - source, $"a default is larger than {MaxSchemaBytes} bytes once its defaults are filled in");
        }

        /// <summary>
        /// Normalizes a default, refusing at the root with <paramref name="tooLarge"/> before what its defaults add passes
        /// <paramref name="room"/> bytes.
        /// </summary>
        private JsonNode? NormalizeDefault(
            SchemaNode node, JsonNode? value, IReadOnlyList<object> path, long source, long room, string tooLarge)
        {
            if (defaultAllowance is null)
            {
                return Conform();
            }

            return _work.WithAllowance(defaultAllowance(source), Conform);

            JsonNode? Conform() => node.Conform(value, new NormalizationBudget(room, _work, tooLarge), out var normalized) switch
            {
                null => normalized,
                { TooLarge: true } overflow => throw Reject(Location, overflow.Message, "unsupported"),
                var violation => throw Reject(At(path, "default"), "the default does not satisfy its schema: " + violation.Reason),
            };
        }

        private static List<string> ParseTypes(JsonObject schema, IReadOnlyList<object> path)
        {
            if (!schema.TryGetPropertyValue("type", out var type))
            {
                return [];
            }

            var names = new List<string>();
            if (type is JsonArray array)
            {
                names.AddRange(array.Select(AsString).OfType<string>());
                if (names.Count != array.Count)
                {
                    names.Clear();
                }
            }
            else if (AsString(type) is { } single)
            {
                names.Add(single);
            }

            return names.Count > 0 && names.All(name => SchemaNode.TypeNames.Contains(name))
                ? names.Distinct(StringComparer.Ordinal).ToList()
                : throw Reject(At(path, "type"), "type must be one of " + string.Join(", ", SchemaNode.TypeNames) + ", or a non-empty list of them");
        }

        private static string? ParseDescription(JsonObject schema, IReadOnlyList<object> path)
        {
            if (!schema.TryGetPropertyValue("description", out var description))
            {
                return null;
            }

            return AsString(description) ?? throw Reject(At(path, "description"), "description must be a string");
        }

        private OrderedDictionary<string, SchemaNode> ParseProperties(JsonObject schema, IReadOnlyList<object> path, int depth)
        {
            var result = new OrderedDictionary<string, SchemaNode>();
            if (!schema.TryGetPropertyValue("properties", out var properties))
            {
                return result;
            }

            if (properties is not JsonObject declared)
            {
                throw Reject(At(path, "properties"), "properties must be an object of schemas");
            }

            foreach (var (name, child) in declared)
            {
                result[name] = ParseNode(child, At(path, "properties", name), depth + 1);
            }

            return result;
        }

        private static List<string> ParseRequired(JsonObject schema, IReadOnlyList<object> path)
        {
            if (!schema.TryGetPropertyValue("required", out var required))
            {
                return [];
            }

            if (required is not JsonArray array || array.Any(name => AsString(name) is null))
            {
                throw Reject(At(path, "required"), "required must be a list of property names");
            }

            return array.Select(name => AsString(name)!).Distinct(StringComparer.Ordinal).ToList();
        }

        private SchemaNode? ParseItems(JsonObject schema, IReadOnlyList<object> path, int depth)
        {
            if (!schema.TryGetPropertyValue("items", out var items))
            {
                return null;
            }

            return items is JsonObject
                ? ParseNode(items, At(path, "items"), depth + 1)
                : throw Reject(At(path, "items"), "items must be a single schema");
        }

        private ScalarSet? ParseValues(JsonObject schema, string keyword, IReadOnlyList<object> path)
        {
            if (!schema.TryGetPropertyValue(keyword, out var value))
            {
                return null;
            }

            if (keyword == "enum" && value is not JsonArray)
            {
                throw Reject(At(path, "enum"), "enum must be a list of strings, integers, booleans or null");
            }

            var members = new List<JsonNode?>();
            var keys = new HashSet<ScalarKey>();
            IEnumerable<JsonNode?> values = keyword == "enum" ? value!.AsArray() : new[] { value };
            foreach (var member in values)
            {
                if (ScalarKey.Create(member, _work) is not { } key)
                {
                    throw Reject(keyword == "enum" ? At(path, keyword, members.Count) : At(path, keyword), ScalarKey.ExponentError);
                }

                if (key.Kind is JsonValueKind.Array or JsonValueKind.Object || key.Scale < 0)
                {
                    throw Reject(At(path, keyword), keyword + " supports only strings, integers, booleans or null");
                }

                _work.Visit(key.Text);
                keys.Add(key);
                members.Add(_work.Clone(member));
            }

            return new ScalarSet(members, keys);
        }

        private List<SchemaNode>? ParseUnion(JsonObject schema, string keyword, IReadOnlyList<object> path, int depth)
        {
            if (!schema.TryGetPropertyValue(keyword, out var branches))
            {
                return null;
            }

            if (branches is not JsonArray { Count: > 0 } array)
            {
                throw Reject(At(path, keyword), keyword + " must be a non-empty list of schemas");
            }

            return array.Select((branch, index) => ParseNode(branch, At(path, keyword, index), depth + 1)).ToList();
        }
    }
}
