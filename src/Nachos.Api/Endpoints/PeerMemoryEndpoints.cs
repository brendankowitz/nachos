using Microsoft.OpenApi;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Errors;
using Nachos.Api.Json;
using Nachos.Core.Validation;

namespace Nachos.Api.Endpoints;

/// <summary>The peer card, working representation and peer context routes.</summary>
internal static class PeerMemoryEndpoints
{
    private static readonly object RepresentationKey = new();

    /// <summary>
    /// The representation body as the route binds it, parsed once per request: authorization reads it through this same
    /// method, so what it checks is what the route acts on.
    /// </summary>
    public static async Task<PeerRepresentationGet> ReadRepresentationAsync(HttpContext http)
    {
        if (http.Items.TryGetValue(RepresentationKey, out var read))
        {
            return (PeerRepresentationGet)read!;
        }

        using var body = await RequestBody.ReadAsync(http.Request, allowEmpty: true);
        var bound = body.As(NachosJsonContext.Default.PeerRepresentationGet);
        http.Items[RepresentationKey] = bound;
        return bound;
    }

    public static void MapPeerMemoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v3/workspaces/{workspace_id}/peers/{peer_id}");
        group.MapGet("/card", async (string workspace_id, string peer_id, HttpContext http, INachosClient client) =>
            TypedResults.Ok(await client.GetPeerCardAsync(workspace_id, peer_id, QueryParameters.Text(http.Request, "target"),
                http.RequestAborted)))
            .Produces<PeerCardResponse>().WithQuery(new QueryParameter("target", JsonSchemaType.String));
        group.MapPut("/card", async (string workspace_id, string peer_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            body.Require("peer_card");
            var card = body.OptionalStrings("peer_card")
                ?? throw RequestBody.Invalid(["body", "peer_card"], "Input should be a valid list.", "list_type");
            return TypedResults.Ok(await client.SetPeerCardAsync(workspace_id, peer_id, card,
                QueryParameters.Text(http.Request, "target"), http.RequestAborted));
        }).Accepts<PeerCardSet>("application/json").Produces<PeerCardResponse>().WithQuery(new QueryParameter("target", JsonSchemaType.String))
            .AddEndpointFilter<TransientStoreFailureFilter>()
            .WithDescription("Answers 503 with Retry-After when the store is busy or briefly unavailable; the call can be repeated.");
        group.MapPost("/representation", async (string workspace_id, string peer_id, HttpContext http, INachosClient client) =>
        {
            return TypedResults.Ok(await client.GetRepresentationAsync(workspace_id, peer_id,
                await ReadRepresentationAsync(http), http.RequestAborted));
        }).Accepts<PeerRepresentationGet>("application/json").Produces<RepresentationResponse>()
            .WithDescription("scope is a scope id, read with that scope's memory, or a list of up to 100, which keeps this " +
                "peer's explicit conclusions from their sessions; it needs a workspace or admin key and cannot be combined " +
                "with session_id or filters. A search_query answers 503 when the embedding service is unavailable.");
        group.MapGet("/context", async (string workspace_id, string peer_id, HttpContext http, INachosClient client) =>
        {
            var request = http.Request;
            var query = new PeerContextQuery(
                QueryParameters.Text(request, "target"),
                QueryParameters.Text(request, "search_query"),
                QueryParameters.Integer(request, "search_top_k"),
                QueryParameters.Number(request, "search_max_distance"),
                QueryParameters.Boolean(request, "include_most_frequent"),
                QueryParameters.Integer(request, "max_conclusions"));
            return TypedResults.Ok(await client.GetPeerContextAsync(workspace_id, peer_id, query, http.RequestAborted));
        }).Produces<PeerContext>().WithQuery(
            new("target", JsonSchemaType.String), new("search_query", JsonSchemaType.String, MaxLength: InputLimits.MaxQueryCharacters),
            new("search_top_k", JsonSchemaType.Integer, "1", "100"), new("search_max_distance", JsonSchemaType.Number, "0", "1"),
            new("include_most_frequent", JsonSchemaType.Boolean), new("max_conclusions", JsonSchemaType.Integer, "1", "100"));
    }
}
