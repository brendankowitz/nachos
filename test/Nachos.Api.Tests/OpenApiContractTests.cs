using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nachos.Api.Json;
using Shouldly;

namespace Nachos.Api.Tests;

public sealed class OpenApiContractTests : ApiTest
{
    [Fact]
    public void HttpAndGeneratedSerializers_BothUseStrictNumbers()
    {
        Factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions.NumberHandling
            .ShouldBe(JsonNumberHandling.Strict);
        NachosJsonContext.Default.Options.NumberHandling.ShouldBe(JsonNumberHandling.Strict);
    }

    [Theory]
    [InlineData("Workspace")]
    [InlineData("Peer")]
    [InlineData("Session")]
    [InlineData("Message")]
    [InlineData("WorkspaceCreate")]
    [InlineData("WorkspaceUpdate")]
    [InlineData("PeerCreate")]
    [InlineData("PeerUpdate")]
    [InlineData("PeerGet")]
    [InlineData("SessionCreate")]
    [InlineData("SessionUpdate")]
    [InlineData("SessionPeerConfig")]
    [InlineData("WorkspaceConfiguration")]
    [InlineData("SessionConfiguration")]
    [InlineData("MessageConfiguration")]
    [InlineData("MessageCreate")]
    [InlineData("MessageBatchCreate")]
    [InlineData("MessageUpdate")]
    [InlineData("SummaryConfiguration")]
    [InlineData("ReasoningConfiguration")]
    [InlineData("PeerCardConfiguration")]
    [InlineData("DreamConfiguration")]
    [InlineData("DialecticConfiguration")]
    [InlineData("Page_Workspace_")]
    [InlineData("Page_Peer_")]
    [InlineData("Page_Session_")]
    [InlineData("Page_Message_")]
    [InlineData("Conclusion")]
    [InlineData("ConclusionCreate")]
    [InlineData("ConclusionBatchCreate")]
    [InlineData("ConclusionGet")]
    [InlineData("ConclusionQuery")]
    [InlineData("PeerCardSet")]
    [InlineData("PeerCardResponse")]
    [InlineData("PeerRepresentationGet")]
    [InlineData("RepresentationResponse")]
    [InlineData("PeerContext")]
    [InlineData("QueueStatus")]
    [InlineData("SessionQueueStatus")]
    [InlineData("Page_Conclusion_")]
    [InlineData("WorkspaceSessionGet")]
    [InlineData("MessageSearchOptions")]
    [InlineData("WorkspaceMessageSearchOptions")]
    [InlineData("SessionContext")]
    [InlineData("SessionSummaries")]
    [InlineData("Summary")]
    [InlineData("DialecticOptions")]
    [InlineData("Evidence")]
    [InlineData("EvidenceObservation")]
    [InlineData("EvidenceMessageRef")]
    [InlineData("EvidenceToolCall")]
    public async Task Schemas_MatchManifestTypesNullabilityRequirednessAndBounds(string name)
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "honcho-v3-wire.json")));
        var expected = manifest.RootElement.GetProperty("schemas").GetProperty(name);
        var actual = document.GetProperty("components").GetProperty("schemas").GetProperty(SchemaName(name));
        Required(actual).Order().ShouldBe(Required(expected).Order(), name);
        var properties = actual.GetProperty("properties");
        properties.EnumerateObject().Select(p => p.Name).Order()
            .ShouldBe(expected.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(), name);
        foreach (var property in expected.GetProperty("properties").EnumerateObject())
        {
            AssertProperty(document, name + "." + property.Name, properties.GetProperty(property.Name), property.Value);
        }
    }

    [Theory]
    [InlineData("WorkspaceCreate", "metadata")]
    [InlineData("WorkspaceCreate", "configuration")]
    [InlineData("SummaryConfiguration", "messages_per_short_summary")]
    [InlineData("SummaryConfiguration", "messages_per_long_summary")]
    [InlineData("MessageBatchCreate", "messages")]
    [InlineData("Message", "token_count")]
    [InlineData("Page_Message_", "page")]
    [InlineData("Page_Message_", "size")]
    [InlineData("Page_Message_", "total")]
    [InlineData("Page_Message_", "pages")]
    public async Task FindingFields_AreCheckedIndependently(string name, string field)
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "honcho-v3-wire.json")));
        AssertProperty(document, name + "." + field,
            document.GetProperty("components").GetProperty("schemas").GetProperty(SchemaName(name)).GetProperty("properties").GetProperty(field),
            manifest.RootElement.GetProperty("schemas").GetProperty(name).GetProperty("properties").GetProperty(field));
    }

    [Theory]
    [InlineData("messages_per_short_summary", 10)]
    [InlineData("messages_per_long_summary", 20)]
    public async Task SummaryNumbers_RejectStringsAndBelowMinimum_AcceptNumericMinimum(string field, int minimum)
    {
        var number = minimum.ToString(CultureInfo.InvariantCulture);
        var below = (minimum - 1).ToString(CultureInfo.InvariantCulture);
        Location(await Post("/v3/workspaces",
            $$$$"""{"id":"w","configuration":{"summary":{"{{{{field}}}}":"{{{{number}}}}"}}}""", 422),
            "body", "configuration", "summary", field);
        await Post("/v3/workspaces",
            $$$$"""{"id":"w","configuration":{"summary":{"{{{{field}}}}":{{{{below}}}}}}}""", 422);
        Ids(await Post("/v3/workspaces/list")).ShouldBeEmpty();
        var workspace = await Post("/v3/workspaces",
            $$$$"""{"id":"w","configuration":{"summary":{"{{{{field}}}}":{{{{number}}}}}}}""");
        workspace.GetProperty("configuration").GetProperty("summary").GetProperty(field).GetInt32().ShouldBe(minimum);
    }

    [Theory]
    [InlineData(0, 422)]
    [InlineData(1, 201)]
    [InlineData(100, 201)]
    [InlineData(101, 422)]
    public async Task BatchCount_MatchesDeclaredBoundsWithoutRejectedMutation(int count, int status)
    {
        await SeedSession();
        var messages = string.Join(',', Enumerable.Repeat("""{"content":"a","peer_id":"p"}""", count));
        await Post(M, "{\"messages\":[" + messages + "]}", status);
        (await Post(M + "/list")).GetProperty("total").GetInt32().ShouldBe(status == 201 ? count : 0);
        if (status == 422)
        {
            Ids(await Send(HttpMethod.Get, S + "/peers")).ShouldBeEmpty();
            Ids(await Post(W + "/peers/list")).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task SessionCreate_AdvertisesConditionalScopeDeferralAndValidation()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var operation = document.GetProperty("paths").GetProperty("/v3/workspaces/{workspace_id}/sessions").GetProperty("post");
        var description = operation.GetProperty("description").GetString()!;
        description.ShouldContain("nonempty");
        description.ShouldContain("501");
        description.ShouldContain("M6");
        description.ShouldContain("mutation");
        foreach (var status in new[] { "200", "422", "501" })
        {
            operation.GetProperty("responses").TryGetProperty(status, out _).ShouldBeTrue(status);
        }
        operation.GetProperty("responses").GetProperty("422").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").GetProperty("oneOf").GetArrayLength().ShouldBe(2);
        var deferred = operation.GetProperty("responses").GetProperty("501").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        References(deferred).ShouldContain("#/components/schemas/ErrorResponse");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task SessionCreate_NullAndEmptyScopesRemainAccepted(string scopes)
    {
        await Post("/v3/workspaces", """{"id":"w"}""");
        await Post(W + "/sessions", $$"""{"id":"s","scopes":{{scopes}}}""");
        Ids(await Post(W + "/sessions/list")).ShouldBe(["s"]);
    }

    [Fact]
    public async Task SessionCreate_NonemptyScopeDeferralMutatesNeitherSessionNorPeers()
    {
        await Post("/v3/workspaces", """{"id":"w"}""");
        await Post(W + "/sessions", """{"id":"s","peers":{"p":{}},"scopes":["later"]}""", 501);
        Ids(await Post(W + "/sessions/list")).ShouldBeEmpty();
        Ids(await Post(W + "/peers/list")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/v3/workspaces", "200", "Workspace", false)]
    [InlineData("/v3/workspaces/{workspace_id}/peers", "200", "Peer", false)]
    [InlineData("/v3/workspaces/{workspace_id}/sessions", "200", "Session", false)]
    [InlineData("/v3/workspaces/{workspace_id}/sessions/{session_id}/messages", "201", "Message", true)]
    [InlineData("/v3/workspaces/list", "200", "PageOfWorkspace", false)]
    [InlineData("/v3/workspaces/{workspace_id}/peers/list", "200", "PageOfPeer", false)]
    [InlineData("/v3/workspaces/{workspace_id}/sessions/list", "200", "PageOfSession", false)]
    [InlineData("/v3/workspaces/{workspace_id}/sessions/{session_id}/messages/list", "200", "PageOfMessage", false)]
    public async Task SuccessfulOperations_ReferenceTheValidatedResponseShapes(string path, string status, string schema, bool array)
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var response = document.GetProperty("paths").GetProperty(path).GetProperty("post")
            .GetProperty("responses").GetProperty(status).GetProperty("content").GetProperty("application/json").GetProperty("schema");
        if (array)
        {
            Types(document, response).ShouldBe(["array"]);
            response = response.GetProperty("items");
        }
        References(response).ShouldBe(["#/components/schemas/" + schema]);
    }

    [Fact]
    public async Task PeerChat_200_AdvertisesJsonAnswerAndEventStreamFrames()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var content = document.GetProperty("paths").GetProperty("/v3/workspaces/{workspace_id}/peers/{peer_id}/chat")
            .GetProperty("post").GetProperty("responses").GetProperty("200").GetProperty("content");

        content.EnumerateObject().Select(media => media.Name).Order().ShouldBe(["application/json", "text/event-stream"]);
        References(content.GetProperty("application/json").GetProperty("schema"))
            .ShouldBe(["#/components/schemas/DialecticResponse"]);
        References(content.GetProperty("text/event-stream").GetProperty("schema"))
            .ShouldBe(["#/components/schemas/DialecticStreamFrame"]);
        foreach (var name in new[] { "DialecticResponse", "DialecticStreamFrame" })
        {
            document.GetProperty("components").GetProperty("schemas").TryGetProperty(name, out _).ShouldBeTrue(name);
        }
    }

    [Fact]
    public async Task DialecticEnums_Pinned()
    {
        var schemas = (await Send(HttpMethod.Get, "/openapi/v1.json")).GetProperty("components").GetProperty("schemas");

        Enum(schemas.GetProperty("EvidenceObservation").GetProperty("properties").GetProperty("level"))
            .ShouldBe(["explicit", "deductive", "inductive", "contradiction"]);
        Enum(schemas.GetProperty("DialecticOptions").GetProperty("properties").GetProperty("reasoning_level"))
            .ShouldBe(["minimal", "low", "medium", "high", "max"]);
    }

    [Fact]
    public async Task DialecticScope_PreservesWireShapeAndDocumentsCurrentRestriction()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var scope = document.GetProperty("components").GetProperty("schemas").GetProperty("DialecticOptions")
            .GetProperty("properties").GetProperty("scope");

        Types(document, scope).Order().ShouldBe(["array", "null", "string"]);
        Types(document, scope.GetProperty("items")).ShouldBe(["string"]);
        scope.GetProperty("minItems").GetInt32().ShouldBe(1);
        scope.GetProperty("maxItems").GetInt32().ShouldBe(100);
        var description = scope.GetProperty("description").GetString().ShouldNotBeNull();
        description.ShouldContain("omit this field or send null");
        description.ShouldContain("422");
        // The string member has no length bound.
        scope.TryGetProperty("minLength", out _).ShouldBeFalse();
        scope.TryGetProperty("maxLength", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ScheduleDreamListsNoContentNotFoundConflictAndUnprocessable()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var operation = document.GetProperty("paths").GetProperty("/v3/workspaces/{workspace_id}/schedule_dream").GetProperty("post");
        var responses = operation.GetProperty("responses");

        responses.EnumerateObject().Select(response => response.Name).Order().ShouldBe(["204", "404", "409", "422"]);
        responses.GetProperty("204").TryGetProperty("content", out _).ShouldBeFalse();
        References(responses.GetProperty("404").GetProperty("content").GetProperty("application/json").GetProperty("schema"))
            .ShouldBe(["#/components/schemas/ErrorResponse"]);
        References(responses.GetProperty("409").GetProperty("content").GetProperty("application/json").GetProperty("schema"))
            .ShouldBe(["#/components/schemas/ErrorResponse"]);
        References(operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema"))
            .ShouldBe(["#/components/schemas/ScheduleDreamRequest"]);

        // The manifest's flat schema has no inline enum for a referenced type, so this pins the request body directly:
        // the manifest's required set, its property names and nullability, and the DreamType wire names.
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "honcho-v3-wire.json")));
        var wire = manifest.RootElement.GetProperty("schemas").GetProperty("ScheduleDreamRequest");
        var schema = document.GetProperty("components").GetProperty("schemas").GetProperty("ScheduleDreamRequest");
        Required(schema).Order().ShouldBe(Required(wire).Order());
        var properties = schema.GetProperty("properties");
        properties.EnumerateObject().Select(p => p.Name).Order()
            .ShouldBe(wire.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
        Types(document, properties.GetProperty("rebuild")).ShouldBe(["boolean"]);
        Types(document, properties.GetProperty("observed")).Order().ShouldBe(["null", "string"]);
        Types(document, properties.GetProperty("session_id")).Order().ShouldBe(["null", "string"]);
        Types(document, properties.GetProperty("observer")).ShouldBe(["string"]);
        Enum(properties.GetProperty("dream_type"))
            .ShouldBe(manifest.RootElement.GetProperty("schemas").GetProperty("DreamType").GetProperty("enum")
                .EnumerateArray().Select(value => value.GetString()!));
    }

    [Fact]
    public async Task DeleteConclusionListsConflict409()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var responses = document.GetProperty("paths").GetProperty("/v3/workspaces/{workspace_id}/conclusions/{conclusion_id}")
            .GetProperty("delete").GetProperty("responses");

        responses.EnumerateObject().Select(response => response.Name).Order().ShouldBe(["204", "409", "422"]);
        References(responses.GetProperty("409").GetProperty("content").GetProperty("application/json").GetProperty("schema"))
            .ShouldBe(["#/components/schemas/ErrorResponse"]);
    }

    private static string[] Enum(JsonElement schema) =>
        [.. schema.GetProperty("enum").EnumerateArray().Select(value => value.GetString()!)];

    private static string SchemaName(string name) => name.StartsWith("Page_", StringComparison.Ordinal)
        ? "PageOf" + name[5..^1] : name;

    private static void AssertProperty(JsonElement document, string name, JsonElement field, JsonElement wire)
    {
        var type = wire.TryGetProperty("type", out var declared) ? declared.GetString()! : "object";
        var nullable = wire.TryGetProperty("nullable", out var nullFlag) && nullFlag.GetBoolean();
        // The manifest writes a union as "array|string".
        var types = type.Split('|');
        Types(document, field).Distinct().Order()
            .ShouldBe((nullable ? [.. types, "null"] : types).Order(), name);
        if (types.Length > 1)
        {
            // The manifest's flattened bounds do not say which member of a union they bound.
            return;
        }
        foreach (var (manifestBound, schemaBound) in type switch
        {
            "array" => new[] { ("min", "minItems"), ("max", "maxItems") },
            "string" => [("min", "minLength"), ("max", "maxLength")],
            _ => [("min", "minimum"), ("max", "maximum")],
        })
        {
            if (wire.TryGetProperty(manifestBound, out var bound))
            {
                field.TryGetProperty(schemaBound, out var value).ShouldBeTrue(name + "." + schemaBound);
                value.GetDecimal().ShouldBe(bound.GetDecimal());
            }
        }
        if (wire.TryGetProperty("pattern", out var pattern))
        {
            field.GetProperty("pattern").GetString().ShouldBe(pattern.GetString());
        }
        if (wire.TryGetProperty("ref", out var reference))
        {
            var target = type switch
            {
                "array" => field.GetProperty("items"),
                "object" when declared.ValueKind == JsonValueKind.String => field.GetProperty("additionalProperties"),
                _ => field,
            };
            References(target).ShouldContain("#/components/schemas/" + reference.GetString());
        }
    }

    private static IEnumerable<string> Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(value => value.GetString()!) : [];

    private static JsonElement[] Alternatives(JsonElement schema) =>
        schema.TryGetProperty("oneOf", out var union) || schema.TryGetProperty("anyOf", out union)
            ? union.EnumerateArray().ToArray() : [];

    private static IEnumerable<string> References(JsonElement schema) =>
        schema.TryGetProperty("$ref", out var reference)
            ? [reference.GetString()!] : Alternatives(schema).SelectMany(References);

    private static IEnumerable<string> Types(JsonElement document, JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            const string prefix = "#/components/schemas/";
            var path = reference.GetString()!;
            path.ShouldStartWith(prefix);
            return Types(document, document.GetProperty("components").GetProperty("schemas").GetProperty(path[prefix.Length..]));
        }
        if (schema.TryGetProperty("type", out var type))
        {
            return type.ValueKind == JsonValueKind.String
                ? [type.GetString()!] : type.EnumerateArray().Select(value => value.GetString()!);
        }
        var alternatives = Alternatives(schema);
        alternatives.ShouldNotBeEmpty("A schema must declare its type, a reference, or a union.");
        return alternatives.SelectMany(value => Types(document, value));
    }
}
