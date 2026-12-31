using Microsoft.OpenApi;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Json;
using Nachos.Api.Paging;
using Scope = Nachos.Abstractions.Contracts.Scope;

namespace Nachos.Api.Endpoints;

internal static class ScopeEndpoints
{
    private const string IncludeSessionCount = "include_session_count";

    public static void MapScopeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v3/workspaces/{workspace_id}/scopes");
        endpoints.MapPost("/v3/workspaces/{workspace_id}/scopes", async (string workspace_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            var created = await client.GetOrCreateScopeAsync(
                workspace_id, body.RequiredId(), body.Object("metadata"), http.RequestAborted);
            return Results.Json(created.Scope, NachosJsonContext.Default.Scope,
                statusCode: created.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        }).Accepts<ScopeCreate>("application/json").Produces<Scope>().Produces<Scope>(201).Produces<ErrorResponse>(409);
        group.MapPost("/list", async (string workspace_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request, allowEmpty: true);
            return TypedResults.Ok(await client.ListScopesAsync(workspace_id, body.Object("filters"),
                QueryParameters.Boolean(http.Request, IncludeSessionCount) == true, PagingParameters.Read(http.Request),
                http.RequestAborted));
        }).Accepts<ScopeGet>("application/json").Produces<Page<Scope>>().WithPaging()
            .WithQuery(new QueryParameter(IncludeSessionCount, JsonSchemaType.Boolean));
        group.MapGet("/{scope_id}", async (string workspace_id, string scope_id, HttpContext http, INachosClient client) =>
            TypedResults.Ok(await client.GetScopeAsync(workspace_id, scope_id, http.RequestAborted)))
            .Produces<Scope>();
        group.MapPost("/{scope_id}/sessions", async (string workspace_id, string scope_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            body.Require("session_ids");
            await client.AddScopeSessionsAsync(workspace_id, scope_id, body.OptionalStrings("session_ids") ?? [], http.RequestAborted);
            return TypedResults.NoContent();
        }).Accepts<ScopeSessionsAdd>("application/json").Produces(204).Produces<ErrorResponse>(409);
        group.MapPost("/{scope_id}/sessions/remove", async (string workspace_id, string scope_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            body.Require("session_ids");
            await client.RemoveScopeSessionsAsync(workspace_id, scope_id, body.OptionalStrings("session_ids") ?? [], http.RequestAborted);
            return TypedResults.NoContent();
        }).Accepts<ScopeSessionsRemove>("application/json").Produces(204).Produces<ErrorResponse>(409);
        group.MapDelete("/{scope_id}/sessions/{session_id}",
            async (string workspace_id, string scope_id, string session_id, HttpContext http, INachosClient client) =>
            {
                await client.RemoveScopeSessionAsync(workspace_id, scope_id, session_id, http.RequestAborted);
                return TypedResults.NoContent();
            }).Produces(204).Produces<ErrorResponse>(409);
        group.MapPost("/{scope_id}/sessions/list", async (string workspace_id, string scope_id, HttpContext http, INachosClient client) =>
            TypedResults.Ok(await client.ListScopeSessionsAsync(
                workspace_id, scope_id, PagingParameters.Read(http.Request), http.RequestAborted)))
            .Produces<Page<Session>>().WithPaging()
            .WithDescription("The longest-standing member first, or the newest when reversed.");
        group.MapGet("/{scope_id}/status", async (string workspace_id, string scope_id, HttpContext http, INachosClient client) =>
            TypedResults.Ok(await client.GetScopeStatusAsync(workspace_id, scope_id, http.RequestAborted)))
            .Produces<ScopeStatus>().Produces<ErrorResponse>(404);
    }
}
