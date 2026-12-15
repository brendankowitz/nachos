using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Core.Dialectic.StructuredOutput;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic.StructuredOutput;

public sealed class StructuredOutputValidationTests
{
    private static ResponseFormatSchema Schema(string json) => ResponseFormatSchema.Parse(JsonNode.Parse(json)!.AsObject());

    /// <summary>A root whose properties are <paramref name="properties"/> (a JSON object body, braces included).</summary>
    private static ResponseFormatSchema Props(string properties, string required = "[]") =>
        Schema("{\"type\":\"object\",\"properties\":" + properties + ",\"required\":" + required + "}");

    private static string Valid(ResponseFormatSchema schema, string output) =>
        schema.Validate(output).ShouldBeOfType<StructuredOutputResult.Valid>().Content;

    private static string Invalid(ResponseFormatSchema schema, string output) =>
        schema.Validate(output).ShouldBeOfType<StructuredOutputResult.Invalid>().Reason;

    [Fact]
    public void Const_DiscriminatesReferencedCatAndDog()
    {
        var schema = Schema("""
            {"type":"object","required":["pet"],"properties":{"pet":{"oneOf":[{"$ref":"#/$defs/Cat"},{"$ref":"#/$defs/Dog"}]}},
             "$defs":{"Cat":{"type":"object","properties":{"kind":{"const":"cat"}},"required":["kind"]},
                      "Dog":{"type":"object","properties":{"kind":{"const":"dog"}},"required":["kind"]}}}
            """);
        var branches = schema.ModelSchema.GetProperty("properties").GetProperty("pet").GetProperty("oneOf");
        branches[0].GetProperty("properties").GetProperty("kind").GetProperty("const").GetString().ShouldBe("cat");
        schema.MinimalInstance().ToJsonString().ShouldBe("""{"pet":{"kind":"cat"}}""");
        Valid(schema, """{"pet":{"kind":"cat"}}""");
        Valid(Schema(schema.ModelSchema.GetRawText()), """{"pet":{"kind":"dog"}}""");
        Invalid(schema, """{"pet":{"kind":"fish"}}""").ShouldContain("$.pet");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PydanticV2_DiscriminatedUnion_UsesConstNotDiscriminatorMetadata(bool chatAdmission)
    {
        // Hand-written in the shape of a Pydantic v2 model with a discriminated Cat | Dog field.
        const string document = """
            {
              "$defs": {
                "Cat": {
                  "properties": {
                    "pet_type": {"const":"cat","title":"Pet Type","type":"string"},
                    "meows": {"title":"Meows","type":"integer"}
                  },
                  "required":["pet_type","meows"],"title":"Cat","type":"object"
                },
                "Dog": {
                  "properties": {
                    "pet_type": {"const":"dog","title":"Pet Type","type":"string"},
                    "barks": {"title":"Barks","type":"number"}
                  },
                  "required":["pet_type","barks"],"title":"Dog","type":"object"
                }
              },
              "properties": {
                "pet": {
                  "discriminator": {
                    "propertyName":"pet_type",
                    "mapping":{"cat":"#/$defs/Cat","dog":"#/$defs/Dog"}
                  },
                  "oneOf":[{"$ref":"#/$defs/Cat"},{"$ref":"#/$defs/Dog"}],"title":"Pet"
                }
              },
              "required":["pet"],"title":"Model","type":"object"
            }
            """;
        var schema = chatAdmission ? ResponseFormatSchema.ParseForChat(JsonNode.Parse(document)!.AsObject()) : Schema(document);

        var model = schema.ModelSchema.GetRawText();
        model.ShouldNotContain("discriminator");
        model.ShouldNotContain("$ref");
        schema.ModelSchema.GetProperty("properties").GetProperty("pet").GetProperty("oneOf")[1]
            .GetProperty("properties").GetProperty("pet_type").GetProperty("const").GetString().ShouldBe("dog");
        schema.MinimalInstance().ToJsonString().ShouldBe("""{"pet":{"pet_type":"cat","meows":0}}""");
        Valid(schema, """{"pet":{"pet_type":"cat","meows":1}}""");
        Valid(Schema(model), """{"pet":{"pet_type":"dog","barks":0.5}}""");
        Invalid(schema, """{"pet":{"pet_type":"dog","meows":1}}""").ShouldContain("$.pet");
    }

    [Fact]
    public void RawOutput_ByteLimitPrecedesParsingTrimmingAndFenceRemoval()
    {
        var schema = Props("{}");
        StructuredOutputResult Check(string text, int limit) =>
            schema.Validate(text, new NormalizationWork(), maxRawBytes: limit);

        const string Fenced = "```json\n{\"a\":\"é\"}\n```";
        var bytes = Encoding.UTF8.GetByteCount(Fenced);
        Check(Fenced, bytes).ShouldBeOfType<StructuredOutputResult.Valid>();
        Check(Fenced, bytes - 1).ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("raw output");
        Check(" {} ", 3).ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("raw output");
        Check("not JSON", 7).ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("raw output");
        Check("not JSON", 8).ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("JSON");
    }

    [Fact]
    public void RawOutput_ProductionLimitCountsUtf8BeforeRemovingTheFence()
    {
        const int RawLimit = 8_388_608;
        const string Fenced = "```json\n{}\n```";
        const char Padding = '\u3000'; // Three UTF-8 bytes, trimmed as surrounding whitespace.
        var schema = Props("{}");
        var output = new string(Padding, (RawLimit - Fenced.Length) / 3)
            + new string(' ', (RawLimit - Fenced.Length) % 3) + Fenced;

        Valid(schema, output).ShouldBe("{}");
        Invalid(schema, output + " ").ShouldContain("raw output is larger than 8388608 UTF-8 bytes");
    }

    [Fact]
    public void Const_AndEnum_BothApplyIncludingNullAndExactNumbers()
    {
        var schema = Props("""{"a":{"enum":[false,2,"2"],"const":20e-1},"b":{"const":null,"default":null}}""", """["a"]""");
        Valid(schema, """{"a":2.0}""").ShouldBe("""{"a":2.0,"b":null}""");
        Invalid(schema, """{"a":"2"}""").ShouldContain("$.a");
        Invalid(schema, """{"a":2,"b":false}""").ShouldContain("$.b");
        Invalid(Props("""{"x":{"enum":[1],"const":2}}"""), """{"x":2}""").ShouldContain("$.x");
        Valid(schema, schema.MinimalInstance().ToJsonString());
    }

    [Fact]
    public void Integer_UnsupportedExponent_IsNotAUnionMismatch()
    {
        var schema = Props("""{"n":{"anyOf":[{"type":"integer"},{}]}}""");
        var reason = Invalid(schema, """{"n":1e123456789012345678901234567890123456789}""");
        reason.ShouldContain("$.n");
        reason.ShouldContain("exponent");
    }

    [Fact]
    public void Reason_TruncationPreservesSurrogatePairs()
    {
        var name = new string('x', 39) + "🐈";
        var schema = Props("{}", "[\"" + name + "\"]");
        var reason = Invalid(schema, "{}");
        reason.ShouldContain("...");
        reason.ShouldNotContain("FFFD");
        reason.ShouldNotContain("\uFFFD");
        Violation.Shorten(new string('r', 299) + "🐈", 300).ShouldBe(new string('r', 299) + "...");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadOnlyTrials_ExhaustOneBudgetEvenWhenDiscarded(bool anyOf)
    {
        var miss = new SchemaNode { Types = ["string"] };
        SchemaNode[] branches = [miss, miss, SchemaNode.Any];
        var node = anyOf ? new SchemaNode { AnyOf = branches } : new SchemaNode { OneOf = branches };
        var work = new NormalizationWork(allowance: 48);
        var budget = new NormalizationBudget(SchemaNode.MaxSerializedBytes, work);

        Should.Throw<WorkLimitException>(() => node.Conform(null, budget, out _));
        work.Remaining.ShouldBe(0);
    }

    [Fact]
    public void Work_ChargesBothNodeOverheadAndLinearData()
    {
        var work = new NormalizationWork(allowance: 300);
        work.Clone(new JsonArray(new JsonObject()));
        Should.Throw<WorkLimitException>(() => work.Serialize(JsonValue.Create(new string('a', 48))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Work_DenseSingleBranchFitsAtByteLimit(bool parse)
    {
        // Measure only one and two elements. Each further ",0" adds exactly two bytes and the same
        // visits, comparisons and copies. The missing default forces a copy and a fixed-point recheck.
        (long Units, int Bytes) Measure(string digits)
        {
            var input = """{"xs":[@]}""".Replace("@", digits, StringComparison.Ordinal);
            var document = JsonNode.Parse("""
                {"type":"object","properties":{"xs":{"type":"array","items":{"type":"integer","enum":[0],"const":0}},
                 "d":{"default":0}},"default":@}
                """.Replace("@", input, StringComparison.Ordinal))!.AsObject();
            var work = new NormalizationWork();
            var start = work.Remaining;
            var text = parse
                ? ResponseFormatSchema.Parse(document, work).ModelSchema.GetRawText()
                : ResponseFormatSchema.Parse(document).Validate(input, work).ShouldBeOfType<StructuredOutputResult.Valid>().Content;
            return (start - work.Remaining, Encoding.UTF8.GetByteCount(text));
        }

        var one = Measure("0");
        var two = Measure("0,0");
        (two.Bytes - one.Bytes).ShouldBe(2);
        // Round up so the projection covers the boundary even if the wrapper leaves an odd byte.
        var extra = (SchemaNode.MaxSerializedBytes - one.Bytes + 1) / 2;
        var projected = one.Units + extra * (two.Units - one.Units);
        projected.ShouldBeLessThanOrEqualTo(new NormalizationWork().Remaining);
    }

    [Fact]
    public void Work_ProductionAllowanceExhaustsWithoutSpendingCopyBytes()
    {
        var schema = Props("{}");
        var work = new NormalizationWork();
        // Leave too little for the first tree visit. No large document is needed.
        work.Spend(384L * SchemaNode.MaxSerializedBytes - 2);
        schema.Validate("{}", work).ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("work");
        work.Remaining.ShouldBe(0);
        work.TryCharge(8L * SchemaNode.MaxSerializedBytes).ShouldBeTrue();
        work.TryCharge(1).ShouldBeFalse();
        Valid(schema, "{}").ShouldBe("{}");
    }

    [Fact]
    public void MinimalInstance_LateExhaustionUsesFirstRootCombinationNotLaterMatch()
    {
        var schema = Schema("""
            {"type":"object","properties":{"p":{"type":"integer"}},"required":["p"],
             "oneOf":[{"properties":{"p":{"const":1}}}]}
            """);
        var work = new NormalizationWork();
        var initial = work.Remaining;
        schema.MinimalInstance(work).ToJsonString().ShouldBe("""{"p":1}""");
        var shortByOne = new NormalizationWork(allowance: initial - work.Remaining - 1);
        var first = schema.MinimalInstance(shortByOne).ToJsonString();
        first.ShouldBe("""{"p":0}""");
        Invalid(schema, first).ShouldContain("oneOf");
    }

    [Fact]
    public void MinimalInstance_ExhaustionUsesFirstChoiceWithoutFiltering()
    {
        var schema = Props("""{"p":{"oneOf":[{"type":"integer"},{"enum":[0]}]}}""", """["p"]""");
        var fallback = schema.MinimalInstance(new NormalizationWork(allowance: 16));
        fallback.ToJsonString().ShouldBe("""{"p":0}""");
        Invalid(schema, fallback.ToJsonString()).ShouldContain("$.p");
        schema.MinimalInstance().ToJsonString().ShouldBe("""{"p":1}""");
    }

    [Fact]
    public void MinimalInstance_ExhaustionCountsNonAsciiPropertyNamesWithTheOutputEncoder()
    {
        // The default encoder expands é to six bytes, leaving too little room for all ten null
        // members. The relaxed output encoder uses two bytes per é, so none should be dropped.
        var name = new string('é', 174_750);
        const string Tail = """["a","b","c","d","e","f","g","h","i","j"]""";
        var schema = Props("{}", "[\"" + name + "\"," + Tail[1..]);
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        var fallback = schema.MinimalInstance(new NormalizationWork(options, allowance: 0));
        var content = fallback.ToJsonString(options);
        fallback.ContainsKey(name).ShouldBeTrue();
        fallback.Count.ShouldBe(11);
        Valid(schema, content).ShouldBe(content);
    }

    [Fact]
    public void MinimalInstance_ExhaustionComposesDefaultsRefsAndBranchOrderAtNaturalDepth()
    {
        var schema = Schema("""
            {"type":"object","required":["choice","nested","nullable","other"],"properties":{
              "nested":{"$ref":"#/$defs/N"},
              "choice":{"anyOf":[{"const":"first"},{"type":"integer"}]},
              "nullable":{"oneOf":[{"type":"string"},{"type":"null"}]},
              "optional":{"default":false}},
             "$defs":{"N":{"type":"object","properties":{"a":{"$ref":"#/$defs/A","default":"override"},"b":{"type":"array"}},
                           "required":["b","a"]},"A":{"type":"string","default":"base"}}}
            """);
        var fallback = schema.MinimalInstance(new NormalizationWork(allowance: 16));
        fallback.ToJsonString().ShouldBe("""{"nested":{"a":"override","b":[]},"choice":"first","nullable":null,"other":null}""");
        Valid(schema, fallback.ToJsonString()).ShouldBe("""{"nested":{"a":"override","b":[]},"choice":"first","nullable":null,"other":null,"optional":false}""");
    }

    [Fact]
    public void MinimalInstance_ExhaustionReturnsDetachedNormalizedRootDefault()
    {
        var schema = Schema("""{"type":"object","default":{"d":{}},"properties":{"d":{"type":"object","properties":{"n":{"default":7}}}}}""");
        var fallback = schema.MinimalInstance(new NormalizationWork(allowance: 0));
        fallback.ToJsonString().ShouldBe("""{"d":{"n":7}}""");
        fallback["d"]!["n"] = 9;
        schema.MinimalInstance().ToJsonString().ShouldBe("""{"d":{"n":7}}""");
    }

    [Fact]
    public void Candidates_SharedChildIsComputedOncePerSearch()
    {
        var node = new SchemaNode { Types = ["integer"] };
        var search = new SchemaNode.Search(new NormalizationWork());
        var first = node.Candidates(search);
        node.Candidates(search).ShouldBeSameAs(first);
        node.Candidates(new SchemaNode.Search(new NormalizationWork())).ShouldNotBeSameAs(first);
    }

    [Fact]
    public void Validate_ChargesFailedAlternativesAndFinalSerialization()
    {
        var empty = Props("{}");
        var work = new NormalizationWork(allowance: 1000);
        empty.Validate("{}", work).ShouldBeOfType<StructuredOutputResult.Valid>();
        var cost = 1000 - work.Remaining;
        empty.Validate("{}", new NormalizationWork(allowance: cost - 1))
            .ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("work");
        var trials = Schema("""{"type":"object","anyOf":[{"required":["missing"]},{}]}""");
        trials.Validate("{}", new NormalizationWork(allowance: cost))
            .ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("work");
    }

    [Fact]
    public void Enum_LookupCostDependsOnValueNotMemberCount()
    {
        static long LookupCost(string members, string output)
        {
            var schema = Props("{\"a\":{\"enum\":" + members + "}}");
            var work = new NormalizationWork(allowance: 1000);
            schema.Validate(output, work).ShouldBeOfType<StructuredOutputResult.Valid>();
            return 1000 - work.Remaining;
        }

        var shortList = LookupCost("[1]", """{"a":10e-1}""");
        LookupCost("""[null,true,false,"1",2,3,4,1.0]""", """{"a":10e-1}""").ShouldBe(shortList);
        LookupCost("[1]", """{"a":1.00000000000000}""").ShouldBeGreaterThan(shortList);
    }

    [Fact]
    public void ConstAndEnum_ChargeBothComparisons()
    {
        var work = new NormalizationWork(allowance: 1000);
        Props("""{"a":{"enum":["cat"]}}""").Validate("""{"a":"cat"}""", work)
            .ShouldBeOfType<StructuredOutputResult.Valid>();
        var sameBudget = new NormalizationWork(allowance: 1000 - work.Remaining);
        Props("""{"a":{"enum":["cat"],"const":"cat"}}""").Validate("""{"a":"cat"}""", sameBudget)
            .ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("work");
    }

    [Fact]
    public void MinimalInstance_ChargesTrialsAndReturnedCopyTogether()
    {
        var schema = Props("""{"p":{"oneOf":[{"type":"integer"},{"enum":[0]}]}}""", """["p"]""");
        var work = new NormalizationWork(allowance: 10_000);
        schema.MinimalInstance(work).ToJsonString().ShouldBe("""{"p":1}""");
        var shortByOne = new NormalizationWork(allowance: 10_000 - work.Remaining - 1);
        var fallback = schema.MinimalInstance(shortByOne);
        fallback.ToJsonString().ShouldBe("""{"p":1}""");
        Valid(schema, fallback.ToJsonString());
        shortByOne.Remaining.ShouldBe(0);
    }

    [Fact]
    public void Valid_AppliesDefaults()
    {
        var schema = Props("""{"a":{"type":"string"},"n":{"type":"integer","default":7},"r":{"type":"string","default":"d"},"o":{"type":"object","properties":{"k":{"type":"boolean","default":true}},"default":{}}}""", """["a","r"]""");

        Valid(schema, """{"a":"x"}""").ShouldBe("""{"a":"x","n":7,"r":"d","o":{"k":true}}""");
    }

    [Fact]
    public void Valid_AppliesDefaultsInsideArraysAndNestedObjects()
    {
        var schema = Props("""{"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"ok":{"type":"boolean","default":false}},"required":["id"]}}}""");

        Valid(schema, """{"items":[{"id":1},{"id":2,"ok":true}]}""")
            .ShouldBe("""{"items":[{"id":1,"ok":false},{"id":2,"ok":true}]}""");
    }

    [Fact]
    public void ExplicitValue_BeatsDefault()
    {
        var schema = Props("""{"n":{"type":"integer","default":7}}""");

        Valid(schema, """{"n":3}""").ShouldBe("""{"n":3}""");
    }

    [Fact]
    public void OmittedOptional_StaysOmitted()
    {
        var schema = Props("""{"a":{"type":"string"},"n":{"type":"integer"}}""", """["a"]""");

        var content = Valid(schema, """{"a":"x"}""");

        content.ShouldBe("""{"a":"x"}""");
        JsonNode.Parse(content)!.AsObject().ContainsKey("n").ShouldBeFalse();
    }

    [Fact]
    public void ExplicitNullOnNonNullable_IsInvalid_NotOmitted()
    {
        var schema = Props("""{"n":{"type":"integer"}}""");

        Invalid(schema, """{"n":null}""").ShouldContain("$.n");
    }

    [Fact]
    public void ExplicitNullOnOptionalNullable_IsKept_AbsentIsNotWritten()
    {
        var schema = Props("""{"n":{"type":["integer","null"]}}""");

        Valid(schema, """{"n":null}""").ShouldBe("""{"n":null}""");
        Valid(schema, "{}").ShouldBe("{}");
    }

    [Fact]
    public void Content_IsTheValidatedString()
    {
        var schema = Props("""{"a":{"type":"string"},"n":{"type":"integer","default":7},"big":{"type":"number"}}""", """["a"]""");

        var content = Valid(schema, "  {\n \"a\" : \"caf\u00e9 \\u0041\", \"big\": 1.50e+3 }  ");

        Valid(schema, content).ShouldBe(content);
        JsonNode.Parse(content)!["a"]!.GetValue<string>().ShouldBe("café A");
        content.ShouldContain("1.50e+3");
    }

    [Fact]
    public void RequiredMissing_Invalid()
    {
        var schema = Props("""{"a":{"type":"string"}}""", """["a"]""");

        var reason = Invalid(schema, "{}");

        reason.ShouldContain("$.a");
    }

    [Fact]
    public void RequiredWithoutDeclaration_MissingIsInvalid()
    {
        var schema = Props("{}", """["a"]""");

        Invalid(schema, "{}").ShouldContain("$.a");
        Valid(schema, """{"a":null}""").ShouldBe("""{"a":null}""");
    }

    [Fact]
    public void WrongType_Invalid_NamesPath()
    {
        var schema = Props("""{"list":{"type":"array","items":{"type":"object","properties":{"n":{"type":"integer"}}}}}""");

        Invalid(schema, """{"list":[{"n":1},{"n":"x"}]}""").ShouldContain("$.list[1].n");
    }

    [Theory]
    [InlineData("""{"a":"x"}""", true)]
    [InlineData("""{"a":"z"}""", false)]
    [InlineData("""{"a":1}""", false)]
    [InlineData("""{"a":null}""", false)]
    public void EnumMismatch_Invalid(string output, bool valid)
    {
        var schema = Props("""{"a":{"type":"string","enum":["x","y"]}}""");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.a");
    }

    [Theory]
    [InlineData("""{"a":2}""", true)]
    [InlineData("""{"a":2.0}""", true)]
    [InlineData("""{"a":2.5}""", false)]
    [InlineData("""{"a":true}""", true)]
    [InlineData("""{"a":null}""", true)]
    [InlineData("""{"a":"s"}""", true)]
    [InlineData("""{"a":false}""", false)]
    [InlineData("""{"a":"2"}""", false)]
    public void MixedEnum_MatchesByKindAndValue(string output, bool valid)
    {
        var schema = Props("""{"a":{"enum":[2,true,null,"s"]}}""");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.a");
    }

    [Theory]
    [InlineData("""{"u":"s"}""", true)]
    [InlineData("""{"u":1}""", true)]
    [InlineData("""{"u":0}""", false)]
    [InlineData("""{"u":0.0}""", false)]
    [InlineData("""{"u":1.5}""", false)]
    public void OneOf_TwoMatches_Invalid(string output, bool valid)
    {
        // 0 is an integer and the enum member 0: both branches match.
        var schema = Props("""{"u":{"oneOf":[{"type":"integer"},{"enum":[0]},{"type":"string"}]}}""");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.u");
    }

    [Theory]
    [InlineData("""{"u":1}""", false)]
    [InlineData("""{"u":1.0}""", false)]
    [InlineData("""{"u":1e2}""", false)]
    [InlineData("""{"u":1.5}""", true)]
    public void IntegralNumbers_CountAsIntegersForUnionMatching(string output, bool valid)
    {
        // An integral number matches both "integer" and "number", so oneOf rejects it.
        var schema = Props("""{"u":{"oneOf":[{"type":"integer"},{"type":"number"}]}}""");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.u");
    }

    [Theory]
    [InlineData("""{"n":1.0}""", true)]
    [InlineData("""{"n":1e2}""", true)]
    [InlineData("""{"n":25E-1}""", false)]
    [InlineData("""{"n":0.50}""", false)]
    [InlineData("""{"n":-3}""", true)]
    [InlineData("""{"n":1.5e1}""", true)]
    [InlineData("""{"n":123456789012345678901234567890}""", true)]
    [InlineData("""{"n":"1"}""", false)]
    public void IntegerType_AcceptsIntegralNumbersOnly(string output, bool valid)
    {
        var schema = Props("""{"n":{"type":"integer"}}""");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.n");
    }

    /// <summary>
    /// A oneOf whose first member takes a default for <c>a</c> and whose second needs <c>a</c> (no default) and takes a
    /// default for <c>b</c>: the input {} matches only the first, but the normalized {"a":1} matches both.
    /// </summary>
    private const string AmbiguousAfterDefaults =
        """{"oneOf":[{"type":"object","properties":{"a":{"type":"integer","default":1}},"required":["a"]},{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer","default":2}},"required":["a","b"]}]}""";

    [Fact]
    public void OneOf_MatchingOnlyBeforeDefaultsAreApplied_IsInvalid()
    {
        var schema = Props("{\"x\":" + AmbiguousAfterDefaults + "}", """["x"]""");

        Invalid(schema, """{"x":{}}""").ShouldContain("$.x");
    }

    [Theory]
    [InlineData("""{"w":{"type":"object","properties":{"x":UNION},"required":["x"]}}""", """{"w":{"x":{}}}""", "$.w.x")]
    [InlineData("""{"w":{"type":"array","items":UNION}}""", """{"w":[{}]}""", "$.w[0]")]
    [InlineData("""{"w":{"oneOf":[{"type":"object","properties":{"x":UNION},"required":["x"]},{"type":"object","required":["y"]}]}}""", """{"w":{"x":{}}}""", "$.w")]
    public void OneOf_AmbiguityAfterDefaults_IsFoundWhereverTheUnionSits(string properties, string output, string path)
    {
        var schema = Props(properties.Replace("UNION", AmbiguousAfterDefaults, StringComparison.Ordinal), """["w"]""");

        Invalid(schema, output).ShouldContain(path);
    }

    [Fact]
    public void OneOf_StillExactlyOneAfterDefaults_IsValid()
    {
        var schema = Props("""
            {"x":{"oneOf":[{"type":"object","properties":{"a":{"type":"integer","default":1}},"required":["a"]},{"type":"object","properties":{"b":{"type":"integer"}},"required":["b"]}]}}
            """, """["x"]""");

        Valid(schema, """{"x":{}}""").ShouldBe("""{"x":{"a":1}}""");
    }

    [Fact]
    public void NormalizedValue_IsRevalidated_AndTheContentIsStable()
    {
        // {} takes the second member's default k, after which the first member matches too; the emitted {"k":1} is the
        // value that was validated, and validating it again returns it unchanged.
        var schema = Props("""
            {"x":{"anyOf":[{"required":["k"]},{"properties":{"k":{"type":"integer","default":1}}}]}}
            """, """["x"]""");

        var content = Valid(schema, """{"x":{}}""");

        content.ShouldBe("""{"x":{"k":1}}""");
        Valid(schema, content).ShouldBe(content);
    }

    [Theory]
    [InlineData("""{"n":1e-9223372036854775808}""", false)]
    [InlineData("""{"n":1.5e-9223372036854775808}""", false)]
    [InlineData("""{"n":1e-9223372036854775809}""", false)]
    [InlineData("""{"n":1e9223372036854775807}""", true)]
    [InlineData("""{"n":1e9223372036854775808}""", true)]
    [InlineData("""{"n":1.5e9223372036854775808}""", true)]
    [InlineData("""{"n":0e-9223372036854775808}""", true)]
    [InlineData("""{"n":-0.0}""", true)]
    [InlineData("""{"n":10e-1}""", true)]
    [InlineData("""{"n":0.0000000000000000000000000001e28}""", true)]
    [InlineData("""{"n":123456789012345678901234567890e-30}""", false)]
    public void IntegerType_ExponentsAreExact(string output, bool valid)
    {
        var schema = Props("""{"n":{"type":"integer"}}""");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.n");
    }

    [Theory]
    [InlineData("0", """{"a":0}""", true)]
    [InlineData("0", """{"a":-0}""", true)]
    [InlineData("0", """{"a":0.0}""", true)]
    [InlineData("0", """{"a":0e5}""", true)]
    [InlineData("0", """{"a":1e-30}""", false)]
    [InlineData("0", """{"a":0.00000000000000000000000000001}""", false)]
    [InlineData("0", """{"a":-1e-400}""", false)]
    [InlineData("1", """{"a":1.0}""", true)]
    [InlineData("1", """{"a":10e-1}""", true)]
    [InlineData("1", """{"a":0.1e1}""", true)]
    [InlineData("1", """{"a":1.000000000000000000000000000000001}""", false)]
    [InlineData("1", """{"a":1e-9223372036854775808}""", false)]
    [InlineData("-1", """{"a":-1.0}""", true)]
    [InlineData("-1", """{"a":1}""", false)]
    [InlineData("100000000000000000000000000000000", """{"a":1e32}""", true)]
    [InlineData("100000000000000000000000000000000", """{"a":1E+32}""", true)]
    [InlineData("100000000000000000000000000000000", """{"a":10e31}""", true)]
    [InlineData("100000000000000000000000000000000", """{"a":99999999999999999999999999999999}""", false)]
    [InlineData("100000000000000000000000000000000", """{"a":1.00000000000000000000000000000000000001e32}""", false)]
    [InlineData("1e32", """{"a":100000000000000000000000000000000}""", true)]
    [InlineData("79228162514264337593543950335", """{"a":79228162514264337593543950335}""", true)]
    [InlineData("79228162514264337593543950335", """{"a":79228162514264337593543950335.4}""", false)]
    [InlineData("79228162514264337593543950335", """{"a":79228162514264337593543950336}""", false)]
    public void NumericEnum_ComparesByExactValue(string member, string output, bool valid)
    {
        var schema = Props("{\"a\":{\"enum\":[" + member + "]}}");

        if (valid) Valid(schema, output);
        else Invalid(schema, output).ShouldContain("$.a");
    }

    [Fact]
    public void AnyOf_FirstMatchingBranchNormalizes()
    {
        var schema = Props("""{"u":{"anyOf":[{"type":"object","properties":{"k":{"type":"integer","default":1}},"required":["a"]},{"type":"object"}]}}""");

        Valid(schema, """{"u":{"a":1}}""").ShouldBe("""{"u":{"a":1,"k":1}}""");
        Valid(schema, """{"u":{"b":1}}""").ShouldBe("""{"u":{"b":1}}""");
    }

    [Theory]
    [InlineData("""{"a":"x"}""")]
    [InlineData("""{"a":null}""")]
    public void NullableViaAnyOf_AcceptsNull(string output)
    {
        var schema = Props("""{"a":{"anyOf":[{"type":"string"},{"type":"null"}]}}""");

        Valid(schema, output).ShouldBe(output);
    }

    [Fact]
    public void NullableViaAnyOf_RejectsOtherTypes()
    {
        var schema = Props("""{"a":{"anyOf":[{"type":"string"},{"type":"null"}]}}""");

        Invalid(schema, """{"a":3}""").ShouldContain("$.a");
    }

    [Theory]
    [InlineData("""{"type":["string","null"]}""")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"null"}]}""")]
    [InlineData("""{"oneOf":[{"type":"string"},{"type":"null"}]}""")]
    public void RequiredNullable_MissingInvalid_NullValid(string property)
    {
        var schema = Props("{\"a\":" + property + "}", """["a"]""");

        Invalid(schema, "{}").ShouldContain("$.a");
        Valid(schema, """{"a":null}""").ShouldBe("""{"a":null}""");
        Valid(schema, """{"a":"s"}""").ShouldBe("""{"a":"s"}""");
    }

    [Theory]
    [InlineData("""{"type":["string","null"],"default":"d"}""")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"null"}],"default":"d"}""")]
    public void RequiredNullableWithDefault_MissingTakesTheDefault(string property)
    {
        var schema = Props("{\"a\":" + property + "}", """["a"]""");

        Valid(schema, "{}").ShouldBe("""{"a":"d"}""");
        Valid(schema, """{"a":null}""").ShouldBe("""{"a":null}""");
    }

    [Fact]
    public void RequiredNullableWithNullDefault_MissingTakesExplicitNull()
    {
        var schema = Props("""{"a":{"type":["string","null"],"default":null}}""", """["a"]""");

        Valid(schema, "{}").ShouldBe("""{"a":null}""");
    }

    [Fact]
    public void NullBranch_DoesNotMakeThePropertyOptional()
    {
        var schema = Props("""{"u":{"anyOf":[{"type":"integer"},{"type":"null"}]}}""", """["u"]""");

        Valid(schema, """{"u":null}""");
        Invalid(schema, "{}").ShouldContain("$.u");
    }

    [Fact]
    public void MinimalInstance_RequiredNullable_IsNull()
    {
        var schema = Props("""
            {"a":{"type":["string","null"]},"b":{"anyOf":[{"type":"string"},{"type":"null"}]},"c":{"oneOf":[{"type":"integer"},{"type":"null"}]}}
            """, """["a","b","c"]""");

        var instance = schema.MinimalInstance();

        instance.ToJsonString().ShouldBe("""{"a":null,"b":null,"c":null}""");
        Valid(schema, instance.ToJsonString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("""{"a":1""")]
    [InlineData("""{"a":1} trailing""")]
    [InlineData("""{"a":1}{"a":2}""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("3")]
    [InlineData("\"s\"")]
    [InlineData("""{"a":1,"a":2}""")]
    public void NotJson_Invalid(string output)
    {
        var schema = Props("""{"a":{"type":"integer"}}""");

        Invalid(schema, output).ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void LiteralUnpairedUtf16Surrogate_IsInvalidJson()
    {
        var schema = Props("{}");
        var output = "{\"a\":\"" + '\uD800' + "\"}";

        Invalid(schema, output).ShouldBe("output is not a valid JSON document");
    }

    [Theory]
    [InlineData("```json\n{\"a\":1}\n```")]
    [InlineData("```\n{\"a\":1}\n```")]
    [InlineData("  ```JSON\r\n{\"a\":1}\r\n```  ")]
    [InlineData("```json{\"a\":1}```")]
    public void CodeFence_StrippedOnce(string output)
    {
        var schema = Props("""{"a":{"type":"integer"}}""");

        Valid(schema, output).ShouldBe("""{"a":1}""");
    }

    [Theory]
    [InlineData("```json\n```json\n{\"a\":1}\n```\n```")]
    [InlineData("Here you go: ```json\n{\"a\":1}\n```")]
    [InlineData("```json\n{\"a\":1}\n``` thanks")]
    [InlineData("```json\n{\"a\":1}")]
    public void CodeFence_NothingElseRepaired(string output)
    {
        Invalid(Props("""{"a":{"type":"integer"}}"""), output).ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ConstraintKeywords_NotEnforced()
    {
        var schema = Props("""
            {"s":{"type":"string","maxLength":1,"pattern":"^z$","format":"date"},
             "n":{"type":"integer","minimum":10},
             "l":{"type":"array","items":{"type":"string"},"minItems":3}}
            """);

        Valid(schema, """{"s":"ab","n":5,"l":[]}""").ShouldBe("""{"s":"ab","n":5,"l":[]}""");
    }

    [Fact]
    public void AdditionalProperties_Kept()
    {
        var schema = Props("""{"a":{"type":"integer"}}""");

        Valid(schema, """{"extra":{"x":[1]},"a":1}""").ShouldBe("""{"extra":{"x":[1]},"a":1}""");
    }

    [Fact]
    public void UntypedList_AcceptsAnyElements()
    {
        var schema = Props("""{"l":{"type":"array"}}""");

        Valid(schema, """{"l":[1,"a",null,{"x":1},[]]}""").ShouldBe("""{"l":[1,"a",null,{"x":1},[]]}""");
        Invalid(schema, """{"l":{}}""").ShouldContain("$.l");
    }

    [Fact]
    public void Reason_IsShort()
    {
        var schema = Props("""{"a":{"type":"integer"}}""");
        var name = new string('x', 5000);

        var reason = Invalid(schema, "{\"a\":{\"" + name + "\":1}}");

        reason.Length.ShouldBeLessThan(400);
    }

    private const int OutputLimit = 1_048_576;

    private static int Utf8(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>An array schema whose empty objects each take four defaults of 1,000 <paramref name="fill"/> characters, about 4 KB.</summary>
    /// <param name="wrap">The items schema, with <c>@</c> for the defaulting object schema.</param>
    private static string ExpandingList(char fill = 'd', string wrap = "@") =>
        "{\"type\":\"array\",\"items\":" + wrap.Replace("@", "{\"type\":\"object\",\"properties\":{"
        + string.Join(",", Enumerable.Range(0, 4).Select(i => "\"k" + i + "\":{\"type\":\"string\",\"default\":\"" + new string(fill, 1000) + "\"}"))
        + "}}", StringComparison.Ordinal) + "}";

    private static ResponseFormatSchema Expanding(char fill = 'd', string wrap = "@") =>
        Props("{\"pad\":{\"type\":\"string\"},\"list\":" + ExpandingList(fill, wrap) + "}");

    /// <summary>An output padded with <paramref name="pad"/> whose list holds <paramref name="count"/> empty objects.</summary>
    private static string EmptyObjects(int count, string pad = "") =>
        "{\"pad\":\"" + pad + "\",\"list\":[" + string.Join(",", Enumerable.Repeat("{}", count)) + "]}";

    /// <summary>How many empty objects fill in about 800 KB of <paramref name="fill"/> defaults: é is two bytes of UTF-8.</summary>
    private static int Objects(char fill) => fill == 'd' ? 200 : 100;

    [Theory]
    [InlineData('d')]
    [InlineData('é')]
    public void NormalizedOutput_AtExactlyTheLimit_IsValid(char fill)
    {
        // The empty objects become about 800 KB; the pad makes the normalized output exactly 1 MiB of UTF-8.
        var count = Objects(fill);
        var schema = Expanding(fill);
        var overhead = Utf8(Valid(schema, EmptyObjects(count)));

        var content = Valid(schema, EmptyObjects(count, new string('p', OutputLimit - overhead)));

        Utf8(content).ShouldBe(OutputLimit);
        Valid(schema, content).ShouldBe(content);
    }

    [Theory]
    [InlineData('d')]
    [InlineData('é')]
    public void NormalizedOutput_OneByteOverTheLimit_IsInvalid_NamingWhereItOverflowed(char fill)
    {
        var count = Objects(fill);
        var schema = Expanding(fill);
        var overhead = Utf8(Valid(schema, EmptyObjects(count)));

        var reason = Invalid(schema, EmptyObjects(count, new string('p', OutputLimit - overhead + 1)));

        reason.ShouldContain("$.list[" + (count - 1) + "].k3");
        reason.ShouldContain("1048576");
        reason.Length.ShouldBeLessThan(400);
    }

    [Fact]
    public void NormalizedOutput_LimitCountsUtf8BytesNotCharacters()
    {
        // Each é is written as two bytes, so about 524,300 of them pass the limit.
        var schema = Expanding();
        var overhead = Utf8(Valid(schema, EmptyObjects(200)));

        Invalid(schema, EmptyObjects(200, new string('é', ((OutputLimit - overhead) / 2) + 1))).ShouldContain("1048576");
    }

    [Fact]
    public void Output_LargerThanTheLimitBeforeDefaults_IsInvalid()
    {
        var schema = Props("""{"pad":{"type":"string"}}""");

        Invalid(schema, "{\"pad\":\"" + new string('p', OutputLimit) + "\"}").ShouldContain("1048576");
    }

    [Fact]
    public void CompactOutput_JustPastProductionCap_IsRejectedWithoutBuildingADom()
    {
        const string Item = """{"x":"aaaaaaaaaaaaaaaa"}""";
        var schema = Props("{}");
        var output = "{\"a\":[" + string.Join(",", Enumerable.Repeat(Item, OutputLimit / (Item.Length + 1) + 1)) + "]}";
        Utf8(output).ShouldBeInRange(OutputLimit + 1, OutputLimit + 32);
        Valid(schema, "{}"); // Exclude one-time serializer initialization from the allocation check.

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = schema.Validate(output);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        result.ShouldBeOfType<StructuredOutputResult.Invalid>().Reason.ShouldContain("1048576");
        allocated.ShouldBeLessThan(8L * OutputLimit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactOutput_ExactlyAtProductionCap_IsAccepted(bool formatted)
    {
        var schema = Props("{}");
        const string Prefix = "{\"a b\":[\"";
        const string Suffix = "\",0]}";
        var spaces = new string(' ', OutputLimit - Prefix.Length - Suffix.Length);
        var compact = Prefix + spaces + Suffix;
        var output = formatted ? "{\r\n\t\"a b\"\t : \n [ \"" + spaces + "\" ,\t0 \n] }" : compact;

        Valid(schema, output).ShouldBe(compact);
    }

    [Fact]
    public void CompactOutput_CountsPunctuationAndWhitespaceInsideStringsBeforeNormalization()
    {
        var schema = Props("{}");
        const string Prefix = "{\"a b\" : [\"\\u0061";
        const string Suffix = "\", 0]}";
        // Three formatting spaces do not count. The six-byte escape later serializes as
        // one byte, so the normalized output alone would fit even when compact input does not.
        var output = Prefix + new string(' ', OutputLimit + 4 - Prefix.Length - Suffix.Length) + Suffix;

        Invalid(schema, output).ShouldContain("1048576");
    }

    [Fact]
    public void CompactOutput_MalformedTailRetainsTheJsonError()
    {
        var schema = Props("{}");
        var output = "{\"a\":\"" + new string('a', OutputLimit) + "\",}";

        Invalid(schema, output).ShouldBe("output is not a valid JSON document");
    }

    [Theory]
    [InlineData("@")]
    [InlineData("{\"anyOf\":[{\"type\":\"string\"},@]}")]
    [InlineData("{\"oneOf\":[@,{\"type\":\"string\"}]}")]
    public void NormalizedOutput_FarPastTheLimit_IsRefusedBeforeItIsBuilt(string wrap)
    {
        // 4,000 empty objects (12 KB) would become about 16 MB; the refusal must come before that is built, also when
        // each item's defaults come from the union alternative it matched.
        var schema = Expanding(wrap: wrap);
        var output = EmptyObjects(4000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var reason = Invalid(schema, output);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        reason.ShouldContain("$.list[");
        reason.ShouldContain("1048576");
        allocated.ShouldBeLessThan(16L * OutputLimit);
    }

    [Fact]
    public void NormalizedOutput_PastTheLimitInsideAUnion_IsInvalid_NotAnotherAlternative()
    {
        // The first alternative matches but its normalized form is too large; the second, which adds nothing, must not
        // be taken instead.
        var schema = Props("{\"w\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"list\":" + ExpandingList() + "}},{\"type\":\"object\"}]}}");

        var reason = Invalid(schema, "{\"w\":{\"list\":[" + string.Join(",", Enumerable.Repeat("{}", 300)) + "]}}");

        reason.ShouldContain("$.w.list[");
        reason.ShouldContain("1048576");
    }

    /// <summary>
    /// A list whose items are a union of A, which fills in 600 KB and then fails its own <c>oneOf</c>, and B, which fills
    /// in 300 KB and matches.
    /// </summary>
    private static ResponseFormatSchema FailingAlternative(string keyword, bool matchingFirst)
    {
        var a = "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\",\"default\":\"" + new string('a', 600_000) + "\"}},\"oneOf\":[{\"required\":[\"zz\"]}]}";
        var b = "{\"type\":\"object\",\"properties\":{\"b\":{\"type\":\"string\",\"default\":\"" + new string('b', 300_000) + "\"}}}";
        var branches = matchingFirst ? b + "," + a : a + "," + b;
        return Props("{\"list\":{\"type\":\"array\",\"items\":{\"" + keyword + "\":[" + branches + "]}}}");
    }

    [Theory]
    [InlineData("anyOf", false)]
    [InlineData("oneOf", false)]
    [InlineData("oneOf", true)]
    public void FailedAlternative_FilledInDefaults_AreNotChargedToTheResult(string keyword, bool matchingFirst)
    {
        // Two items: what A fills in before failing (1.2 MB over both, and 600 KB on top of the 600 KB already kept when the
        // value is checked again) is discarded, so the 600 KB result is valid.
        var content = Valid(FailingAlternative(keyword, matchingFirst), """{"list":[{},{}]}""");

        var list = JsonNode.Parse(content)!["list"]!.AsArray();
        list.Count.ShouldBe(2);
        list.ShouldAllBe(item => item!["b"]!.GetValue<string>().Length == 300_000 && !item.AsObject().ContainsKey("a"));
        Utf8(content).ShouldBeLessThan(OutputLimit);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public void DiscardedDefaults_ChargeWorkOncePerInsertion_PerValidation(string keyword)
    {
        // The inner anyOf keeps exactly 8 KiB ("a":"..." including the quotes and colon), then oneOf fails.
        // Moving that charge out of the inner trial is not another insertion. The fallback keeps nothing.
        var fill = "{\"properties\":{\"a\":{\"default\":\"" + new string('x', 8192 - 6) + "\"}}}";
        var trial = "{\"anyOf\":[" + fill + "],\"oneOf\":[{\"required\":[\"missing\"]}]}";
        var schema = Props("{\"list\":{\"type\":\"array\",\"items\":{\"" + keyword + "\":[" + trial + ",{}]}}}");

        var atLimit = EmptyObjects(1024);
        Valid(schema, atLimit).ShouldBe(atLimit);
        var reason = Invalid(schema, EmptyObjects(1025));

        reason.ShouldContain("$.list[1024].a");
        reason.ShouldContain("8388608");
    }

    [Fact]
    public void DiscardedBranchCopies_ShareWorkWithInsertedDefaults()
    {
        // One 128 KiB default plus 63 copies (and their JSON overhead) exceed 8 MiB only together.
        const string Trial = """{"properties":{"payload":{"type":"array"},"x":{"default":1}},"oneOf":[{"required":["missing"]}]}""";
        var branches = string.Join(",", Enumerable.Repeat(Trial, 63));
        var schema = Schema("{\"type\":\"object\",\"properties\":{\"payload\":{\"default\":[\"" + new string('p', 128 * 1024)
            + "\"]}},\"oneOf\":[" + branches + ",{}]}");

        var reason = Invalid(schema, "{}");

        reason.ShouldContain("$");
        reason.ShouldContain("8388608");
    }

    [Fact]
    public void ReadOnlyAlternatives_DoNotCopyKnownOrUnknownSubtrees()
    {
        const string Trial = """{"properties":{"known":{"type":"array"}},"required":["missing"]}""";
        var branches = string.Join(",", Enumerable.Repeat(Trial, 100));
        var schema = Schema("{\"type\":\"object\",\"anyOf\":[" + branches + ",{}]}");
        var array = "[" + string.Join(",", Enumerable.Repeat("0", 2048)) + "]";
        var output = "{\"known\":" + array + ",\"unknown\":" + array + "}";

        var before = GC.GetAllocatedBytesForCurrentThread();
        var content = Valid(schema, output);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        content.ShouldBe(output);
        allocated.ShouldBeLessThan(16L * OutputLimit);
    }

    [Fact]
    public void MinimalInstance_RequiredOnlyWithDefaults()
    {
        var schema = Props("""
            {"req":{"type":"string"},"opt":{"type":"integer"},"d":{"type":"integer","default":4},"rd":{"type":"string","default":"x"},
             "nested":{"type":"object","properties":{"a":{"type":"boolean"},"b":{"type":"string"}},"required":["a"]}}
            """, """["req","rd","nested"]""");

        var instance = schema.MinimalInstance();

        // Required properties only (a required default is its default); optional ones, with or without a default, stay out
        // until Validate normalizes.
        instance.ToJsonString().ShouldBe("""{"req":"","rd":"x","nested":{"a":false}}""");
        Valid(schema, instance.ToJsonString()).ShouldBe("""{"req":"","rd":"x","nested":{"a":false},"d":4}""");
    }

    [Fact]
    public void MinimalInstance_OneOfIntegerAndEnumZero_IsOne()
    {
        var schema = Props("""{"u":{"oneOf":[{"type":"integer"},{"enum":[0]}]}}""", """["u"]""");

        schema.MinimalInstance().ToJsonString().ShouldBe("""{"u":1}""");
    }

    [Fact]
    public void MinimalInstance_OneOfNumberAndInteger_IsNonInteger()
    {
        var schema = Props("""{"u":{"oneOf":[{"type":"number"},{"type":"integer"}]}}""", """["u"]""");

        schema.MinimalInstance().ToJsonString().ShouldBe("""{"u":0.5}""");
    }

    [Fact]
    public void MinimalInstance_OneOfIntegerArrayAndStringArray_IsArrayOfZero()
    {
        var schema = Props("""{"u":{"oneOf":[{"type":"array","items":{"type":"integer"}},{"type":"array","items":{"type":"string"}}]}}""", """["u"]""");

        schema.MinimalInstance().ToJsonString().ShouldBe("""{"u":[0]}""");
    }

    [Fact]
    public void MinimalInstance_OneOfObjectsIntegerVsNumber_IsHalf()
    {
        var schema = Props("""
            {"u":{"oneOf":[
              {"type":"object","properties":{"a":{"type":"integer"}},"required":["a"]},
              {"type":"object","properties":{"a":{"type":"number"}},"required":["a"]}]}}
            """, """["u"]""");

        schema.MinimalInstance().ToJsonString().ShouldBe("""{"u":{"a":0.5}}""");
    }

    [Fact]
    public void MinimalInstance_DefaultComesFirst_ThenScalarMinimums()
    {
        var schema = Props("""
            {"d":{"type":"string","default":"given"},"s":{"type":"string"},"i":{"type":"integer"},"n":{"type":"number"},"b":{"type":"boolean"},
             "l":{"type":"array","items":{"type":"integer"}},"e":{"enum":["p","q"]},"t":{"type":"null"}}
            """, """["d","s","i","n","b","l","e","t"]""");

        schema.MinimalInstance().ToJsonString()
            .ShouldBe("""{"d":"given","s":"","i":0,"n":0,"b":false,"l":[],"e":"p","t":null}""");
    }

    [Fact]
    public void MinimalInstance_EnumWithZeroMembersAndTypeMinimal_IsFound()
    {
        // The minimal value "" is not an enum member: the first valid candidate is the member itself.
        var schema = Props("""{"s":{"type":"string","enum":["only"]}}""", """["s"]""");

        schema.MinimalInstance().ToJsonString().ShouldBe("""{"s":"only"}""");
    }

    [Fact]
    public void MinimalInstance_AnyOfPicksFirstBranchValue()
    {
        var schema = Props("""{"u":{"anyOf":[{"type":"string"},{"type":"integer"}]}}""", """["u"]""");

        schema.MinimalInstance().ToJsonString().ShouldBe("""{"u":""}""");
    }

    public static TheoryData<string> NoValidCandidateSchemas() => new()
    {
        // an unsatisfiable union
        """{"type":"object","properties":{"u":{"oneOf":[{"type":"string"},{"type":"string"}]}},"required":["u"]}""",
        """{"type":"object","properties":{"u":{"type":"string","enum":[1]}},"required":["u"]}""",
        // satisfiable, but every valid instance lies past the 64-combination bound: eight required properties of eight
        // candidates each, and a oneOf whose only valid combination is the last (all properties' last candidate)
        BeyondTheBound(),
    };

    /// <summary>
    /// Seven required string properties with eight enum candidates each, in a root that also requires them all to equal
    /// their last member through a oneOf. The odometer enumerates 64 combinations, all in which only the last property
    /// varies, so no enumerated combination can satisfy the other six properties' last member.
    /// </summary>
    private static string BeyondTheBound()
    {
        var members = "[\"m1\",\"m2\",\"m3\",\"m4\",\"m5\",\"m6\",\"m7\",\"m8\"]";
        var props = string.Join(",", Enumerable.Range(0, 7).Select(i => "\"p" + i + "\":{\"enum\":" + members + "}"));
        var required = string.Join(",", Enumerable.Range(0, 7).Select(i => "\"p" + i + "\""));
        var last = string.Join(",", Enumerable.Range(0, 7).Select(i => "\"p" + i + "\":{\"enum\":[\"m8\"]}"));
        return "{\"type\":\"object\",\"properties\":{" + props + "},\"required\":[" + required + "],\"oneOf\":[{\"properties\":{" + last + "}}]}";
    }

    [Theory]
    [MemberData(nameof(NoValidCandidateSchemas))]
    public void MinimalInstance_NoValidCandidate_ReturnsFirst_FailsValidation(string schemaJson)
    {
        var schema = Schema(schemaJson);

        var instance = schema.MinimalInstance();

        schema.Validate(instance.ToJsonString()).ShouldBeOfType<StructuredOutputResult.Invalid>();
    }

    [Fact]
    public void MinimalInstance_PastTheBound_StillReturnsAnObject()
    {
        var schema = Schema(BeyondTheBound());

        var instance = schema.MinimalInstance();

        instance.Count.ShouldBe(7);
        instance["p0"]!.GetValue<string>().ShouldBe("m1");
    }

    public static TheoryData<int> Seeds()
    {
        var data = new TheoryData<int>();
        for (var seed = 1; seed <= 60; seed++) data.Add(seed);
        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MinimalInstance_Validates(int seed)
    {
        var random = new Random(seed);
        var schemaJson = new SchemaGenerator(random).Root();
        var schema = Schema(schemaJson);

        var instance = schema.MinimalInstance();

        schema.Validate(instance.ToJsonString()).ShouldBeOfType<StructuredOutputResult.Valid>(schemaJson);
    }

    /// <summary>
    /// Generates small schemas within the candidate bound. Each union's members are distinguishable (every branch has a
    /// value no other accepts), so one valid candidate always exists.
    /// </summary>
    private sealed class SchemaGenerator(Random random)
    {
        private int _depth;

        public string Root() => "{\"type\":\"object\",\"properties\":{" + Properties(random.Next(1, 4)) + "},\"required\":" + Required() + "}";

        private string _lastNames = "";
        private string Required() => _lastNames;

        private string Properties(int count)
        {
            var names = Enumerable.Range(0, count).Select(i => "p" + i).ToList();
            var requiredNames = names.Where(_ => random.Next(3) != 0).Select(n => "\"" + n + "\"");
            _lastNames = "[" + string.Join(",", requiredNames) + "]";
            return string.Join(",", names.Select(n => "\"" + n + "\":" + Node()));
        }

        private string Node()
        {
            _depth++;
            try
            {
                var choice = random.Next(_depth > 3 ? 6 : 11);
                return choice switch
                {
                    0 => "{\"type\":\"string\"}",
                    1 => "{\"type\":\"integer\"}",
                    2 => "{\"type\":\"number\"}",
                    3 => "{\"type\":\"boolean\"}",
                    4 => "{\"type\":[\"string\",\"null\"]}",
                    5 => "{\"enum\":[\"a\",1,true,null]}",
                    6 => "{\"type\":\"array\",\"items\":" + Node() + "}",
                    7 => "{\"type\":\"object\",\"properties\":{\"k\":" + Node() + ",\"j\":" + Node() + "},\"required\":[\"k\"]}",
                    8 => "{\"oneOf\":[{\"type\":\"integer\"},{\"type\":\"string\"},{\"enum\":[true]}]}",
                    9 => "{\"oneOf\":[{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"integer\"}},\"required\":[\"a\"]},{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"number\"}},\"required\":[\"a\"]}]}",
                    _ => "{\"anyOf\":[{\"type\":\"array\",\"items\":{\"type\":\"integer\"}},{\"type\":\"null\"}],\"default\":null}",
                };
            }
            finally
            {
                _depth--;
            }
        }
    }
}
