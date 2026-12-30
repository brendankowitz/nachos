namespace Nachos.Mcp;

/// <summary>
/// A REST route a tool calls; a tool declares every one it uses. An HTTP host reads them from the tool's metadata to decide
/// whether a caller's key type could ever be allowed the call, so no authorization rule is repeated here.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class RestRouteAttribute(string method, string template) : Attribute
{
    public string Method { get; } = method;

    /// <summary>The route template exactly as the API maps it, such as <c>/v3/workspaces/{workspace_id}/queue/status</c>.</summary>
    public string Template { get; } = template;
}
