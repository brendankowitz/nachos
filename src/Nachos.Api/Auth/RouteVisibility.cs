namespace Nachos.Api.Auth;

internal static class RouteVisibility
{
    /// <summary>
    /// Whether <see cref="NachosAuthorizationHandler"/> could allow this route for some ids to a caller of this key type. It
    /// decides only what is offered, never what is allowed: it looks at no id, grant or membership, so a true answer
    /// promises nothing and a false one means the route is always a 401 for this caller.
    /// </summary>
    internal static bool CouldAllow(NachosPrincipal principal, string method, string template)
    {
        if (principal.IsAdmin) return true;
        var access = RouteRequirements.For(method, template);
        if (access == RouteAccess.Admin) return false;
        if (principal.Peer is null && principal.Session is null) return true;
        return access switch
        {
            RouteAccess.Peer => principal.Peer is not null,
            RouteAccess.Session => principal.Session is not null || MemberReadRoutes.All.Contains(method + " " + template),
            _ => false,
        };
    }
}
