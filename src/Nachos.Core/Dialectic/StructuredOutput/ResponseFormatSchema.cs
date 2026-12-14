using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Json;

namespace Nachos.Core.Dialectic.StructuredOutput;

/// <summary>
/// A client-supplied <c>response_format</c> JSON schema, restricted to the subset Nachos can both send to a model and
/// enforce on its output: typed scalars, objects with properties, arrays with items, enums, <c>anyOf</c>/<c>oneOf</c>,
/// type lists, <c>required</c>, <c>default</c>, <c>description</c> and non-recursive local <c>$ref</c>s. Parsing
/// rejects the keywords it knows it cannot honour (<c>allOf</c>, <c>not</c>, <c>if</c>/<c>then</c>/<c>else</c>,
/// <c>patternProperties</c>, schema-valued <c>additionalProperties</c>, remote or non-definition references) and
/// malformed uses of the keywords it supports with a 422. Keywords it does not recognise at all (<c>title</c>,
/// <c>$schema</c>, <c>examples</c>, a boolean <c>additionalProperties</c>, ...) are ignored: they are neither enforced nor
/// forwarded in <see cref="ModelSchema"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Limits.</b> The root is depth 1 and at most 20 levels and 500 nodes are accepted, both measured on the tree after
/// references are inlined and enforced while inlining, so a small document cannot expand into a huge one. The
/// expanded <see cref="ModelSchema"/> is also capped at 1,048,576 UTF-8 bytes and 64 JSON levels (defaults and hints
/// are arbitrary JSON and count); the size is charged while inlining, before a repeated payload is copied again.
/// Defaults are written normalized, and filling in their own defaults is charged before each copy, so it stops at the
/// cap; a replaced or shadowed default is not written but must fit the cap alone once normalized.
/// Each parse also allows at most 8,388,608 UTF-8 bytes of normalization copies and default insertions, including
/// those discarded by failed union alternatives.
/// Following <c>$ref</c> chains of definitions that are themselves only references costs at most 50,000 steps, and
/// each chain is walked once per parse. Any of these is a 422 at <c>["body", "response_format"]</c> or at the
/// offending path.
/// </para>
/// <para>
/// <b>References.</b> Beside a <c>$ref</c> only <c>description</c>, <c>default</c> (which override the definition's) and
/// ignored keywords are allowed; a supported assertion or hint (<c>type</c>, <c>properties</c>, <c>enum</c>,
/// <c>minLength</c>, ...) there is rejected at its path rather than silently dropped.
/// </para>
/// <para>
/// <b>Omitted versus null.</b> A property that is absent from an output stays absent; one that is present as JSON null
/// is a null value. A property with a default takes it when absent, required or not. A null member of a union admits
/// an explicit null but never makes a property optional. Integral numbers (<c>1</c>, <c>1.0</c>, <c>1e2</c>) are
/// integers, so they match <c>integer</c> and <c>number</c> alike when unions are matched.
/// </para>
/// <para>
/// <b>Constraints.</b> <c>minLength</c>, <c>pattern</c>, <c>minimum</c> and the like are kept as hints in
/// <see cref="ModelSchema"/> and never enforced.
/// </para>
/// </remarks>
public sealed class ResponseFormatSchema
{
    private const int MaxDepth = 20;
    private const int MaxNodes = 500;
    private const int MaxReasonLength = 300;
    private const int MaxJsonDepth = 64;
    private const int MaxSchemaBytes = SchemaNode.MaxSerializedBytes;
    private const int MaxResolutionSteps = 50_000;

    private static readonly object[] Location = ["body", "response_format"];

    private static readonly JsonSerializerOptions OutputOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SchemaNode _root;

    private ResponseFormatSchema(SchemaNode root)
    {
        _root = root;
        ModelSchema = Serialize(root.ToJson());
    }

    /// <summary>
    /// The schema to send to the model: the normalized inline form, with references inlined, no definitions and
    /// constraint keywords kept as hints. Parsing it again yields the same schema and the same form.
    /// </summary>
    public JsonElement ModelSchema { get; }

    /// <summary>The final, exact check of the expanded schema's JSON depth and serialized size.</summary>
    private static JsonElement Serialize(JsonObject schema)
    {
        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(schema);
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
    public static ResponseFormatSchema Parse(JsonObject responseFormat)
    {
        JsonNode? canonical;
        try
        {
            canonical = StrictJsonData.ToCanonical(responseFormat);
        }
        catch (NachosValidationException ex)
        {
            throw Reject(Location, ex.Detail);
        }

        return new ResponseFormatSchema(new Parser(canonical!.AsObject()).ParseRoot());
    }

    /// <summary>
    /// Checks a model's text output: strips one surrounding code fence, parses it, applies defaults and validates it.
    /// The normalized output may take at most 1,048,576 UTF-8 bytes; filling in defaults stops as soon as it would pass
    /// that, so a short output cannot expand into a huge one. Each call also limits normalization copies and default
    /// insertions, including discarded alternatives, to 8,388,608 UTF-8 bytes.
    /// </summary>
    /// <returns>
    /// <see cref="StructuredOutputResult.Valid"/> with the exact normalized JSON that was validated (validating that
    /// text again returns it unchanged), or <see cref="StructuredOutputResult.Invalid"/> with a short reason that names
    /// the JSON path.
    /// </returns>
    public StructuredOutputResult Validate(string output)
    {
        JsonNode? parsed;
        try
        {
            parsed = StrictJsonData.ToCanonical(JsonNode.Parse(StripFence(output)));
        }
        catch (Exception ex) when (ex is JsonException or NachosValidationException)
        {
            return new StructuredOutputResult.Invalid("output is not a valid JSON document");
        }

        if (parsed is not JsonObject)
        {
            return new StructuredOutputResult.Invalid("output must be a JSON object");
        }

        var tooLarge = new StructuredOutputResult.Invalid($"output is larger than {SchemaNode.MaxSerializedBytes} bytes");
        var work = new NormalizationWork(OutputOptions);
        var budget = new NormalizationBudget(SchemaNode.MaxSerializedBytes, work);
        if (!budget.TryCharge(work.SizeOf(parsed)))
        {
            return tooLarge;
        }

        var violation = _root.Conform(parsed, budget, out var normalized);
        if (violation is not null)
        {
            var reason = violation.Reason;
            return new StructuredOutputResult.Invalid(reason.Length > MaxReasonLength ? reason[..MaxReasonLength] + "..." : reason);
        }

        // The budget bounds the work; this is the exact check of what is returned.
        var content = normalized!.ToJsonString(OutputOptions);
        return System.Text.Encoding.UTF8.GetByteCount(content) > SchemaNode.MaxSerializedBytes
            ? tooLarge
            : new StructuredOutputResult.Valid(content);
    }

    /// <summary>
    /// The smallest instance of the schema: required properties only, each the first valid candidate. If no candidate
    /// validates (an unsatisfiable schema, or one whose valid instances are all outside the bounded search) the
    /// first candidate is returned and <see cref="Validate"/> rejects it.
    /// </summary>
    public JsonObject MinimalInstance() =>
        _root.Candidates()[0]?.DeepClone() as JsonObject ?? new JsonObject();

    private static string StripFence(string output)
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
    private sealed class Parser(JsonObject document)
    {
        private static readonly string[] UnsupportedKeywords = ["allOf", "not", "if", "then", "else", "patternProperties"];

        private static readonly string[] ReferenceSiblings = ["type", "properties", "required", "items", "enum", "anyOf", "oneOf", .. SchemaNode.HintKeywords];

        private readonly Dictionary<string, Resolution> _resolutions = new(StringComparer.Ordinal);
        private readonly List<Resolution> _active = [];
        private readonly NormalizationWork _work = new();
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
            var node = new SchemaNode
            {
                Types = facts.Types,
                Description = descriptionReplaced ? null : facts.Description,
                Properties = ParseProperties(schema, path, depth),
                Required = facts.Required,
                Items = ParseItems(schema, path, depth),
                EnumValues = facts.EnumValues,
                AnyOf = ParseUnion(schema, "anyOf", path, depth),
                OneOf = ParseUnion(schema, "oneOf", path, depth),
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
            public required IReadOnlyList<string> Types { get; init; }

            public required string? Description { get; init; }

            public required IReadOnlyList<string> Required { get; init; }

            public required IReadOnlyList<JsonNode?>? EnumValues { get; init; }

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
            var enumValues = ParseEnum(schema, path);
            var hints = SchemaNode.HintKeywords
                .Where(schema.ContainsKey)
                .Select(keyword => new KeyValuePair<string, JsonNode?>(keyword, schema[keyword]?.DeepClone()))
                .ToList();

            var payload = required.Sum(StringSize) + hints.Sum(hint => ValueSize(hint.Value));
            if (enumValues is not null)
            {
                payload += enumValues.Sum(ValueSize) + 2;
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
        private static long StringSize(string text) => JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length + 2L;

        private static long ValueSize(JsonNode? value) => value is null ? 4 : System.Text.Encoding.UTF8.GetByteCount(value.ToJsonString());

        private static void RejectUnsupported(JsonObject schema, IReadOnlyList<object> path)
        {
            // Known keys are looked up, not the schema's keys scanned: a schema may carry any number of ignored ones.
            foreach (var key in UnsupportedKeywords)
            {
                if (schema.ContainsKey(key))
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

        /// <summary>Splits <c>#/$defs/Name</c> or <c>#/definitions/Name</c> (one decoded token), or null for any other form.</summary>
        private static (string Container, string Name)? SplitReference(string reference)
        {
            foreach (var container in new[] { "$defs", "definitions" })
            {
                var prefix = "#/" + container + "/";
                if (!reference.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var token = reference[prefix.Length..];
                return token.Length == 0 || token.Contains('/', StringComparison.Ordinal)
                    ? null
                    : (container, token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
            }

            return null;
        }

        private SchemaNode WithDefault(SchemaNode node, JsonNode? value, IReadOnlyList<object> path)
        {
            // The normalized value (defaults filled in) is what is kept and written, so what it adds may use only the room
            // the schema has left.
            var source = _work.SizeOf(value);
            Charge(source);
            var normalized = NormalizeDefault(node, value, path, MaxSchemaBytes - _bytes, $"the schema is larger than {MaxSchemaBytes} bytes once references are inlined");
            Charge(_work.SizeOf(normalized) - source);
            // An unchanged default still belongs to the canonical document. Do not retain that entire tree.
            if (normalized?.Parent is not null)
            {
                normalized = _work.Copy(normalized) ?? throw Reject(Location, NormalizationWork.Overflow().Message, "unsupported");
            }

            return node with { HasDefault = true, Default = normalized };
        }

        /// <summary>Checks a default that is not written (one that is replaced or shadowed): its normalized form alone must fit the limit.</summary>
        private void NormalizeAloneDefault(SchemaNode node, JsonNode? value, IReadOnlyList<object> path) =>
            NormalizeDefault(node, value, path, MaxSchemaBytes - _work.SizeOf(value), $"a default is larger than {MaxSchemaBytes} bytes once its defaults are filled in");

        /// <summary>
        /// Normalizes a default, refusing at the root with <paramref name="tooLarge"/> before what its defaults add passes
        /// <paramref name="room"/> bytes.
        /// </summary>
        private JsonNode? NormalizeDefault(SchemaNode node, JsonNode? value, IReadOnlyList<object> path, long room, string tooLarge) =>
            node.Conform(value, new NormalizationBudget(room, _work, tooLarge), out var normalized) switch
            {
                null => normalized,
                { TooLarge: true } overflow => throw Reject(Location, overflow.Message, "unsupported"),
                var violation => throw Reject(At(path, "default"), "the default does not satisfy its schema: " + violation.Reason),
            };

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

        private static List<JsonNode?>? ParseEnum(JsonObject schema, IReadOnlyList<object> path)
        {
            if (!schema.TryGetPropertyValue("enum", out var values))
            {
                return null;
            }

            if (values is not JsonArray array || !array.All(IsEnumMember))
            {
                throw Reject(At(path, "enum"), "enum must be a list of strings, integers, booleans or null");
            }

            return array.Select(member => member?.DeepClone()).ToList();
        }

        private static bool IsEnumMember(JsonNode? member) => member?.GetValueKind() switch
        {
            null or JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False or JsonValueKind.String => true,
            JsonValueKind.Number => SchemaNode.IsIntegral(member!),
            _ => false,
        };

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
