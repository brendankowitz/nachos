namespace Nachos.Mcp;

/// <summary>
/// The REST route a tool calls. An HTTP host reads it from the tool's metadata to decide whether a caller's key type could
/// ever be allowed the call, so no authorization rule is repeated here.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RestRouteAttribute(string method, string template) : Attribute
{
    public string Method { get; } = method;

    /// <summary>The route template exactly as the API maps it, such as <c>/v3/workspaces/{workspace_id}/queue/status</c>.</summary>
    public string Template { get; } = template;
}
