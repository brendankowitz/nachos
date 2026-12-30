using Nachos.Core.Validation;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary>The size limits over HTTP, and their bounds in the OpenAPI document.</summary>
public sealed class InputLimitEndpointTests : ApiTest
{
    private static readonly string TooLong = new('q', InputLimits.MaxQueryCharacters + 1);

    [Fact]
    public async Task SearchQueryOverTheLimit_IsLocated422()
    {
        await SeedSession();

        Location(await Post(W + "/search", $$"""{"query":"{{TooLong}}"}""", 422), "body", "query");
        Location(await Send(HttpMethod.Get, $"{S}/context?peer_target=alice&search_query={TooLong}", status: 422),
            "query", "search_query");
    }

    [Fact]
    public async Task OpenApi_CarriesTheQueryAndCardBounds()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var schemas = document.GetProperty("components").GetProperty("schemas");

        schemas.GetProperty("MessageSearchOptions").GetProperty("properties").GetProperty("query")
            .GetProperty("maxLength").GetInt32().ShouldBe(InputLimits.MaxQueryCharacters);
        var card = schemas.GetProperty("PeerCardSet").GetProperty("properties").GetProperty("peer_card");
        card.GetProperty("maxItems").GetInt32().ShouldBe(InputLimits.MaxPeerCardEntries);
        card.GetProperty("items").GetProperty("maxLength").GetInt32().ShouldBe(InputLimits.MaxPeerCardEntryCharacters);
    }

    [Fact]
    public async Task OpenApi_BoundsEverySearchQueryParameter()
    {
        var document = await Send(HttpMethod.Get, "/openapi/v1.json");
        var bounds = document.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(operation => operation.Value.TryGetProperty("parameters", out _))
            .SelectMany(operation => operation.Value.GetProperty("parameters").EnumerateArray())
            .Where(parameter => parameter.GetProperty("name").GetString() == "search_query")
            .Select(parameter => parameter.GetProperty("schema").GetProperty("maxLength").GetInt32())
            .ToList();

        bounds.Count.ShouldBeGreaterThan(1);
        bounds.ShouldAllBe(bound => bound == InputLimits.MaxQueryCharacters);
    }
}
