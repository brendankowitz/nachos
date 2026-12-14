using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Contracts;
using Shouldly;

namespace Nachos.Abstractions.Tests;

public sealed class DialecticContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static readonly Evidence EmptyEvidence = new([], [], [], null);

    [Fact]
    public void Options_RoundTripsManifestNames()
    {
        var options = new DialecticOptions("q", "high", true, new JsonObject { ["type"] = "object" }, true, "s", "t",
            new JsonObject { ["session_id"] = "s" }, JsonValue.Create("scope"));

        var node = JsonSerializer.SerializeToNode(options)!.AsObject();

        node.Select(p => p.Key).ToHashSet(StringComparer.Ordinal).ShouldBe(WireManifest.Properties("DialecticOptions"), ignoreOrder: true);
        node["include_evidence"]!.GetValue<bool>().ShouldBeTrue();
        node["reasoning_level"]!.GetValue<string>().ShouldBe("high");
        JsonSerializer.Deserialize<DialecticOptions>(node.ToJsonString())!.ShouldSatisfyAllConditions(
            o => o.Query.ShouldBe("q"),
            o => o.ReasoningLevel.ShouldBe("high"),
            o => o.Stream.ShouldBeTrue(),
            o => o.ResponseFormat!["type"]!.GetValue<string>().ShouldBe("object"),
            o => o.IncludeEvidence.ShouldBeTrue(),
            o => o.SessionId.ShouldBe("s"),
            o => o.Target.ShouldBe("t"),
            o => o.Filters!["session_id"]!.GetValue<string>().ShouldBe("s"),
            o => o.Scope!.GetValue<string>().ShouldBe("scope"));
    }

    [Fact]
    public void Options_OmittedMembersTakeDefaults()
    {
        JsonSerializer.Deserialize<DialecticOptions>("""{"query":"q"}""")!.ShouldSatisfyAllConditions(
            o => o.ReasoningLevel.ShouldBe("low"),
            o => o.Stream.ShouldBeFalse(),
            o => o.IncludeEvidence.ShouldBeFalse(),
            o => o.ResponseFormat.ShouldBeNull(),
            o => o.Scope.ShouldBeNull());
    }

    [Fact]
    public void Response_ContentNullIsWritten() =>
        JsonSerializer.Serialize(new DialecticResponse(null, null)).ShouldBe("""{"content":null}""");

    [Fact]
    public void Response_EvidenceAbsentWhenNull()
    {
        JsonSerializer.Serialize(new DialecticResponse("a", null)).ShouldBe("""{"content":"a"}""");
        JsonSerializer.SerializeToNode(new DialecticResponse("a", EmptyEvidence))!.AsObject().ContainsKey("evidence").ShouldBeTrue();
    }

    [Fact]
    public void Frames_SerializeExactly()
    {
        JsonSerializer.Serialize(new DialecticStreamFrame(new DialecticDelta("hi"), false, null))
            .ShouldBe("""{"delta":{"content":"hi"},"done":false}""");
        JsonSerializer.Serialize(new DialecticStreamFrame(null, true, null)).ShouldBe("""{"done":true}""");
        JsonSerializer.Serialize(new DialecticStreamFrame(null, true, EmptyEvidence))
            .ShouldBe("""{"done":true,"evidence":{"conclusions":[],"messages":[],"tool_calls":[],"reasoning_trace_id":null}}""");
    }

    // Mirrors NachosHttpClient's private serializer settings, which make constructor parameters without defaults required.
    private static readonly JsonSerializerOptions ClientJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    // As the server writes it (DefaultIgnoreCondition.Never): nullable members are written as null, not omitted.
    private const string EvidenceJson =
        """{"conclusions":[{"id":"c","content":"x","observer_id":"p","observed_id":"q","session_id":null,"level":"explicit","source_ids":[],"created_at":"2026-01-02T03:04:05+00:00"}],"messages":[{"id":"m","session_id":"s","peer_id":"p","created_at":"2026-01-02T03:04:05+00:00"}],"tool_calls":[{"tool_name":"search_messages","tool_input":{"query":"q"}}],"reasoning_trace_id":null}""";

    private static void ShouldBeServerEvidence(Evidence? evidence) =>
        evidence.ShouldNotBeNull().ShouldSatisfyAllConditions(
            e => e.Conclusions.ShouldHaveSingleItem().SessionId.ShouldBeNull(),
            e => e.Messages.ShouldHaveSingleItem().Id.ShouldBe("m"),
            e => e.ToolCalls.ShouldHaveSingleItem().ToolName.ShouldBe("search_messages"),
            e => e.ReasoningTraceId.ShouldBeNull());

    [Fact]
    public void Response_ServerPayloadsReadUnderClientSettings()
    {
        var nullContent = JsonSerializer.Deserialize<DialecticResponse>("""{"content":null}""", ClientJson)!;
        nullContent.Content.ShouldBeNull();
        nullContent.Evidence.ShouldBeNull();

        var content = JsonSerializer.Deserialize<DialecticResponse>("""{"content":"x"}""", ClientJson)!;
        content.Content.ShouldBe("x");
        content.Evidence.ShouldBeNull();

        var withEvidence = JsonSerializer.Deserialize<DialecticResponse>($$"""{"content":"x","evidence":{{EvidenceJson}}}""", ClientJson)!;
        withEvidence.Content.ShouldBe("x");
        ShouldBeServerEvidence(withEvidence.Evidence);
    }

    [Fact]
    public void Frames_ServerPayloadsReadUnderClientSettings()
    {
        var delta = JsonSerializer.Deserialize<DialecticStreamFrame>("""{"delta":{"content":"a"},"done":false}""", ClientJson)!;
        delta.Delta.ShouldNotBeNull().Content.ShouldBe("a");
        delta.Done.ShouldBeFalse();
        delta.Evidence.ShouldBeNull();

        var done = JsonSerializer.Deserialize<DialecticStreamFrame>("""{"done":true}""", ClientJson)!;
        done.Delta.ShouldBeNull();
        done.Done.ShouldBeTrue();
        done.Evidence.ShouldBeNull();

        var doneWithEvidence = JsonSerializer.Deserialize<DialecticStreamFrame>($$"""{"done":true,"evidence":{{EvidenceJson}}}""", ClientJson)!;
        doneWithEvidence.Done.ShouldBeTrue();
        doneWithEvidence.Delta.ShouldBeNull();
        ShouldBeServerEvidence(doneWithEvidence.Evidence);
    }

    [Fact]
    public void Frames_DoneIsRequiredUnderClientSettings()
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<DialecticStreamFrame>("{}", ClientJson));
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<DialecticStreamFrame>("""{"delta":{"content":"a"}}""", ClientJson));
    }

    [Fact]
    public void Evidence_EmptyListsAreWritten()
    {
        var node = JsonSerializer.SerializeToNode(EmptyEvidence)!.AsObject();

        node.Select(p => p.Key).ToHashSet(StringComparer.Ordinal).ShouldBe(WireManifest.Properties("Evidence"), ignoreOrder: true);
        node["conclusions"]!.AsArray().ShouldBeEmpty();
        node["messages"]!.AsArray().ShouldBeEmpty();
        node["tool_calls"]!.AsArray().ShouldBeEmpty();
        node.ContainsKey("reasoning_trace_id").ShouldBeTrue();
    }

    [Fact]
    public void EvidenceRows_SerializeManifestFields()
    {
        var observation = JsonSerializer.SerializeToNode(new EvidenceObservation("c", "x", "p", "q", null, "explicit", [], Now))!.AsObject();
        var message = JsonSerializer.SerializeToNode(new EvidenceMessageRef("m", "s", "p", Now))!.AsObject();
        var call = JsonSerializer.SerializeToNode(new EvidenceToolCall("search_messages", new JsonObject { ["query"] = "q" }))!.AsObject();

        observation.Select(p => p.Key).ToHashSet(StringComparer.Ordinal).ShouldBe(WireManifest.Properties("EvidenceObservation"), ignoreOrder: true);
        message.Select(p => p.Key).ToHashSet(StringComparer.Ordinal).ShouldBe(WireManifest.Properties("EvidenceMessageRef"), ignoreOrder: true);
        call.Select(p => p.Key).ToHashSet(StringComparer.Ordinal).ShouldBe(WireManifest.Properties("EvidenceToolCall"), ignoreOrder: true);
        observation["source_ids"]!.AsArray().ShouldBeEmpty();
        observation["session_id"].ShouldBeNull();
    }
}
