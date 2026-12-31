using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Core.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class DialecticRequestReaderTests
{
    private static DialecticRequest Read(DialecticOptions options) => DialecticRequestReader.Read("w", "p", options);

    private static ValidationError Rejected(DialecticOptions options) =>
        Should.Throw<RequestValidationException>(() => Read(options)).Errors.ShouldHaveSingleItem();

    private static JsonObject Filters(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void ReasoningLevelAbsent_IsLow() => Read(new("q")).Level.ShouldBe(ReasoningLevel.Low);

    [Fact]
    public void PreparingAgainWithMutatedOptionsDoesNotReuseEarlierSchema()
    {
        var options = new DialecticOptions("q", ResponseFormat: new JsonObject { ["type"] = "object" });
        var prepared = DialecticRequestReader.Prepare("w", "p", options);

        options.ResponseFormat!["type"] = "string";

        prepared.Format.ShouldNotBeNull().ModelSchema.GetProperty("type").GetString().ShouldBe("object");
        Should.Throw<RequestValidationException>(() => DialecticRequestReader.Prepare("w", "p", options))
            .Errors.ShouldHaveSingleItem().Loc.ShouldBe(["body", "response_format", "type"]);
    }

    [Theory]
    [InlineData("minimal", ReasoningLevel.Minimal)]
    [InlineData("low", ReasoningLevel.Low)]
    [InlineData("medium", ReasoningLevel.Medium)]
    [InlineData("high", ReasoningLevel.High)]
    [InlineData("max", ReasoningLevel.Max)]
    public void ReasoningLevel_FiveNamesRoundTrip(string name, ReasoningLevel level)
    {
        Read(new("q", name)).Level.ShouldBe(level);
        ReasoningLevels.Name(level).ShouldBe(name);
        ReasoningLevels.Parse(name).ShouldBe(level);
    }

    [Theory]
    [InlineData("extreme")]
    [InlineData("LOW")]
    [InlineData("")]
    [InlineData(null)]
    public void ReasoningLevelUnknown_422(string? level)
    {
        var error = Rejected(new("q", level!));

        error.Loc.ShouldBe(["body", "reasoning_level"]);
        error.Type.ShouldBe("enum");
    }

    [Fact]
    public void QueryBounds_422()
    {
        Rejected(new("")).Loc.ShouldBe(["body", "query"]);
        Rejected(new(null!)).Loc.ShouldBe(["body", "query"]);
        Rejected(new(new string('a', 10_001))).Loc.ShouldBe(["body", "query"]);
        Rejected(new(string.Concat(Enumerable.Repeat("😀", 10_001)))).Loc.ShouldBe(["body", "query"]);

        Read(new("a")).Query.ShouldBe("a");
        var astral = string.Concat(Enumerable.Repeat("😀", 10_000));
        Read(new(astral)).Query.ShouldBe(astral);
    }

    [Fact]
    public void Scope_OmittedOrNull_NoScope()
    {
        Should.NotThrow(() => Read(new("q")));
        Should.NotThrow(() => Read(new("q", Scope: JsonNode.Parse("null"))));
    }

    [Theory]
    [InlineData("\"s\"", false)]
    [InlineData("[\"s\"]", true)]
    public void Scope_IsKeptToResolve_AndShowsNothingUntilThen(string scope, bool isList)
    {
        var request = Read(new("q", Scope: JsonNode.Parse(scope)));

        request.Scope.ShouldNotBeNull().IsList.ShouldBe(isList);
        request.Scope.Names.ShouldBe(["s"]);
        request.Policy.SessionAllowlist.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"query":"q","scope":[]}""")]
    [InlineData("""{"query":"q","scope":"s","session_id":"s1"}""")]
    [InlineData("""{"query":"q","scope":"s","filters":{"session_id":["s1"]}}""")]
    public void Scope_Empty_OrBesideAnotherRestriction_422(string body) =>
        Should.Throw<RequestValidationException>(() => Read(JsonSerializer.Deserialize<DialecticOptions>(body)!))
            .Errors.ShouldHaveSingleItem().Loc.ShouldBe(["body", "scope"]);

    [Fact]
    public void SessionIdOutsideAllowlist_422() =>
        Rejected(new("q", SessionId: "s3", Filters: Filters("""{"session_id":["s1","s2"]}""")))
            .Loc.ShouldBe(["body", "session_id"]);

    [Fact]
    public void SessionIdAndAllowlist_Intersect()
    {
        var request = Read(new("q", SessionId: "s1", Filters: Filters("""{"session_id":["s1","s2"]}""")));

        request.SessionName.ShouldBe("s1");
        request.Policy.SessionAllowlist.ShouldNotBeNull().ShouldBe(["s1"]);
    }

    [Fact]
    public void Policy_FollowsWhatTheCallerNamed()
    {
        Read(new("q")).Policy.ShouldBeSameAs(VisibilityPolicy.Unrestricted);
        Read(new("q", Filters: Filters("{}"))).Policy.ShouldBeSameAs(VisibilityPolicy.Unrestricted);
        Read(new("q", SessionId: "s1")).Policy.SessionAllowlist.ShouldNotBeNull().ShouldBe(["s1"]);
        Read(new("q", Filters: Filters("""{"session_id":["a","b"]}"""))).Policy.SessionAllowlist.ShouldNotBeNull()
            .OrderBy(s => s, StringComparer.Ordinal).ShouldBe(["a", "b"]);
        Read(new("q", Filters: Filters("""{"session_id":[]}"""))).Policy.SessionAllowlist.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public void TargetDefaultsToPeer()
    {
        var request = Read(new("q"));

        request.WorkspaceName.ShouldBe("w");
        request.ObserverName.ShouldBe("p");
        request.ObservedName.ShouldBe("p");
        Read(new("q", Target: "t")).ObservedName.ShouldBe("t");
    }

    [Fact]
    public void CarriesTheRequestFlagsAndSchema()
    {
        var schema = new JsonObject { ["type"] = "object" };

        var request = Read(new("q", IncludeEvidence: true, ResponseFormat: schema));

        request.IncludeEvidence.ShouldBeTrue();
        request.ResponseFormat.ShouldBeSameAs(schema);
        Read(new("q")).IncludeEvidence.ShouldBeFalse();
    }

    [Theory]
    [InlineData("bad id", "p", null, null)]
    [InlineData("w", "bad id", null, null)]
    [InlineData("w", "p", "bad id", null)]
    [InlineData("w", "p", null, "bad id")]
    public void MalformedIds_AreRejected(string workspace, string peer, string? target, string? session) =>
        Should.Throw<NachosValidationException>(() =>
            DialecticRequestReader.Read(workspace, peer, new("q", Target: target, SessionId: session)));
}
