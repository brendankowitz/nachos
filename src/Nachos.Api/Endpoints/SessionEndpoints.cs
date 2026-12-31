using System.Text;
using System.Text.Json;
using Microsoft.OpenApi;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Idempotency;
using Nachos.Api.Json;
using Nachos.Api.Paging;
using Nachos.Core;

namespace Nachos.Api.Endpoints;

internal static class SessionEndpoints
{
    private const string IncludeScopes = "include_scopes";

    public static void MapSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v3/workspaces/{workspace_id}/sessions");
        endpoints.MapPost("/v3/workspaces/{workspace_id}/sessions", async Task<IResult> (string workspace_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            var id = body.RequiredId();
            var scopes = body.OptionalStrings("scopes");
            if (scopes is { Length: > 100 })
            {
                throw RequestBody.Invalid(["body", "scopes"], "At most 100 scopes are allowed.", "too_long");
            }
            return TypedResults.Ok(await client.GetOrCreateSessionAsync(workspace_id, id,
                body.Object("metadata"), body.Optional("configuration", NachosJsonContext.Default.SessionConfiguration, strict: true),
                body.Peers("peers"), scopes, http.RequestAborted));
        }).Accepts<SessionCreate>("application/json").Produces<Session>()
            .WithDescription("Each scope named is created if missing, before the session, which then joins it.");
        group.MapPost("/list", async (string workspace_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request, allowEmpty: true);
            return TypedResults.Ok(await client.ListSessionsByScopeAsync(workspace_id, body.Object("filters"),
                ReadScopeOptions(http.Request, body.Root), PagingParameters.Read(http.Request), http.RequestAborted));
        }).Accepts<WorkspaceSessionGet>("application/json").Produces<Page<Session>>().WithPaging()
            .WithQuery(new QueryParameter(IncludeScopes, JsonSchemaType.Boolean))
            .WithDescription("scope lists one scope's sessions and in_no_scope true the sessions in none; they cannot be " +
                "combined. include_scopes true gives each session the names of its scopes.");
        group.MapPut("/{session_id}", async (string workspace_id, string session_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            return TypedResults.Ok(await client.UpdateSessionAsync(workspace_id, session_id, body.Object("metadata"),
                body.Optional("configuration", NachosJsonContext.Default.SessionConfiguration, strict: true), http.RequestAborted));
        }).Accepts<SessionUpdate>("application/json").Produces<Session>();
        group.MapPost("/{session_id}/clone", async (string workspace_id, string session_id, HttpContext http, NachosService service) =>
        {
            var captured = await service.CloneSessionResponseAsync(workspace_id, session_id,
                QueryParameters.Text(http.Request, "message_id"), IdempotencyEndpointAdapter.Read(http.Request),
                http.RequestAborted);
            http.Response.StatusCode = captured.Status;
            http.Response.ContentType = "application/json; charset=utf-8";
            await http.Response.WriteAsync(captured.Body, Encoding.UTF8, http.RequestAborted);
        }).Produces<Session>(201).Produces<ErrorResponse>(409).WithIdempotencyKey()
            .WithQuery(new QueryParameter("message_id", JsonSchemaType.String))
            .WithDescription("Copies the session into a new one: its messages through message_id (all of them without it) " +
                "with new ids, its metadata, configuration and members. Conclusions, summaries and scope membership are " +
                "not copied. More messages than Nachos:Clone:MaxMessages is a 422. 409 while the session or the workspace " +
                "is being deleted.");
        group.MapDelete("/{session_id}", async (string workspace_id, string session_id, HttpContext http, INachosClient client) =>
        {
            await client.DeleteSessionAsync(workspace_id, session_id, http.RequestAborted);
            return TypedResults.Accepted((string?)null);
        }).Produces(202).Produces<ErrorResponse>(409)
            .WithDescription("Accepts the deletion and returns 202 with no body: the session is inactive at once, and a job " +
                "deletes it with its messages, summaries and session-attributed conclusions (see GET W/jobs). Once accepted, " +
                "every write under the session is a 409, and a repeated delete while it is being deleted is again a 202 with " +
                "no body and starts no second job; the one job stays visible in GET W/jobs. Once the job completes the session " +
                "no longer exists and a delete is a 404. 409 when the workspace is being deleted.");
        group.MapPost("/{session_id}/peers", async (string workspace_id, string session_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            return TypedResults.Ok(await client.AddSessionPeersAsync(workspace_id, session_id, body.Peers()!, http.RequestAborted));
        }).Accepts<Dictionary<string, SessionPeerConfig>>("application/json").Produces<Session>();
        group.MapPut("/{session_id}/peers", async (string workspace_id, string session_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            return TypedResults.Ok(await client.SetSessionPeersAsync(workspace_id, session_id, body.Peers()!, http.RequestAborted));
        }).Accepts<Dictionary<string, SessionPeerConfig>>("application/json").Produces<Session>();
        group.MapDelete("/{session_id}/peers", async (string workspace_id, string session_id, HttpContext http, INachosClient client) =>
        {
            using var body = await RequestBody.ReadAsync(http.Request, requireObject: false);
            return TypedResults.Ok(await client.RemoveSessionPeersAsync(workspace_id, session_id,
                body.Strings(), http.RequestAborted));
        }).Accepts<string[]>("application/json").Produces<Session>();
        group.MapGet("/{session_id}/peers", async (string workspace_id, string session_id, HttpContext http, INachosClient client) =>
            TypedResults.Ok(await client.ListSessionPeersAsync(workspace_id, session_id,
                PagingParameters.Read(http.Request, allowReverse: false), http.RequestAborted)))
            .Produces<Page<Peer>>().WithPaging(allowReverse: false);
        group.MapGet("/{session_id}/peers/{peer_id}/config",
            async (string workspace_id, string session_id, string peer_id, HttpContext http, INachosClient client) =>
                TypedResults.Ok(await client.GetSessionPeerConfigAsync(workspace_id, session_id, peer_id, http.RequestAborted)))
            .Produces<SessionPeerConfig>();
        group.MapPut("/{session_id}/peers/{peer_id}/config",
            async (string workspace_id, string session_id, string peer_id, HttpContext http, INachosClient client) =>
            {
                using var body = await RequestBody.ReadAsync(http.Request);
                await client.SetSessionPeerConfigAsync(workspace_id, session_id, peer_id,
                    body.As(NachosJsonContext.Default.SessionPeerConfig), http.RequestAborted);
                return TypedResults.NoContent();
            }).Accepts<SessionPeerConfig>("application/json").Produces(204);
    }

    private static SessionScopeOptions ReadScopeOptions(HttpRequest request, JsonElement body)
    {
        string? scope = null;
        if (body.TryGetProperty("scope", out var named) && named.ValueKind != JsonValueKind.Null)
        {
            scope = named.ValueKind == JsonValueKind.String
                ? named.GetString()
                : throw RequestBody.Invalid(["body", "scope"], "Input should be a string.", "string_type");
        }

        var inNoScope = false;
        if (body.TryGetProperty("in_no_scope", out var none))
        {
            inNoScope = none.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw RequestBody.Invalid(["body", "in_no_scope"], "Input should be a valid boolean.", "bool_type"),
            };
        }

        return new SessionScopeOptions(scope, inNoScope, QueryParameters.Boolean(request, IncludeScopes) == true);
    }
}
