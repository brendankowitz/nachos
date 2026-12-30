namespace Nachos.Mcp;

/// <summary>The starts of the REST route templates the tools declare.</summary>
internal static class Routes
{
    public const string Workspace = "/v3/workspaces/{workspace_id}";
    public const string Peer = Workspace + "/peers/{peer_id}";
    public const string Session = Workspace + "/sessions/{session_id}";
}
