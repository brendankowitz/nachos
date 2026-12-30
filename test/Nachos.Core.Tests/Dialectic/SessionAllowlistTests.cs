using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class SessionAllowlistTests
{
    [Theory]
    [InlineData(false, 100)]
    [InlineData(false, 101)]
    [InlineData(true, 100)]
    [InlineData(true, 101)]
    public void RawAllowlist_ChecksCountBeforeBinding(bool useIn, int count)
    {
        var array = "[" + string.Join(",", Enumerable.Repeat("\"s\"", count)) + "]";
        var sessions = useIn ? "{\"in\":" + array + "}" : array;
        using var document = JsonDocument.Parse("{\"session_id\":" + sessions + "}");

        if (count == 100)
        {
            SessionAllowlist.CheckRaw(document.RootElement);
            return;
        }

        var detail = Should.Throw<RequestValidationException>(() => SessionAllowlist.CheckRaw(document.RootElement))
            .Errors.ShouldHaveSingleItem();
        detail.Loc.ShouldBe(["body", "filters", "session_id"]);
        detail.Type.ShouldBe("too_long");
    }

    [Fact]
    public void InvalidFilterString_PreservesValidationDetail()
    {
        var filters = new JsonObject { ["session_id"] = "\uD800" };

        var detail = Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(filters)).Errors.ShouldHaveSingleItem();

        detail.Loc.ShouldBe(["body", "filters"]);
        detail.Msg.ShouldContain("unpaired surrogate");
    }

    private static JsonObject Filters(string json) => JsonNode.Parse(json)!.AsObject();

    private static ValidationError Rejected(string json)
    {
        var error = Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(Filters(json)));
        return error.Errors.ShouldHaveSingleItem();
    }

    [Fact]
    public void String_ListAndIn_AreEquivalent()
    {
        SessionAllowlist.Parse(Filters("""{"session_id":"a"}""")).ShouldBe(["a"]);
        SessionAllowlist.Parse(Filters("""{"session_id":["a","b"]}""")).ShouldBe(["a", "b"]);
        SessionAllowlist.Parse(Filters("""{"session_id":{"in":["a","b"]}}""")).ShouldBe(["a", "b"]);
    }

    [Fact]
    public void EmptyList_IsEmptyAllowlist()
    {
        SessionAllowlist.Parse(Filters("""{"session_id":[]}""")).ShouldNotBeNull().ShouldBeEmpty();
        SessionAllowlist.Parse(Filters("""{"session_id":{"in":[]}}""")).ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public void EmptyObject_IsNoAllowlist()
    {
        SessionAllowlist.Parse(Filters("{}")).ShouldBeNull();
        SessionAllowlist.Parse(null).ShouldBeNull();
    }

    [Theory]
    [InlineData("""{"peer_id":"a"}""", "peer_id")]
    [InlineData("""{"session_id":"a","content":"x"}""", "content")]
    public void OtherKey_422(string json, string key) =>
        Rejected(json).Loc.ShouldBe(["body", "filters", key]);

    [Theory]
    [InlineData("""{"session_id":1}""")]
    [InlineData("""{"session_id":true}""")]
    [InlineData("""{"session_id":{"x":"a"}}""")]
    [InlineData("""{"session_id":{}}""")]
    [InlineData("""{"session_id":[["a"]]}""")]
    [InlineData("""{"session_id":[1]}""")]
    [InlineData("""{"session_id":[null]}""")]
    [InlineData("""{"session_id":null}""")]
    [InlineData("""{"session_id":{"in":"a"}}""")]
    [InlineData("""{"session_id":{"in":null}}""")]
    public void OtherShape_422(string json) =>
        Rejected(json).Loc.Take(3).ShouldBe(["body", "filters", "session_id"]);

    [Fact]
    public void InWithSiblingKey_422() =>
        Rejected("""{"session_id":{"in":["a"],"x":1}}""").Loc.ShouldBe(["body", "filters", "session_id", "x"]);

    [Fact]
    public void MalformedId_422WithIndex()
    {
        Rejected("""{"session_id":["a","bad id"]}""").Loc.ShouldBe(["body", "filters", "session_id", 1]);
        Rejected("""{"session_id":{"in":["a","b","bad id"]}}""").Loc.ShouldBe(["body", "filters", "session_id", "in", 2]);
        Rejected("""{"session_id":"bad id"}""").Loc.ShouldBe(["body", "filters", "session_id"]);
        Rejected("""{"session_id":[""]}""").Loc.ShouldBe(["body", "filters", "session_id", 0]);
    }

    [Fact]
    public void Over100_422()
    {
        var ids = Enumerable.Range(0, 101).Select(i => $"s{i.ToString(CultureInfo.InvariantCulture)}").ToArray();
        var listFilters = new JsonObject { ["session_id"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]) };
        var inFilters = new JsonObject
        {
            ["session_id"] = new JsonObject { ["in"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]) }
        };

        Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(listFilters)).Errors.ShouldHaveSingleItem()
            .Loc.ShouldBe(["body", "filters", "session_id"]);
        Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(inFilters)).Errors.ShouldHaveSingleItem()
            .Loc.ShouldBe(["body", "filters", "session_id"]);
        SessionAllowlist.Parse(new JsonObject { ["session_id"] = new JsonArray([.. ids.Take(100).Select(id => (JsonNode)id)]) })
            .ShouldNotBeNull().Count.ShouldBe(100);
    }

    [Fact]
    public void Over100Duplicates_422()
    {
        var filters = new JsonObject { ["session_id"] = new JsonArray([.. Enumerable.Range(0, 101).Select(_ => (JsonNode)"a")]) };

        Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(filters)).Errors.ShouldHaveSingleItem()
            .Loc.ShouldBe(["body", "filters", "session_id"]);
    }

    [Theory]
    [InlineData("""{"session_id":"a","session_id":"b"}""")]
    [InlineData("""{"session_id":{"in":["a"],"in":["b"]}}""")]
    public void RepeatedName_422AtFilters(string json)
    {
        var filters = Filters(json);

        Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(filters)).Errors.ShouldHaveSingleItem()
            .Loc.ShouldBe(["body", "filters"]);
    }

    [Fact]
    public void Duplicates_Collapse() =>
        SessionAllowlist.Parse(Filters("""{"session_id":["a","b","a"]}""")).ShouldBe(["a", "b"]);

    [Fact]
    public void WholeFilters_CountsEscapedUtf8InSessionIds()
    {
        const string prefix = """{"session_id":[""";
        const string suffix = "]}";
        var emptyIds = string.Join(",", Enumerable.Repeat("\"\"", 100));
        var escapedLetters = (64 * 1024 - prefix.Length - emptyIds.Length - suffix.Length) / 6;
        var ids = Enumerable.Range(0, 100).Select(i =>
            string.Concat(Enumerable.Repeat(@"\u0073", escapedLetters / 100 + (i < escapedLetters % 100 ? 1 : 0)))).ToArray();
        string Json() => prefix + string.Join(",", ids.Select(id => "\"" + id + "\"")) + suffix;

        Json().Length.ShouldBe(64 * 1024);
        SessionAllowlist.Parse(Filters(Json())).ShouldBe([new string('s', 109), new string('s', 108)]);

        ids[0] += "s";
        var error = Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(Filters(Json()))).Errors.ShouldHaveSingleItem();
        error.Loc.ShouldBe(["body", "filters"]);
        error.Type.ShouldBe("too_long");
    }

    [Fact]
    public void WholeFilters_TooLargeEvenWithUnsupportedKey()
    {
        var filters = new JsonObject { ["other"] = new string('é', 512 * 1024) };

        var error = Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(filters)).Errors.ShouldHaveSingleItem();

        error.Loc.ShouldBe(["body", "filters"]);
        error.Type.ShouldBe("too_long");
    }

    [Fact]
    public void WholeFilters_SizeIsCheckedBeforeInspectingTheAllowlist()
    {
        var filters = new JsonObject
        {
            ["other"] = new string('é', 512 * 1024),
            ["session_id"] = new JsonArray(Enumerable.Repeat<JsonNode?>(null, 101).ToArray()),
        };

        var detail = Should.Throw<RequestValidationException>(() => SessionAllowlist.Parse(filters)).Errors.ShouldHaveSingleItem();

        detail.Loc.ShouldBe(["body", "filters"]);
        detail.Type.ShouldBe("too_long");
    }

    [Fact]
    public void NamedSessions_IncludesSessionId()
    {
        SessionAllowlist.NamedSessions("s", ["a", "s", "b"])
            .ShouldBe(["s", "a", "b"]);
        SessionAllowlist.NamedSessions("s", null).ShouldBe(["s"]);
        SessionAllowlist.NamedSessions(null, ["a"]).ShouldBe(["a"]);
        SessionAllowlist.NamedSessions(null, null).ShouldBeEmpty();
    }
}
