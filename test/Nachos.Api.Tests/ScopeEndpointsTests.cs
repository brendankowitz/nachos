using System.Text.Json;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary>The scope routes and the session list's scope options over HTTP.</summary>
public sealed class ScopeEndpointsTests : ApiTest
{
    private const string Team = W + "/scopes/team";

    [Fact]
    public async Task GetOrCreate_Is201ThenA200_AndReplacesMetadataOnlyWhenGiven()
    {
        await Post("/v3/workspaces", """{"id":"w"}""");

        var created = await Post(W + "/scopes", """{"id":"team","metadata":{"a":1}}""", 201);
        var again = await Post(W + "/scopes", """{"id":"team"}""");

        created.GetProperty("id").GetString().ShouldBe("team");
        created.TryGetProperty("session_count", out _).ShouldBeFalse();
        again.GetProperty("metadata").GetProperty("a").GetInt32().ShouldBe(1);
        (await Send(HttpMethod.Get, Team)).GetProperty("created_at").GetString().ShouldBe(created.GetProperty("created_at").GetString());
        await Send(HttpMethod.Get, W + "/scopes/absent", null, 404);
        (await Post(W + "/peers/list")).GetProperty("total").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task Names_AreValidated_AndTheLongestIs506()
    {
        await Post("/v3/workspaces", """{"id":"w"}""");

        await Post(W + "/scopes", JsonSerializer.Serialize(new { id = new string('n', 506) }), 201);
        await Post(W + "/scopes", JsonSerializer.Serialize(new { id = new string('n', 507) }), 422);
        await Post(W + "/scopes", """{"id":"a.b"}""", 422);
        await Post(W + "/scopes", "{}", 422);
    }

    [Fact]
    public async Task List_FiltersByName_AndCountsSessionsOnlyWhenAsked()
    {
        await SeedSession();
        await Post(W + "/scopes", """{"id":"support"}""", 201);
        await Post(W + "/scopes", """{"id":"team"}""", 201);
        await Post(Team + "/sessions", """{"session_ids":["s"]}""", 204);

        var filtered = await Post(W + "/scopes/list", """{"filters":{"id":{"icontains":"EA"}}}""");
        var counted = await Post(W + "/scopes/list?include_session_count=true");

        Ids(filtered).ShouldBe(["team"]);
        filtered.GetProperty("items")[0].TryGetProperty("session_count", out _).ShouldBeFalse();
        counted.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("session_count").GetInt32()).ShouldBe([0, 1]);
    }

    [Fact]
    public async Task Membership_IsAddedListedReportedAndRemoved()
    {
        await SeedSession();
        await Post(W + "/sessions", """{"id":"t"}""");
        await Post(W + "/scopes", """{"id":"team"}""", 201);

        await Post(Team + "/sessions", """{"session_ids":["s","t"]}""", 204);

        Ids(await Post(Team + "/sessions/list?reverse=true")).Length.ShouldBe(2);
        var status = (await Send(HttpMethod.Get, Team + "/status")).GetProperty("backfill_status");
        status.GetProperty("s").GetProperty("state").GetString().ShouldBe("pending");
        status.GetProperty("s").TryGetProperty("docs_copied", out _).ShouldBeFalse();

        await Post(Team + "/sessions/remove", """{"session_ids":["s"]}""", 204);
        await Send(HttpMethod.Delete, Team + "/sessions/t", null, 204);

        Ids(await Post(Team + "/sessions/list")).ShouldBeEmpty();
        (await Send(HttpMethod.Get, Team + "/status")).GetProperty("backfill_status").EnumerateObject().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/sessions")]
    [InlineData("/sessions/remove")]
    public async Task MembershipChanges_AreAllOrNothing_AndBounded(string route)
    {
        await SeedSession();
        await Post(W + "/scopes", """{"id":"team"}""", 201);

        await Post(Team + route, """{"session_ids":["s","absent"]}""", 404);
        await Post(Team + route, """{"session_ids":[]}""", 422);
        await Post(Team + route, JsonSerializer.Serialize(new { session_ids = Enumerable.Repeat("s", 101) }), 422);
        await Post(Team + route, "{}", 422);
        await Post(W + "/scopes/absent" + route, """{"session_ids":["s"]}""", 404);

        Ids(await Post(Team + "/sessions/list")).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionCreateThatWouldPassTheScopeCap_ChangesNothing()
    {
        await SeedSession();
        var full = Enumerable.Range(0, 100).Select(i => $"s{i:D3}").ToArray();
        await Post(W + "/sessions", JsonSerializer.Serialize(new { id = "s", scopes = full }), 200);

        await Post(W + "/sessions", """{"id":"s","peers":{"late":{}},"scopes":["extra"]}""", 422);

        Ids(await Post(W + "/scopes/list?size=100")).ShouldBe(full);
        Ids(await Post(W + "/peers/list")).ShouldNotContain("late");
        await Post(W + "/sessions", JsonSerializer.Serialize(new { id = "s", scopes = full }), 200);
    }

    [Fact]
    public async Task AnEmptyScopeName_IsRefusedByTheIdRule()
    {
        await SeedSession();
        await Post(W + "/scopes", """{"id":"team"}""", 201);
        await Post(W + "/scopes", """{"id":""}""", 422);
        await Post(W + "/sessions", """{"id":"other","scopes":[""]}""", 422);

        Ids(await Post(W + "/scopes/list")).ShouldBe(["team"]);
        Ids(await Post(W + "/sessions/list")).ShouldBe(["s"]);
    }

    [Theory]
    [InlineData("ScopeSessionsAdd")]
    [InlineData("ScopeSessionsRemove")]
    public async Task MembershipBodies_DocumentTheirBounds(string schema)
    {
        var ids = (await Send(HttpMethod.Get, "/openapi/v1.json")).GetProperty("components").GetProperty("schemas").GetProperty(schema)
            .GetProperty("properties").GetProperty("session_ids");

        ids.GetProperty("minItems").GetInt32().ShouldBe(1);
        ids.GetProperty("maxItems").GetInt32().ShouldBe(100);
    }

    [Fact]
    public async Task SessionList_ReadsScopeMembership()
    {
        await SeedSession();
        await Post(W + "/sessions", """{"id":"t"}""");
        await Post(W + "/sessions", """{"id":"u","scopes":["team","b"]}""");
        await Post(Team + "/sessions", """{"session_ids":["s"]}""", 204);

        Ids(await Post(W + "/sessions/list", """{"scope":"team"}""")).ShouldBe(["s", "u"]);
        Ids(await Post(W + "/sessions/list", """{"in_no_scope":true}""")).ShouldBe(["t"]);
        var named = await Post(W + "/sessions/list?include_scopes=true");
        named.GetProperty("items").EnumerateArray()
            .Select(item => string.Join(',', item.GetProperty("scopes").EnumerateArray().Select(scope => scope.GetString())))
            .ShouldBe(["team", "", "b,team"]);
        await Post(W + "/sessions/list", """{"scope":"team","in_no_scope":true}""", 422);
        await Post(W + "/sessions/list", """{"scope":"absent"}""", 404);
        await Post(W + "/sessions/list", """{"scope":1}""", 422);
    }
}
