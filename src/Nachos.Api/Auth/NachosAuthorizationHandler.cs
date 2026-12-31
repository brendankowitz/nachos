using Microsoft.AspNetCore.Authorization;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Stores;
using Nachos.Api.Endpoints;
using Nachos.Api.Json;

namespace Nachos.Api.Auth;

internal sealed class NachosAuthorizationHandler(IMemoryStore store, IConfiguration configuration)
    : AuthorizationHandler<RouteRequirements>
{
    private const string SessionContextTemplate = "/v3/workspaces/{workspace_id}/sessions/{session_id}/context";
    private const string ChatTemplate = "/v3/workspaces/{workspace_id}/peers/{peer_id}/chat";
    private const string RepresentationTemplate = "/v3/workspaces/{workspace_id}/peers/{peer_id}/representation";

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, RouteRequirements requirement)
    {
        if (!configuration.GetValue("Nachos:Auth:Enabled", true))
        {
            context.Succeed(requirement);
            return;
        }
        if (context.User is not NachosPrincipal principal || context.Resource is not HttpContext http) return;
        if (principal.IsAdmin) { context.Succeed(requirement); return; }
        if (http.GetEndpoint() is not RouteEndpoint route) return;
        var template = route.RoutePattern.RawText!;
        var access = RouteRequirements.For(http.Request.Method, template);
        if (access == RouteAccess.Admin) return;
        if (access == RouteAccess.WorkspaceBody && (principal.Peer is not null || principal.Session is not null)) return;
        var workspace = access == RouteAccess.WorkspaceBody
            ? await ReadWorkspaceAsync(http) : http.Request.RouteValues["workspace_id"] as string;
        if (workspace is null || (!principal.AllWorkspaces && !principal.Workspaces.Contains(workspace))) return;
        if (principal.Peer is null && principal.Session is null) { context.Succeed(requirement); return; }
        if (template == ChatTemplate)
        {
            if (principal.Peer is not null && principal.Peer == http.Request.RouteValues["peer_id"] as string &&
                await PeerKeyMayChatAsync(http, workspace, principal.Peer))
            {
                context.Succeed(requirement);
            }
            return;
        }
        if (access == RouteAccess.Peer && principal.Peer is not null &&
            principal.Peer == http.Request.RouteValues["peer_id"] as string)
        {
            // A scope holds more than its peer may read: naming one takes a workspace or admin key.
            if (template != RepresentationTemplate ||
                (await PeerMemoryEndpoints.ReadRepresentationAsync(http)).Scope is null)
            {
                context.Succeed(requirement);
            }
            return;
        }
        if (access != RouteAccess.Session) return;
        var session = http.Request.RouteValues["session_id"] as string;
        var isContext = template == SessionContextTemplate;
        if (principal.Session is not null && principal.Session == session)
        {
            if (!isContext || SessionKeyMayReadContext(SessionContextEndpoints.ReadQuery(http.Request), session))
                context.Succeed(requirement);
            return;
        }
        if (principal.Peer is null || session is null ||
            !MemberReadRoutes.All.Contains(http.Request.Method + " " + template)) return;
        if (template.EndsWith("/config", StringComparison.Ordinal) &&
            principal.Peer != http.Request.RouteValues["peer_id"] as string) return;
        // Read first: a malformed or oversized query is a 422 before any membership is queried.
        var contextQuery = isContext ? SessionContextEndpoints.ReadQuery(http.Request) : null;
        if (!await IsActiveMemberAsync(workspace, session, principal.Peer, http.RequestAborted)) return;
        if (contextQuery is null || await PeerKeyMayReadContextAsync(contextQuery, workspace, session, principal.Peer, http))
            context.Succeed(requirement);
    }

    // S/context reads beyond its own session: "sessions" widens the representation's allowlist, the perspective chooses
    // whose view is read, and "scope" picks a scope's view. Honcho's docs: a scope "requires a workspace- or admin-level
    // key", "a peer-scoped key must be an active member of every session named", a peer-scoped key "cannot ... act on
    // other peers", and "a session-scoped key is confined to its own session" and "cannot reach peer routes". Workspace and
    // admin keys pass as given. NachosService does not know the caller's key, so this is the only gate for scoped
    // keys. The query is read with the route's own binder, so both act on the same values.
    private static bool SessionKeyMayReadContext(SessionContextQuery query, string session)
    {
        if (query.Scope is not null || !(query.Sessions ?? []).All(named => named == session)) return false;
        // A perspective is a peer's view. Narrowed to this session it holds only this session's explicit conclusions and no
        // card, which the key can already read; unnarrowed it would be the peer's global view.
        var narrowed = query.LimitToSession == true || query.Sessions is { Count: > 0 };
        return narrowed || (query.PeerTarget is null && query.PeerPerspective is null);
    }

    private async Task<bool> PeerKeyMayReadContextAsync(
        SessionContextQuery query, string workspace, string session, string peer, HttpContext http)
    {
        if (query.Scope is not null) return false;
        var observer = query.PeerPerspective ?? query.PeerTarget;
        if (observer is not null && observer != peer) return false;
        foreach (var named in (query.Sessions ?? []).Distinct(StringComparer.Ordinal))
        {
            if (named != session && !await IsActiveMemberAsync(workspace, named, peer, http.RequestAborted))
                return false;
        }
        return true;
    }

    private async Task<bool> PeerKeyMayChatAsync(HttpContext http, string workspace, string peer)
    {
        // P/chat under a peer-scoped key (Step 0 evidence, Honcho's chat docs): "a peer-scoped key can only name sessions
        // its peer is an active member of — both the session_id and every session in a session allowlist. Naming any
        // other session returns 401. Workspace and admin keys pass the allowlist through as given." The body's shape is
        // checked first (a 422 through the exception handler), so no membership query runs for a malformed request; the
        // options are the route's own memoized binding, so both act on the same values. A target never changes the
        // observer, which is the route's peer_id, so any target passes.
        var chat = await ChatEndpoints.ReadChatAsync(http);
        var request = chat.Prepare(workspace, peer, http.RequestAborted);
        // A scope holds more than its peer may read: naming one takes a workspace or admin key.
        if (request.Request.Scope is not null) return false;
        foreach (var session in request.NamedSessions)
        {
            if (!await IsActiveMemberAsync(workspace, session, peer, http.RequestAborted)) return false;
        }
        return true;
    }

    private async Task<bool> IsActiveMemberAsync(string workspace, string session, string peer, CancellationToken ct)
    {
        try
        {
            return await store.Sessions.IsActiveMemberAsync(workspace, session, peer, ct);
        }
        catch (NotFoundException)
        {
            // A missing session cannot grant membership; operational store failures must propagate.
            return false;
        }
    }

    private static async Task<string> ReadWorkspaceAsync(HttpContext http)
    {
        var buffer = new MemoryStream();
        http.Response.RegisterForDispose(buffer);
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        http.Request.Body = buffer;
        buffer.Position = 0;
        try
        {
            using var body = await RequestBody.ReadAsync(http.Request);
            return body.RequiredId();
        }
        finally { buffer.Position = 0; }
    }
}
