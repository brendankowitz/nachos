using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Core.Dialectic.StructuredOutput;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic.StructuredOutput;

public sealed class ResponseFormatSchemaTests
{
    private static readonly object[] Root = ["body", "response_format"];

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static ResponseFormatSchema Parse(string json) => ResponseFormatSchema.Parse(Obj(json));

    private static RequestValidationException Rejected(string json) =>
        Should.Throw<RequestValidationException>(() => Parse(json));

    [Theory]
    [InlineData("prefixItems")]
    [InlineData("contains")]
    [InlineData("propertyNames")]
    [InlineData("unevaluatedProperties")]
    [InlineData("unevaluatedItems")]
    [InlineData("dependentSchemas")]
    [InlineData("dependentRequired")]
    [InlineData("additionalItems")]
    [InlineData("minProperties")]
    [InlineData("maxProperties")]
    [InlineData("uniqueItems")]
    [InlineData("multipleOf")]
    [InlineData("exclusiveMinimum")]
    [InlineData("exclusiveMaximum")]
    [InlineData("minLength")]
    [InlineData("maxItems")]
    [InlineData("maximum")]
    [InlineData("x0")]
    [InlineData("X-note")]
    public void OutsideSubset_RejectedAtKeyword(string keyword)
    {
        var error = Rejected("{\"type\":\"object\",\"properties\":{\"a\":{\"" + keyword + "\":true}}}");
        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "properties", "a", keyword });
    }

    [Fact]
    public void Annotations_IgnoredWithoutInterpretingTheirContents()
    {
        var schema = Parse("""
            {"type":"object","title":"Example","examples":[{"contains":1}],"$comment":"ok","$schema":"schema",
             "$id":"example","deprecated":true,"readOnly":true,"writeOnly":false,"description":"kept"}
            """);
        schema.ModelSchema.GetRawText().ShouldBe("""{"type":"object","description":"kept"}""");
    }

    [Fact]
    public void ChatSchemaSource_CountsUtf8EvenForIgnoredTitle()
    {
        const string empty = """{"type":"object","title":""}""";
        var remaining = 256 * 1024 - empty.Length;
        var title = new string('é', remaining / 2) + new string('a', remaining % 2);
        var schema = new JsonObject { ["type"] = "object", ["title"] = title };

        ResponseFormatSchema.ParseForChat(schema).ModelSchema.GetRawText().ShouldBe("""{"type":"object"}""");

        schema["title"] = title + "a";
        var detail = Should.Throw<RequestValidationException>(() => ResponseFormatSchema.ParseForChat(schema))
            .Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Type.ShouldBe("unsupported");
    }

    [Fact]
    public void ChatAdmission_AcceptsCatalogNearTheSourceLimit()
    {
        var catalog = Catalog();
        var document = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["product"] = catalog },
        };
        Encoding.UTF8.GetByteCount(document.ToJsonString()).ShouldBeInRange(250 * 1024, 256 * 1024);

        var model = ResponseFormatSchema.ParseForChat(document).ModelSchema;

        model.GetProperty("properties").GetProperty("product").GetProperty("enum").GetArrayLength().ShouldBe(23_800);
    }

    [Fact]
    public void ChatAdmission_CapsRenderingARepeatedCatalog()
    {
        var document = Obj("""
            {"type":"object","properties":{
              "primary":{"$ref":"#/$defs/Product"},
              "secondary":{"$ref":"#/$defs/Product"},
              "replacement":{"$ref":"#/$defs/Product"},
              "accessory":{"$ref":"#/$defs/Product"}},"$defs":{}}
            """);
        document["$defs"]!["Product"] = Catalog();
        var work = new NormalizationWork();
        var initial = work.Remaining;
        var publicSchema = ResponseFormatSchema.Parse(document, work);
        var publicUnits = initial - work.Remaining;
        publicUnits.ShouldBeGreaterThan(16_777_216L);
        publicSchema.ModelSchema.GetProperty("properties").GetProperty("accessory").GetProperty("enum")
            .GetArrayLength().ShouldBe(23_800);

        var error = Should.Throw<RequestValidationException>(() => ResponseFormatSchema.ParseForChat(document))
            .Errors.ShouldHaveSingleItem();
        error.Loc.ShouldBe(Root);
        error.Type.ShouldBe("unsupported");
        error.Msg.ShouldBe("structured output work limit exceeded");
    }

    private static JsonObject Catalog() => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(Enumerable.Range(0, 23_800).Select(i => (JsonNode?)$"sku{i:D5}").ToArray()),
    };

    [Theory]
    [InlineData(2, 16_384)]
    [InlineData(255, 16_384)]
    [InlineData(256, 16_384)]
    [InlineData(257, 16_448)]
    public void ChatAdmission_DefaultAllowanceScalesAfterTheFloor(int bytes, long expected)
    {
        ResponseFormatSchema.AdmissionDefaultAllowance(bytes).ShouldBe(expected);
    }

    [Fact]
    public void ChatAdmission_DefaultAllowanceGuardsCopyingAnInsertedDefault()
    {
        var document = Obj("""{"type":"object","properties":{"status":{"type":"string","default":"ready"}},"default":{}}""");

        // The scalar default is valid. The object can also be validated with a fresh allowance,
        // but the smaller allowance cannot pay to clone the inserted string and finish checking.
        var error = Should.Throw<RequestValidationException>(() =>
            ResponseFormatSchema.ParseForChat(document, defaultAllowance: _ => 210)).Errors.ShouldHaveSingleItem();
        error.Loc.ShouldBe(Root);
        error.Type.ShouldBe("unsupported");
        error.Msg.ShouldBe("structured output work limit exceeded");

        var schema = ResponseFormatSchema.ParseForChat(document, defaultAllowance: _ => 512);
        schema.ModelSchema.GetProperty("default").GetProperty("status").GetString().ShouldBe("ready");
    }

    [Fact]
    public void ChatAdmission_AcceptsReusableDeliveryDefinitions()
    {
        var document = Obj("""
            {"type":"object","properties":{},"$defs":{"Delivery":{
              "type":"object","properties":{
                "mode":{"enum":["standard","express","pickup"],"default":"standard"},
                "notifications":{"type":"boolean","default":true}},
              "default":{},"description":"Delivery preferences for this location."}}}
            """);
        var properties = document["properties"]!.AsObject();
        for (var i = 0; i < 32; i++)
        {
            properties[$"location{i}"] = Obj("""{"$ref":"#/$defs/Delivery"}""");
        }

        var model = ResponseFormatSchema.ParseForChat(document).ModelSchema;
        model.GetProperty("properties").EnumerateObject().Count().ShouldBe(properties.Count);
        model.GetProperty("properties").GetProperty("location31").GetProperty("default").GetRawText()
            .ShouldBe("""{"mode":"standard","notifications":true}""");

        // A fresh allowance applies to each check, not once for all of the inlined defaults.
        ResponseFormatSchema.ParseForChat(document, defaultAllowance: _ => 1_024).ModelSchema.GetRawText()
            .ShouldBe(model.GetRawText());
    }

    [Fact]
    public void ReusedDefinition_ChargesAnAnnotationOnlyOnce()
    {
        var document = Obj("""
            {"type":"object","properties":{"shipping":{"$ref":"#/$defs/Address"}},
             "$defs":{"Address":{"type":"string"}}}
            """);
        var address = document["$defs"]!["Address"]!.AsObject();
        var shippingOnly = AnnotationCost();

        var properties = document["properties"]!.AsObject();
        properties["billing"] = Obj("""{"$ref":"#/$defs/Address"}""");
        properties["returns"] = Obj("""{"$ref":"#/$defs/Address"}""");

        shippingOnly.ShouldBeGreaterThan(0);
        AnnotationCost().ShouldBe(shippingOnly);

        long AnnotationCost()
        {
            var baseline = new NormalizationWork();
            var plain = ResponseFormatSchema.Parse(document, baseline);
            address["x-display-label"] = "Address";
            var annotated = new NormalizationWork();
            var schema = ResponseFormatSchema.Parse(document, annotated);
            address.Remove("x-display-label");
            schema.ModelSchema.GetRawText().ShouldBe(plain.ModelSchema.GetRawText());
            return baseline.Remaining - annotated.Remaining;
        }
    }

    [Fact]
    public void ChatAdmission_AcceptsAFullSetOfDocumentedFields()
    {
        var document = Obj("""{"type":"object","properties":{},"$defs":{"Field":{"type":"string"}}}""");
        var description = new string('a', 2_000);
        document["$defs"]!["Field"]!["description"] = description;
        var properties = document["properties"]!.AsObject();
        for (var i = 0; i < 499; i++)
        {
            properties[$"field{i}"] = Obj("""{"$ref":"#/$defs/Field"}""");
        }

        var model = ResponseFormatSchema.ParseForChat(document).ModelSchema.GetProperty("properties");
        model.EnumerateObject().Count().ShouldBe(499);
        model.GetProperty("field498").GetProperty("description").GetString().ShouldBe(description);
    }

    [Fact]
    public void ChatAdmission_AcceptsRepeatedGroupsOfDocumentedFields()
    {
        var document = Obj("""
            {"type":"object","properties":{},"$defs":{
              "Group":{"type":"object","properties":{}},
              "Field":{"type":"string"}}}
            """);
        var definitions = document["$defs"]!.AsObject();
        var description = new string('a', 700);
        definitions["Field"]!["description"] = description;
        var fields = definitions["Group"]!["properties"]!.AsObject();
        for (var i = 0; i < 22; i++)
        {
            fields[$"field{i}"] = Obj("""{"$ref":"#/$defs/Field"}""");
        }

        var groups = document["properties"]!.AsObject();
        for (var i = 0; i < 21; i++)
        {
            groups[$"group{i}"] = Obj("""{"$ref":"#/$defs/Group"}""");
        }

        var model = ResponseFormatSchema.ParseForChat(document).ModelSchema.GetProperty("properties");
        model.EnumerateObject().Count().ShouldBe(21);
        var expandedFields = model.GetProperty("group20").GetProperty("properties");
        expandedFields.EnumerateObject().Count().ShouldBe(22);
        expandedFields.GetProperty("field21").GetProperty("description").GetString().ShouldBe(description);
    }

    [Fact]
    public void ChatAdmission_LargeDescriptionFitsTheSourceWorkAllowance()
    {
        var description = new string('a', 250 * 1024);
        var schema = ResponseFormatSchema.ParseForChat(new JsonObject { ["type"] = "object", ["description"] = description });

        schema.ModelSchema.GetProperty("description").GetString().ShouldBe(description);
    }

    [Fact]
    public void OpenApiAnnotations_IgnoredAtSchemaAndRefSitesButNotAsPropertyNames()
    {
        var schema = Parse("""
            {"type":"object","example":{"contains":1},"x-note":{"$ref":"ignored"},"discriminator":{"propertyName":"absent"},
             "properties":{"x-data":{"$ref":"#/$defs/Data","x-extra":true,"example":"other"}},
             "$defs":{"Data":{"type":"string","contentMediaType":"application/json","contentEncoding":"base64"}}}
            """);

        schema.ModelSchema.GetRawText().ShouldBe("""{"type":"object","properties":{"x-data":{"type":"string"}}}""");
        schema.Validate("""{"x-data":"plain text"}""").ShouldBeOfType<StructuredOutputResult.Valid>();
        schema.Validate("""{"x-data":1}""").ShouldBeOfType<StructuredOutputResult.Invalid>();
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Const_UsesEnumMemberSubset(string value)
    {
        var error = Rejected("{\"type\":\"object\",\"properties\":{\"p\":{\"const\":" + value + "}}}");
        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "properties", "p", "const" });
    }

    [Fact]
    public void Ref_DecodesFragmentOnceBeforePointerTokens()
    {
        var schema = Parse("""
            {"type":"object","properties":{"x":{"$ref":"#%2F%24defs/a%7E1b%20%C3%A9+%2520"}},
             "$defs":{"a/b é+%20":{"type":"string"}}}
            """);
        schema.ModelSchema.GetProperty("properties").GetProperty("x").GetProperty("type").GetString().ShouldBe("string");
    }

    [Theory]
    [InlineData("a%")]
    [InlineData("a%GG")]
    [InlineData(@"a%1\u0000")]
    [InlineData("%C3%28")]
    [InlineData("a%2Fb")]
    [InlineData("a~")]
    [InlineData("a~2")]
    public void Ref_BadEscapesDoNotResolveLiterally(string token)
    {
        var error = Rejected("{\"type\":\"object\",\"properties\":{\"x\":{\"$ref\":\"#/$defs/" + token
            + "\"}},\"$defs\":{\"" + token + "\":{}}}");
        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "properties", "x", "$ref" });
    }

    [Fact]
    public void Enum_UnsupportedExponent_IsLocated()
    {
        var error = Rejected("""{"type":"object","properties":{"p":{"enum":[1e123456789012345678901234567890123456789]}}}""");
        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(new object[] { "body", "response_format", "properties", "p", "enum", 0 });
        detail.Msg.ShouldContain("exponent");
    }

    [Fact]
    public void Parse_SharesWorkAcrossDefaultChecksAndRendering()
    {
        var input = Obj("""{"type":"object","properties":{"a":{"default":1},"b":{"default":2}}}""");
        var work = new NormalizationWork(allowance: 10_000);
        ResponseFormatSchema.Parse(input, work);
        var cost = 10_000 - work.Remaining;
        var shortByOne = new NormalizationWork(allowance: cost - 1);
        var error = Should.Throw<RequestValidationException>(() => ResponseFormatSchema.Parse(input, shortByOne));
        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
        error.Errors[0].Msg.ShouldContain("work");
    }

    /// <summary>A chain of <paramref name="levels"/> schema nodes: the root, then one nested property per level.</summary>
    private static string Chain(int levels)
    {
        var sb = new StringBuilder();
        for (var i = 1; i < levels; i++)
            sb.Append("{\"type\":\"object\",\"properties\":{\"p\":");
        sb.Append("{\"type\":\"object\"}");
        for (var i = 1; i < levels; i++)
            sb.Append("}}");
        return sb.ToString();
    }

    /// <summary>A root with <paramref name="nodes"/> - 1 scalar properties, so <paramref name="nodes"/> nodes in all.</summary>
    private static string Wide(int nodes)
    {
        var properties = string.Join(",", Enumerable.Range(0, nodes - 1).Select(i => "\"p" + i + "\":{\"type\":\"string\"}"));
        return "{\"type\":\"object\",\"properties\":{" + properties + "}}";
    }

    /// <summary>Definitions D0..D(levels-1) each referencing the next twice; the last is a string.</summary>
    private static string FanOut(int levels)
    {
        var defs = new StringBuilder();
        for (var i = 0; i < levels; i++)
        {
            var next = "{\"$ref\":\"#/$defs/D" + (i + 1) + "\"}";
            defs.Append("\"D" + i + "\":{\"type\":\"object\",\"properties\":{\"a\":" + next + ",\"b\":" + next + "}},");
        }

        defs.Append("\"D" + levels + "\":{\"type\":\"string\"}");
        return "{\"type\":\"object\",\"properties\":{\"x\":{\"$ref\":\"#/$defs/D0\"}},\"$defs\":{" + defs + "}}";
    }

    /// <summary>Definitions D0..D(definitions-1), each holding one property that references the next; the last is a string.</summary>
    private static string RefChain(int definitions)
    {
        var defs = new StringBuilder();
        for (var i = 0; i < definitions; i++)
            defs.Append("\"D" + i + "\":{\"type\":\"object\",\"properties\":{\"n\":{\"$ref\":\"#/$defs/D" + (i + 1) + "\"}}},");

        defs.Append("\"D" + definitions + "\":{\"type\":\"string\"}");
        return "{\"type\":\"object\",\"properties\":{\"n\":{\"$ref\":\"#/$defs/D0\"}},\"$defs\":{" + defs + "}}";
    }

    public static TheoryData<string, string, string> UnsupportedCases() => new()
    {
        { "allOf", """{"type":"object","allOf":[{"type":"object"}]}""", "allOf" },
        { "not", """{"type":"object","not":{"type":"null"}}""", "not" },
        { "if", """{"type":"object","if":{"type":"object"}}""", "if" },
        { "then", """{"type":"object","then":{"type":"object"}}""", "then" },
        { "else", """{"type":"object","else":{"type":"object"}}""", "else" },
        { "patternProperties", """{"type":"object","patternProperties":{"^a":{"type":"string"}}}""", "patternProperties" },
        { "schema additionalProperties", """{"type":"object","additionalProperties":{"type":"string"}}""", "additionalProperties" },
        { "nested allOf", """{"type":"object","properties":{"a":{"type":"object","properties":{"b":{"allOf":[{}]}}}}}""", "allOf" },
        { "not in a union branch", """{"type":"object","properties":{"a":{"anyOf":[{"type":"string"},{"not":{}}]}}}""", "not" },
        { "non-local $ref", """{"type":"object","properties":{"a":{"$ref":"http://example.com/s.json"}}}""", "$ref" },
        { "pointer outside $defs", """{"type":"object","properties":{"a":{"type":"string"},"b":{"$ref":"#/properties/a"}}}""", "$ref" },
        { "nested pointer in $defs", """{"type":"object","properties":{"a":{"$ref":"#/$defs/X/properties/y"}},"$defs":{"X":{"type":"object"}}}""", "$ref" },
        { "root $ref", """{"$ref":"#"}""", "$ref" },
        {
            "direct recursive $ref",
            """{"type":"object","properties":{"n":{"$ref":"#/$defs/Node"}},"$defs":{"Node":{"type":"object","properties":{"next":{"$ref":"#/$defs/Node"}}}}}""",
            "#/$defs/Node -> #/$defs/Node"
        },
        {
            "indirect recursive $ref",
            """{"type":"object","properties":{"a":{"$ref":"#/$defs/A"}},"$defs":{"A":{"type":"object","properties":{"b":{"$ref":"#/$defs/B"}}},"B":{"type":"array","items":{"$ref":"#/$defs/A"}}}}""",
            "#/$defs/A -> #/$defs/B -> #/$defs/A"
        },
        { "depth 21", Chain(21), "20" },
        { "501 nodes", Wide(501), "500" },
        { "missing definition", """{"type":"object","properties":{"a":{"$ref":"#/$defs/Nope"}}}""", "#/$defs/Nope" },
    };

    [Theory]
    [MemberData(nameof(UnsupportedCases))]
    public void Unsupported_Rejected(string name, string schema, string messagePart)
    {
        var error = Rejected(schema);

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.Take(2).ShouldBe(Root, $"{name}: {detail.Msg}");
        detail.Msg.ShouldContain(messagePart, customMessage: name);
    }

    [Fact]
    public void Unsupported_LocationIsTheOffendingKeyword()
    {
        var error = Rejected("""{"type":"object","properties":{"a":{"type":"array","items":{"allOf":[]}}}}""");

        error.Errors.ShouldHaveSingleItem().Loc
            .ShouldBe(new object[] { "body", "response_format", "properties", "a", "items", "allOf" });
    }

    [Theory]
    [InlineData("""{"type":"array","items":{"type":"string"}}""")]
    [InlineData("""{"type":"string"}""")]
    [InlineData("""{"type":["object","null"]}""")]
    [InlineData("""{"properties":{"a":{"type":"string"}}}""")]
    [InlineData("""{"anyOf":[{"type":"object"}]}""")]
    [InlineData("{}")]
    public void RootNotObject_422(string schema)
    {
        var error = Rejected(schema);

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "type" });
    }

    [Fact]
    public void Depth20_And500Nodes_Accepted()
    {
        Should.NotThrow(() => Parse(Chain(20)));
        Should.NotThrow(() => Parse(Wide(500)));
    }

    [Fact]
    public void RefFanOut_NodesCountedWhileInlining()
    {
        // 12 small definitions, but expanded D0 alone holds 2^10 leaves.
        var error = Rejected(FanOut(10));

        error.Errors.ShouldHaveSingleItem().Msg.ShouldContain("500");
    }

    [Fact]
    public void RefFanOut_UnderTheLimit_Accepted()
    {
        // 1 root + 1 x + 2 + 4 + 8 + 16 + 32 = 64 nodes expanded from 7 definitions.
        var schema = Parse(FanOut(5));

        schema.ModelSchema.GetRawText().ShouldNotContain("$ref");
    }

    /// <summary>
    /// Definitions D0..D(links-1) are each only a <c>$ref</c> to the next; D(links) is the target, a string. The root
    /// holds <paramref name="uses"/> properties (p0, p1, ...) that each reference D0.
    /// </summary>
    private static string AliasChain(int links, bool cyclic = false, int uses = 1)
    {
        var defs = new StringBuilder();
        for (var i = 0; i < links; i++)
            defs.Append("\"D" + i + "\":{\"$ref\":\"#/$defs/D" + (i + 1) + "\"},");

        defs.Append(cyclic ? "\"D" + links + "\":{\"$ref\":\"#/$defs/D0\"}" : "\"D" + links + "\":{\"type\":\"string\"}");
        var properties = string.Join(",", Enumerable.Range(0, uses).Select(i => "\"p" + i + "\":{\"$ref\":\"#/$defs/D0\"}"));
        return "{\"type\":\"object\",\"properties\":{" + properties + "},\"$defs\":{" + defs + "}}";
    }

    private const int ModelSchemaLimit = 1_048_576;

    private static string Nested(int levels) => new string('[', levels) + new string(']', levels);

    /// <summary>
    /// A definition with a nested-array payload under <paramref name="keyword"/>, used at p.q.r: the payload sits 7 JSON
    /// levels down in the expanded schema but only 3 in the definition.
    /// </summary>
    [Theory]
    [InlineData("""{"a":"tea \ud83d"}""")]
    [InlineData("""{"\udc00":"x"}""")]
    [InlineData("""{"a":"x","extra":["\ud83d"]}""")]
    public void Validate_HalfASurrogatePair_IsNoDocument(string answer)
    {
        var schema = ResponseFormatSchema.Parse(JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"string"}}}""")!.AsObject());

        schema.Validate(answer).ShouldBeOfType<StructuredOutputResult.Invalid>();
    }

    private static string DeepPayloadSchema(string keyword, int levels) =>
        "{\"type\":\"object\",\"properties\":{\"p\":{\"type\":\"object\",\"properties\":{\"q\":{\"type\":\"object\",\"properties\":{\"r\":{\"$ref\":\"#/$defs/D\"}}}}}},"
        + "\"$defs\":{\"D\":{\"type\":\"array\",\"" + keyword + "\":" + Nested(levels) + "}}}";

    private static string DescribedRoot(int length, char fill = 'a') =>
        "{\"type\":\"object\",\"description\":\"" + new string(fill, length) + "\"}";

    private static int Utf8Length(JsonElement element) => Encoding.UTF8.GetByteCount(element.GetRawText());

    [Theory]
    [InlineData("default")]
    [InlineData("minimum")]
    public void InlinedPayload_AtTheJsonDepthLimit_IsAcceptedAndReparses(string keyword)
    {
        // 7 levels of schema plus 57 nested arrays is exactly 64 levels, which the model-side JSON can hold.
        var schema = Parse(DeepPayloadSchema(keyword, 57));

        var reparsed = ResponseFormatSchema.Parse(JsonObject.Create(schema.ModelSchema)!);

        reparsed.ModelSchema.GetRawText().ShouldBe(schema.ModelSchema.GetRawText());
    }

    [Theory]
    [InlineData("default")]
    [InlineData("minimum")]
    public void InlinedPayload_PastTheJsonDepthLimit_422AtResponseFormat(string keyword)
    {
        // The definition is only 61 levels deep, so the input is fine; inlining it at p.q.r makes it 65.
        var error = Rejected(DeepPayloadSchema(keyword, 58));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("64");
    }

    [Fact]
    public void ExpandedSchema_AtExactlyTheByteLimit_IsAccepted()
    {
        var overhead = Utf8Length(Parse(DescribedRoot(0)).ModelSchema);

        var schema = Parse(DescribedRoot(ModelSchemaLimit - overhead));

        Utf8Length(schema.ModelSchema).ShouldBe(ModelSchemaLimit);
    }

    [Fact]
    public void ExpandedSchema_OneByteOverTheLimit_422AtResponseFormat()
    {
        var overhead = Utf8Length(Parse(DescribedRoot(0)).ModelSchema);

        var error = Rejected(DescribedRoot(ModelSchemaLimit - overhead + 1));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("1048576");
    }

    [Fact]
    public void ExpandedSchema_LimitCountsSerializedBytesNotCharacters()
    {
        // 200,000 characters, but each is written as a 6-byte \u00E9 escape.
        var error = Rejected(DescribedRoot(200_000, 'é'));

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
    }

    /// <summary>An array schema whose empty objects each take four defaults of 1,000 <paramref name="fill"/> characters, with <paramref name="defaultCount"/> empty objects as its default.</summary>
    private static string ExpandingList(int? defaultCount, char fill = 'd') =>
        "{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{"
        + string.Join(",", Enumerable.Range(0, 4).Select(i => "\"k" + i + "\":{\"type\":\"string\",\"default\":\"" + new string(fill, 1000) + "\"}"))
        + "}}" + (defaultCount is { } count ? ",\"default\":[" + string.Join(",", Enumerable.Repeat("{}", count)) + "]" : string.Empty) + "}";

    /// <summary>A root described by <paramref name="pad"/> characters, with p an expanding list defaulting to <paramref name="count"/> empty objects.</summary>
    private static string ExpandingDefault(int count, int pad = 0, char fill = 'd') =>
        "{\"type\":\"object\",\"description\":\"" + new string('k', pad) + "\",\"properties\":{\"p\":" + ExpandingList(count, fill) + "}}";

    [Theory]
    [InlineData('d')]
    [InlineData('é')]
    public void Default_ExpandedToExactlyTheLimit_IsAccepted(char fill)
    {
        // 200 empty objects become about 800 KB (4.8 MB written as \u00E9 escapes, so fewer of those) of filled-in defaults.
        var count = fill == 'd' ? 200 : 40;
        var overhead = Utf8Length(Parse(ExpandingDefault(count, fill: fill)).ModelSchema);

        var schema = Parse(ExpandingDefault(count, ModelSchemaLimit - overhead, fill));

        Utf8Length(schema.ModelSchema).ShouldBe(ModelSchemaLimit);
    }

    [Theory]
    [InlineData('d')]
    [InlineData('é')]
    public void Default_ExpandedOneByteOverTheLimit_422AtResponseFormat(char fill)
    {
        var count = fill == 'd' ? 200 : 40;
        var overhead = Utf8Length(Parse(ExpandingDefault(count, fill: fill)).ModelSchema);

        var error = Rejected(ExpandingDefault(count, ModelSchemaLimit - overhead + 1, fill));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("1048576");
    }

    [Fact]
    public void Default_ExpandingFarPastTheLimit_422BeforeItIsBuilt()
    {
        // 4,000 empty objects (12 KB) would become about 16 MB once their defaults are filled in.
        var json = Obj(ExpandingDefault(4000));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = Should.Throw<RequestValidationException>(() => ResponseFormatSchema.Parse(json));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("1048576");
        allocated.ShouldBeLessThan(16L * ModelSchemaLimit);
    }

    [Theory]
    [InlineData("""{"p":{"$ref":"#/$defs/E","default":[]}},"$defs":{"E":LIST}""")]
    [InlineData("""{"p":{"$ref":"#/$defs/A","default":[]}},"$defs":{"A":{"$ref":"#/$defs/E","default":OBJECTS},"E":EMPTY}""")]
    [InlineData("""{"p":{"$ref":"#/$defs/B"}},"$defs":{"B":{"$ref":"#/$defs/A","default":[]},"A":{"$ref":"#/$defs/E","default":OBJECTS},"E":EMPTY}""")]
    [InlineData("""{"p":{"$ref":"#/$defs/A"}},"$defs":{"A":{"$ref":"#/$defs/E","default":OBJECTS},"E":EMPTY}""")]
    public void ShadowedOrAliasDefault_ExpandingPastTheLimit_422AtResponseFormat(string body)
    {
        // 300 empty objects become about 1.2 MB, whether or not that default is the one written.
        var error = Rejected(ShadowedSchema(body, 300));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("1048576");
    }

    [Theory]
    [InlineData("""{"p":{"$ref":"#/$defs/E","default":[]}},"$defs":{"E":LIST}""")]
    [InlineData("""{"p":{"$ref":"#/$defs/A","default":[]}},"$defs":{"A":{"$ref":"#/$defs/E","default":OBJECTS},"E":EMPTY}""")]
    public void ShadowedDefault_ExpandingWithinTheLimit_IsAcceptedAndNotWritten(string body)
    {
        var schema = Parse(ShadowedSchema(body, 200));

        schema.ModelSchema.GetProperty("properties").GetProperty("p").GetProperty("default").GetRawText().ShouldBe("[]");
    }

    private static string ShadowedSchema(string body, int count) =>
        "{\"type\":\"object\",\"properties\":" + body
            .Replace("LIST", ExpandingList(count), StringComparison.Ordinal)
            .Replace("OBJECTS", "[" + string.Join(",", Enumerable.Repeat("{}", count)) + "]", StringComparison.Ordinal)
            .Replace("EMPTY", ExpandingList(null), StringComparison.Ordinal) + "}";

    [Fact]
    public void Default_FailedAlternativeFillIns_AreNotChargedToTheSchema()
    {
        // Each item tries A, which fills in 300 KB and then fails its own oneOf, before B, which fills in 100 KB. The
        // schema holds 400 KB of definitions and 300 KB of normalized default; counting A's discarded work would pass 1 MiB.
        var a = "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\",\"default\":\"" + new string('a', 300_000) + "\"}},\"oneOf\":[{\"required\":[\"zz\"]}]}";
        var b = "{\"type\":\"object\",\"properties\":{\"b\":{\"type\":\"string\",\"default\":\"" + new string('b', 100_000) + "\"}}}";

        var schema = Parse("{\"type\":\"object\",\"properties\":{\"p\":{\"type\":\"array\",\"items\":{\"anyOf\":[" + a + "," + b + "]},\"default\":[{},{},{}]}}}");

        var items = schema.ModelSchema.GetProperty("properties").GetProperty("p").GetProperty("default").EnumerateArray().ToList();
        items.Count.ShouldBe(3);
        items.ShouldAllBe(item => item.GetProperty("b").GetString()!.Length == 100_000);
        items.ShouldAllBe(item => item.EnumerateObject().Count() == 1);
    }

    [Fact]
    public void DiscardedDefaults_WorkIsSharedAcrossShadowedAliasAndKeptDefaults_422AtResponseFormat()
    {
        // Each default discards about 3 MiB in small failed trials. Only all three together exceed 8 MiB.
        var trial = "{\"properties\":{\"a\":{\"default\":\"" + new string('x', 8192) + "\"}},\"oneOf\":[{\"required\":[\"missing\"]}]}";
        var body = """
            {"p":{"$ref":"#/$defs/A","default":OBJECTS}},
            "$defs":{"A":{"$ref":"#/$defs/E","default":OBJECTS},
                     "E":{"type":"array","default":OBJECTS,"items":{"anyOf":[TRIAL,{}]}}}
            """.Replace("TRIAL", trial, StringComparison.Ordinal);

        var error = Rejected(ShadowedSchema(body, 384));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("8388608");
    }

    [Fact]
    public void Default_DiscardedBranchCopies_ExhaustWorkAtResponseFormat()
    {
        // 242 nodes. Each trial adds a tiny member to a default with a 128 KiB unknown subtree, then fails.
        // The final fallback would accept the original default if the discarded copies were free.
        const string Trial = """{"properties":{"x":{"default":1}},"oneOf":[{"required":["missing"]}]}""";
        var branches = string.Join(",", Enumerable.Repeat(Trial, 80));
        var json = "{\"type\":\"object\",\"default\":{\"payload\":[\"" + new string('p', 128 * 1024)
            + "\"]},\"anyOf\":[" + branches + ",{}]}";

        var detail = Rejected(json).Errors.ShouldHaveSingleItem();

        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("8388608");
    }

    [Theory]
    [InlineData("\"enum\":[\"@\"]")]
    [InlineData("\"default\":\"@\"")]
    [InlineData("\"pattern\":\"@\"")]
    [InlineData("\"description\":\"@\"")]
    public void Refs_RepeatedLargeDefinition_StopsBeforeTheLaterNodesAreVisited(string payload)
    {
        // Three uses of a 400 KB payload pass 1 MiB at c; z would be a different 422 if it were ever visited.
        var big = payload.Replace("@", new string('x', 400_000), StringComparison.Ordinal);
        var schema = "{\"type\":\"object\",\"properties\":{\"a\":{\"$ref\":\"#/$defs/E\"},\"b\":{\"$ref\":\"#/$defs/E\"},\"c\":{\"$ref\":\"#/$defs/E\"},\"z\":{\"allOf\":[]}},"
            + "\"$defs\":{\"E\":{\"type\":\"string\"," + big + "}}}";

        var error = Rejected(schema);

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(Root);
        detail.Msg.ShouldContain("1048576");
    }

    [Fact]
    public void Refs_RepeatedLargeDefinition_WithinTheLimit_IsInlinedEachTime()
    {
        var big = new string('x', 400_000);
        var schema = Parse("{\"type\":\"object\",\"properties\":{\"a\":{\"$ref\":\"#/$defs/E\"},\"b\":{\"$ref\":\"#/$defs/E\"}},"
            + "\"$defs\":{\"E\":{\"type\":\"string\",\"enum\":[\"" + big + "\"]}}}");

        var properties = schema.ModelSchema.GetProperty("properties");
        properties.GetProperty("a").GetProperty("enum")[0].GetString().ShouldBe(big);
        properties.GetProperty("b").GetProperty("enum")[0].GetString().ShouldBe(big);
        Utf8Length(schema.ModelSchema).ShouldBeLessThanOrEqualTo(ModelSchemaLimit);
    }

    [Fact]
    public void Refs_OverriddenPayload_IsNotCountedTwice()
    {
        // Each use replaces the definition's 300 KB description with its own; only the replacement is in the output,
        // so three uses are about 300 KB each, not 600 KB.
        var big = new string('x', 300_000);
        var schema = Parse("{\"type\":\"object\",\"properties\":{"
            + string.Join(",", Enumerable.Range(0, 3).Select(i => "\"p" + i + "\":{\"$ref\":\"#/$defs/E\",\"description\":\"" + new string((char)('a' + i), 300_000) + "\"}"))
            + "},\"$defs\":{\"E\":{\"type\":\"string\",\"description\":\"" + big + "\"}}}");

        Utf8Length(schema.ModelSchema).ShouldBeLessThan(ModelSchemaLimit);
    }

    private static string OverriddenSchema(string how, int pad)
    {
        var big = new string('x', 600 * 1024);
        var bigDescription = "\"E\":{\"type\":\"string\",\"description\":\"" + big + "\"}";
        var bigDefault = "\"E\":{\"type\":\"string\",\"default\":\"" + big + "\"}";
        var (use, definitions) = how switch
        {
            "description" => ("{\"$ref\":\"#/$defs/E\",\"description\":\"x\"}", bigDescription),
            "default" => ("{\"$ref\":\"#/$defs/E\",\"default\":\"x\"}", bigDefault),
            "alias description" => ("{\"$ref\":\"#/$defs/A\"}", "\"A\":{\"$ref\":\"#/$defs/E\",\"description\":\"x\"}," + bigDescription),
            "alias default" => ("{\"$ref\":\"#/$defs/A\"}", "\"A\":{\"$ref\":\"#/$defs/E\",\"default\":\"x\"}," + bigDefault),
            _ => throw new ArgumentOutOfRangeException(nameof(how)),
        };

        // The root keeps an unrelated description of `pad` characters; a and b use the 600 KiB definition but replace
        // the part of it that is large.
        return "{\"type\":\"object\",\"description\":\"" + new string('k', pad) + "\",\"properties\":{\"a\":" + use + ",\"b\":" + use + "},\"$defs\":{" + definitions + "}}";
    }

    [Theory]
    [InlineData("description")]
    [InlineData("default")]
    [InlineData("alias description")]
    [InlineData("alias default")]
    public void Refs_ReplacedTerminalPayload_IsNeverChargedAgainstTheLimit(string how)
    {
        // 600 KiB is retained at the root, and each use would add another 600 KiB if the replaced payload were charged.
        var schema = Parse(OverriddenSchema(how, 600 * 1024));

        var properties = schema.ModelSchema.GetProperty("properties");
        Utf8Length(schema.ModelSchema).ShouldBeLessThan(ModelSchemaLimit);
        (how.EndsWith("description", StringComparison.Ordinal)
            ? properties.GetProperty("b").GetProperty("description").GetString()
            : properties.GetProperty("b").GetProperty("default").GetString()).ShouldBe("x");
    }

    [Theory]
    [InlineData("description")]
    [InlineData("default")]
    [InlineData("alias description")]
    [InlineData("alias default")]
    public void Refs_ReplacedTerminalPayload_FinalOutputAtAndOverTheLimit(string how)
    {
        var overhead = Utf8Length(Parse(OverriddenSchema(how, 0)).ModelSchema);

        var atLimit = Parse(OverriddenSchema(how, ModelSchemaLimit - overhead));
        var over = Rejected(OverriddenSchema(how, ModelSchemaLimit - overhead + 1));

        Utf8Length(atLimit.ModelSchema).ShouldBe(ModelSchemaLimit);
        over.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
    }

    [Fact]
    public void Refs_ReplacedTerminalDefault_IsStillValidated()
    {
        var error = Rejected("""
            {"type":"object","properties":{"p":{"$ref":"#/$defs/E","default":"x"}},
             "$defs":{"E":{"type":"string","default":5}}}
            """);

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "$defs", "E", "default" });
    }

    [Theory]
    [InlineData("ignored")]
    [InlineData("required")]
    [InlineData("type")]
    public void Refs_RepeatedTarget_DoesNotRescanItsUnchargedInput(string kind)
    {
        // 450 uses (under the node limit) of a definition with ignored examples or duplicate list entries: none of
        // that is written to the expanded schema, so it is read once and not again per use.
        const int Count = 300_000;
        var body = kind switch
        {
            "ignored" => "\"type\":\"string\",\"examples\":[{\"x0\":0}]",
            "required" => "\"type\":\"object\",\"required\":[" + string.Join(",", Enumerable.Repeat("\"a\"", Count)) + "]",
            _ => "\"type\":[" + string.Join(",", Enumerable.Repeat("\"string\"", Count)) + "]",
        };
        var uses = string.Join(",", Enumerable.Range(0, 450).Select(i => "\"p" + i + "\":{\"$ref\":\"#/$defs/E\"}"));
        var json = "{\"type\":\"object\",\"properties\":{" + uses + "},\"$defs\":{\"E\":{" + body + "}}}";

        var timer = System.Diagnostics.Stopwatch.StartNew();
        var schema = Parse(json);
        timer.Stop();

        schema.ModelSchema.GetProperty("properties").GetProperty("p449").TryGetProperty("x0", out _).ShouldBeFalse();
        timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Refs_AliasChainAtTheStepLimit_IsAccepted()
    {
        // 49,999 aliases and the target are 50,000 definitions.
        Should.NotThrow(() => Parse(AliasChain(49_999)));
    }

    [Fact]
    public void Refs_AliasChainOverTheStepLimit_422()
    {
        var error = Rejected(AliasChain(50_000));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Loc.Take(2).ShouldBe(Root);
        detail.Msg.ShouldContain("50000");
    }

    [Fact]
    public void Refs_LongAliasChainUsedManyTimes_IsResolvedOnce()
    {
        // Walking the 20,000-alias chain again for each of the 100 uses would be 2,000,000 steps, over the 50,000 cap.
        var schema = Parse(AliasChain(20_000, uses: 100));

        var properties = schema.ModelSchema.GetProperty("properties");
        properties.GetProperty("p0").GetProperty("type").GetString().ShouldBe("string");
        properties.GetProperty("p99").GetProperty("type").GetString().ShouldBe("string");
    }

    [Theory]
    [InlineData("type", "\"string\"")]
    [InlineData("properties", "{}")]
    [InlineData("required", "[\"a\"]")]
    [InlineData("items", "{}")]
    [InlineData("enum", "[\"a\"]")]
    [InlineData("anyOf", "[{}]")]
    [InlineData("oneOf", "[{}]")]
    [InlineData("maxLength", "1")]
    [InlineData("pattern", "\"a\"")]
    [InlineData("minimum", "0")]
    [InlineData("const", "\"a\"")]
    public void Refs_SupportedKeywordBesideARef_IsRejectedAtThatKeyword(string keyword, string value)
    {
        var useSite = Rejected("{\"type\":\"object\",\"properties\":{\"p\":{\"$ref\":\"#/$defs/S\",\"" + keyword + "\":" + value + "}},\"$defs\":{\"S\":{\"type\":\"string\"}}}");
        var alias = Rejected("{\"type\":\"object\",\"properties\":{\"p\":{\"$ref\":\"#/$defs/A\"}},\"$defs\":{\"A\":{\"$ref\":\"#/$defs/S\",\"" + keyword + "\":" + value + "},\"S\":{\"type\":\"string\"}}}");

        useSite.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "properties", "p", keyword });
        alias.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "$defs", "A", keyword });
        useSite.Errors[0].Msg.ShouldContain("$ref");
    }

    [Fact]
    public void Refs_DescriptionDefaultAndUnlistedKeywordsBesideARef_AreNotRejected()
    {
        var schema = Parse("""
            {"type":"object","properties":{"p":{"$ref":"#/$defs/S","description":"d","default":"x","title":"T","examples":["y"],"additionalProperties":false}},
             "$defs":{"S":{"type":"string"}}}
            """);

        var p = schema.ModelSchema.GetProperty("properties").GetProperty("p");
        p.GetProperty("description").GetString().ShouldBe("d");
        p.GetProperty("default").GetString().ShouldBe("x");
        p.TryGetProperty("title", out _).ShouldBeFalse();
        p.TryGetProperty("examples", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"type":"object","description":"\ud800"}""")]
    [InlineData("""{"type":"object","properties":{"\ud800":{"type":"string"}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string","default":"\udc00x"}}}""")]
    public void InvalidSurrogate_422AtResponseFormat(string json)
    {
        var error = Rejected(json);

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
    }

    [Fact]
    public void InvalidSurrogate_InAHandBuiltSchema_422AtResponseFormat()
    {
        var schema = new JsonObject { ["type"] = "object", ["description"] = "\ud800" };

        var error = Should.Throw<RequestValidationException>(() => ResponseFormatSchema.Parse(schema));

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
    }

    [Fact]
    public void Refs_LongAcyclicAliasChain_ResolvesWithoutDeepRecursion()
    {
        var schema = Parse(AliasChain(20_000));

        schema.ModelSchema.GetProperty("properties").GetProperty("p0").GetProperty("type").GetString().ShouldBe("string");
    }

    [Fact]
    public void Refs_AliasesCountNeitherDepthNorNodes()
    {
        // 600 aliases to one object definition: the expanded tree is the root and that object, 2 nodes at depth 2.
        var schema = Parse(AliasChain(600).Replace("\"type\":\"string\"", "\"type\":\"object\"", StringComparison.Ordinal));

        schema.ModelSchema.GetProperty("properties").GetProperty("p0").GetProperty("type").GetString().ShouldBe("object");
    }

    [Fact]
    public void Refs_AliasChainReachingTheDepthLimit_IsStillCountedOnTheExpandedTree()
    {
        // The alias chain sits where an object does: the object at the end of it is the 21st level.
        var deep = RefChain(19).Replace("\"D19\":{\"type\":\"string\"}", "\"D19\":{\"$ref\":\"#/$defs/Z\"},\"Z\":{\"type\":\"string\"}", StringComparison.Ordinal);

        var error = Rejected(deep);

        error.Errors.ShouldHaveSingleItem().Msg.ShouldContain("20");
    }

    [Theory]
    [InlineData(1, "#/$defs/D0 -> #/$defs/D1 -> #/$defs/D0")]
    [InlineData(2, "#/$defs/D0 -> #/$defs/D1 -> #/$defs/D2 -> #/$defs/D0")]
    public void Refs_AliasCycle_NamesTheCycle(int links, string cycle)
    {
        var error = Rejected(AliasChain(links, cyclic: true));

        var detail = error.Errors.ShouldHaveSingleItem();
        detail.Msg.ShouldContain(cycle);
        detail.Loc.Take(2).ShouldBe(Root);
    }

    [Fact]
    public void Refs_LongAliasCycle_IsRejectedWithABoundedMessage()
    {
        var error = Rejected(AliasChain(20_000, cyclic: true));

        var message = error.Errors.ShouldHaveSingleItem().Msg;
        message.ShouldContain("recursive $ref");
        message.ShouldContain("#/$defs/D0");
        message.Length.ShouldBeLessThan(500);
    }

    [Fact]
    public void Refs_AliasChain_OuterOverridesWinAndInnerOnesSurvive()
    {
        var schema = Parse("""
            {"type":"object","properties":{"p":{"$ref":"#/$defs/A","description":"outer"}},
             "$defs":{"A":{"$ref":"#/$defs/B"},
                      "B":{"$ref":"#/$defs/C","description":"middle","default":2},
                      "C":{"type":"integer","description":"inner","default":1}}}
            """);

        var p = schema.ModelSchema.GetProperty("properties").GetProperty("p");
        p.GetProperty("description").GetString().ShouldBe("outer");
        p.GetProperty("default").GetInt32().ShouldBe(2);
        p.GetProperty("type").GetString().ShouldBe("integer");
    }

    [Fact]
    public void Refs_AliasChain_InvalidDefaultIsLocatedAtTheAliasThatHasIt()
    {
        var error = Rejected("""
            {"type":"object","properties":{"p":{"$ref":"#/$defs/A"}},
             "$defs":{"A":{"$ref":"#/$defs/B","default":"x"},"B":{"type":"integer"}}}
            """);

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "$defs", "A", "default" });
    }

    [Fact]
    public void Refs_AliasChain_UnsupportedKeywordOnAnAliasIsRejectedThere()
    {
        var error = Rejected("""
            {"type":"object","properties":{"p":{"$ref":"#/$defs/A"}},
             "$defs":{"A":{"$ref":"#/$defs/B","not":{}},"B":{"type":"integer"}}}
            """);

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(new object[] { "body", "response_format", "$defs", "A", "not" });
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"p":{"$ref":"#/$defs/A"}},"$defs":{"A":{"$ref":"#/$defs/Nope"}}}""", "#/$defs/Nope")]
    [InlineData("""{"type":"object","properties":{"p":{"$ref":"#/$defs/A"}},"$defs":{"A":3}}""", "JSON object")]
    public void Refs_AliasChain_BrokenLinkIsRejected(string schema, string messagePart)
    {
        Rejected(schema).Errors.ShouldHaveSingleItem().Msg.ShouldContain(messagePart);
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"x":{"default":{},"anyOf":[{"required":["k"]},{"properties":{"k":{"type":"integer","default":1}}}]}}}""")]
    public void StableDefaultsOnly_NormalizedDefaultIsAFixedPoint(string json)
    {
        var schema = Parse(json);

        schema.ModelSchema.GetProperty("properties").GetProperty("x").GetProperty("default").GetRawText().ShouldBe("""{"k":1}""");
    }

    [Fact]
    public void RefDepth_CountedOnExpandedTree()
    {
        // Root plus 18 object definitions plus the string leaf definition is 20 nodes deep.
        Should.NotThrow(() => Parse(RefChain(18)));

        var error = Rejected(RefChain(19));

        error.Errors.ShouldHaveSingleItem().Msg.ShouldContain("20");
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{"type":"integer","default":"x"}}}""", "properties,a,default")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string","enum":["x"],"default":"y"}}}""", "properties,a,default")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"object","properties":{"b":{"type":"string"}},"required":["b"],"default":{}}}}""", "properties,a,default")]
    [InlineData("""{"type":"object","properties":{"a":{"$ref":"#/$defs/I","default":"x"}},"$defs":{"I":{"type":"integer"}}}""", "properties,a,default")]
    [InlineData("""{"type":"object","default":{"a":1},"properties":{"a":{"type":"string"}}}""", "default")]
    [InlineData("""{"type":"object","properties":{"x":{"default":{},"oneOf":[{"type":"object","properties":{"a":{"type":"integer","default":1}},"required":["a"]},{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer","default":2}},"required":["a","b"]}]}}}""", "properties,x,default")]
    public void InvalidDefault_422(string schema, string tail)
    {
        var error = Rejected(schema);

        error.Errors.ShouldHaveSingleItem().Loc.Skip(2).ShouldBe(tail.Split(','));
    }

    [Fact]
    public void ExplicitNullDefault_IsKept()
    {
        var schema = Parse("""{"type":"object","properties":{"a":{"type":["string","null"],"default":null}}}""");

        var a = schema.ModelSchema.GetProperty("properties").GetProperty("a");
        a.TryGetProperty("default", out var def).ShouldBeTrue();
        def.ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public void AbsentDefault_IsNotANullDefault()
    {
        var schema = Parse("""{"type":"object","properties":{"a":{"type":["string","null"]}}}""");

        schema.ModelSchema.GetProperty("properties").GetProperty("a").TryGetProperty("default", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"},"a":{"type":"integer"}}}""")]
    [InlineData("""{"type":"object","type":"object"}""")]
    [InlineData("""{"type":"object","properties":{"p":{"type":"object","properties":{"q":{"type":"string","type":"null"}}}}}""")]
    public void RepeatedName_422AtResponseFormat(string json)
    {
        var error = Rejected(json);

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
    }

    [Fact]
    public void TooDeepJson_422AtResponseFormat()
    {
        // JsonNode.Parse itself stops at 64 levels, so build the tree by hand.
        JsonNode deep = new JsonArray();
        for (var i = 0; i < 70; i++)
            deep = new JsonArray(deep);
        var schema = new JsonObject { ["type"] = "object", ["default"] = deep };

        var error = Should.Throw<RequestValidationException>(() => ResponseFormatSchema.Parse(schema));

        error.Errors.ShouldHaveSingleItem().Loc.ShouldBe(Root);
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{"type":"any"}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":[]}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":null}}}""")]
    [InlineData("""{"type":"object","properties":{"a":true}}""")]
    [InlineData("""{"type":"object","properties":[]}""")]
    [InlineData("""{"type":"object","required":"a"}""")]
    [InlineData("""{"type":"object","required":[1]}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"array","items":[{"type":"string"}]}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"enum":[1.5]}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"enum":[{"x":1}]}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"enum":"x"}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"anyOf":[]}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"oneOf":{"type":"string"}}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"description":3}}}""")]
    [InlineData("""{"type":"object","additionalProperties":null}""")]
    [InlineData("""{"type":"object","properties":{"a":{"$ref":3}}}""")]
    public void MalformedKeywords_422(string schema)
    {
        var error = Rejected(schema);

        error.Errors.ShouldHaveSingleItem().Loc.Take(2).ShouldBe(Root);
    }

    [Theory]
    [InlineData("""{"oneOf":[{"type":"integer"},{"enum":[0]}]}""")]
    [InlineData("""{"oneOf":[{"type":"number"},{"type":"integer"}]}""")]
    [InlineData("""{"oneOf":[{"type":"array","items":{"type":"integer"}},{"type":"array","items":{"type":"string"}}]}""")]
    public void SatisfiableUnions_Accepted(string union)
    {
        Should.NotThrow(() => Parse("{\"type\":\"object\",\"properties\":{\"u\":" + union + "},\"required\":[\"u\"]}"));
    }

    [Fact]
    public void UnsatisfiableUnion_StillAccepted()
    {
        Should.NotThrow(() => Parse("""{"type":"object","properties":{"u":{"oneOf":[{"type":"string"},{"type":"string"}]}},"required":["u"]}"""));
    }

    [Theory]
    [InlineData("$defs")]
    [InlineData("definitions")]
    public void Refs_InlinedFromDefsAndDefinitions(string container)
    {
        var schema = Parse("""
            {
              "type":"object",
              "properties":{"a":{"$ref":"#/CONTAINER/Name"},"b":{"type":"array","items":{"$ref":"#/CONTAINER/Name"}}},
              "required":["a"],
              "CONTAINER":{"Name":{"type":"string","description":"A name"},"Unused":{"allOf":[]}}
            }
            """.Replace("CONTAINER", container, StringComparison.Ordinal));

        var model = schema.ModelSchema;
        var props = model.GetProperty("properties");
        props.GetProperty("a").GetProperty("type").GetString().ShouldBe("string");
        props.GetProperty("a").GetProperty("description").GetString().ShouldBe("A name");
        props.GetProperty("b").GetProperty("items").GetProperty("type").GetString().ShouldBe("string");
        model.TryGetProperty(container, out _).ShouldBeFalse();
    }

    [Fact]
    public void Refs_PointerEscapesAreDecoded()
    {
        var schema = Parse("""{"type":"object","properties":{"a":{"$ref":"#/$defs/x~1y~0z"}},"$defs":{"x/y~z":{"type":"integer"}}}""");

        schema.ModelSchema.GetProperty("properties").GetProperty("a").GetProperty("type").GetString().ShouldBe("integer");
    }

    [Fact]
    public void Refs_SiblingDescriptionAndDefaultOverrideTheTarget()
    {
        var schema = Parse("""
            {"type":"object","properties":{"a":{"$ref":"#/$defs/I","description":"Own","default":3}},
             "$defs":{"I":{"type":"integer","description":"Shared","default":1}}}
            """);

        var a = schema.ModelSchema.GetProperty("properties").GetProperty("a");
        a.GetProperty("description").GetString().ShouldBe("Own");
        a.GetProperty("default").GetInt32().ShouldBe(3);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void BooleanAdditionalProperties_Ignored(string value)
    {
        var schema = Parse("{\"type\":\"object\",\"additionalProperties\":" + value + ",\"properties\":{\"a\":{\"type\":\"string\"}}}");

        schema.ModelSchema.TryGetProperty("additionalProperties", out _).ShouldBeFalse();
        schema.Validate("""{"a":"x","extra":1}""").ShouldBeOfType<StructuredOutputResult.Valid>();
    }

    [Fact]
    public void ConstraintKeywords_KeptAsHints()
    {
        var schema = Parse("""
            {"type":"object","properties":{
              "s":{"type":"string","maxLength":9,"pattern":"^a","format":"email"},
              "n":{"type":"number","minimum":0},
              "l":{"type":"array","items":{"type":"string"},"minItems":1}}}
            """);

        var props = schema.ModelSchema.GetProperty("properties");
        props.GetProperty("s").GetProperty("maxLength").GetInt32().ShouldBe(9);
        props.GetProperty("s").GetProperty("pattern").GetString().ShouldBe("^a");
        props.GetProperty("s").GetProperty("format").GetString().ShouldBe("email");
        props.GetProperty("n").GetProperty("minimum").GetInt32().ShouldBe(0);
        props.GetProperty("l").GetProperty("minItems").GetInt32().ShouldBe(1);
    }

    [Fact]
    public void ErrorLocation_IsBodyPath()
    {
        var error = Rejected("""{"type":"object","properties":{"a":{"anyOf":[{"type":"string"},{"properties":{"z":{"not":{}}}}]}}}""");

        error.Errors.ShouldHaveSingleItem().Loc
            .ShouldBe(new object[] { "body", "response_format", "properties", "a", "anyOf", 1, "properties", "z", "not" });
    }

    [Fact]
    public void ErrorLocation_InsideAReferencedDefinition_IsThatDefinition()
    {
        var error = Rejected("""{"type":"object","properties":{"a":{"$ref":"#/$defs/X"}},"$defs":{"X":{"type":"object","not":{}}}}""");

        error.Errors.ShouldHaveSingleItem().Loc
            .ShouldBe(new object[] { "body", "response_format", "$defs", "X", "not" });
    }

    public static TheoryData<string> RoundTripSchemas() => new()
    {
        """
        {"type":"object","properties":{"name":{"type":"string","description":"d","maxLength":1},"age":{"type":["integer","null"]}},"required":["name","age"]}
        """,
        """
        {"type":"object","properties":{"a":{"$ref":"#/$defs/Item"},"b":{"type":"array","items":{"$ref":"#/$defs/Item"}},"c":{"$ref":"#/$defs/Item","description":"own","default":{"id":5}}},
         "required":["a"],
         "$defs":{"Item":{"type":"object","properties":{"id":{"type":"integer","default":1},"tags":{"type":"array","items":{"type":"string"}}},"required":["id"]}}}
        """,
        """
        {"type":"object","additionalProperties":false,"properties":{"u":{"oneOf":[{"type":"integer"},{"enum":[0]}]},"v":{"anyOf":[{"type":"string","enum":["x","y"]},{"type":"null"}],"default":null},
         "w":{"type":["number","boolean"],"minimum":0,"default":true},"x":{"enum":["a",1,true,null]},"y":{"type":"array"},"z":{}},
         "required":["u","v"]}
        """,
        """
        {"type":"object","properties":{"p":{"$ref":"#/definitions/Deep"}},"definitions":{"Deep":{"type":"object","properties":{"q":{"$ref":"#/definitions/Leaf"}}},"Leaf":{"type":"string","default":"leaf"}}}
        """,
        """
        {"type":"object","properties":{"o":{"type":"object","properties":{"a":{"type":"integer"}},"required":["a"],"oneOf":[{"required":["a"]},{"required":["b"]}],"default":{"a":2}}}}
        """,
    };

    [Theory]
    [MemberData(nameof(RoundTripSchemas))]
    public void ModelSchema_ParsesToItself(string json)
    {
        var first = Parse(json);

        var reparsed = ResponseFormatSchema.Parse(JsonObject.Create(first.ModelSchema)!);

        reparsed.ModelSchema.GetRawText().ShouldBe(first.ModelSchema.GetRawText());
    }

    [Theory]
    [MemberData(nameof(RoundTripSchemas))]
    public void ModelSchema_HasNoReferenceOrDefinitionDependencies(string json)
    {
        var model = Parse(json).ModelSchema;

        var text = model.GetRawText();
        text.ShouldNotContain("$ref");
        text.ShouldNotContain("$defs");
        text.ShouldNotContain("\"definitions\"");
        model.GetProperty("type").GetString().ShouldBe("object");
    }

    [Theory]
    [MemberData(nameof(RoundTripSchemas))]
    public void ModelSchema_ReparsedMakesTheSameDecisions(string json)
    {
        var original = Parse(json);
        var reparsed = ResponseFormatSchema.Parse(JsonObject.Create(original.ModelSchema)!);
        string[] answers =
        [
            "{}", """{"name":"n","age":null}""", """{"name":"n"}""", """{"a":{"id":1},"b":[{"id":2},{"id":"x"}]}""",
            """{"a":{}}""", """{"u":1,"v":null}""", """{"u":0,"v":"x"}""", """{"u":0.5,"v":"z"}""", """{"u":2,"v":"y","w":false}""",
            """{"p":{"q":"s"}}""", """{"p":{}}""", """{"o":{"a":1}}""", """{"o":{"a":1,"b":2}}""", """{"o":{}}""",
        ];

        foreach (var answer in answers)
            reparsed.Validate(answer).ShouldBe(original.Validate(answer), answer);
    }

    [Fact]
    public void ModelSchema_NormalizedDefaultIsKept()
    {
        // The default {"id":5} omits n's own default; the normalized default is what is stored and reparsed.
        var schema = Parse("""
            {"type":"object","properties":{"c":{"type":"object","properties":{"id":{"type":"integer"},"n":{"type":"string","default":"x"}},"default":{"id":5}}}}
            """);

        schema.ModelSchema.GetProperty("properties").GetProperty("c").GetProperty("default").GetRawText()
            .ShouldBe("""{"id":5,"n":"x"}""");
    }
}
