using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Api.Json;

namespace Nachos.Api.Endpoints;

/// <summary><c>POST W/schedule_dream</c>: asks for a manual dream (D4, D29). Success is always 204, whether the dream was queued or already covered.</summary>
internal static class DreamEndpoints
{
    public static void MapDreamEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v3/workspaces/{workspace_id}/schedule_dream", async (string workspace_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            body.Require("dream_type");
            body.Require("observer");
            var request = body.As(NachosJsonContext.Default.ScheduleDreamRequest);
            if (request.DreamType is null)
            {
                throw RequestBody.Invalid(["body", "dream_type"], "Input should be a string.", "string_type");
            }
            if (request.Observer is null)
            {
                throw RequestBody.Invalid(["body", "observer"], "Input should be a string.", "string_type");
            }
            var type = DreamTypeNames.TryParse(request.DreamType)
                ?? throw RequestBody.Invalid(["body", "dream_type"], "Input should be 'omni' or 'card_refresh'.", "enum");
            await client.ScheduleDreamAsync(workspace_id, type, request.Observer, request.Observed, request.Rebuild,
                request.SessionId, http.RequestAborted);
            return TypedResults.NoContent();
        }).Accepts<ScheduleDreamRequest>("application/json").Produces(204)
            .Produces<ErrorResponse>(404).Produces<ErrorResponse>(409)
            .WithDescription("Queues a manual dream of the (observer, observed) collection and returns 204 with no body; observed " +
                "defaults to observer. A repeated request, one that an unstarted or running dream already covers, and a request " +
                "that promotes a pending idle dream are all 204 and queue nothing more. 404: unknown workspace, peer or session. " +
                "409: the workspace, or the named session, is being deleted. 422: a missing or invalid field, rebuild with omni, " +
                "or dream.enabled or reasoning.enabled resolved to false for the workspace. Not retried by the Nachos client.");
    }
}

/// <summary>The wire names of <see cref="DreamType"/>.</summary>
internal static class DreamTypeNames
{
    public const string Omni = "omni";
    public const string CardRefresh = "card_refresh";

    public static IReadOnlyList<string> All { get; } = [Omni, CardRefresh];

    public static DreamType? TryParse(string name) => name switch
    {
        Omni => DreamType.Omni,
        CardRefresh => DreamType.CardRefresh,
        _ => null,
    };
}
