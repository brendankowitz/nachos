using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Nachos.Mcp;

/// <summary>The tools about one peer and what it knows.</summary>
internal sealed class PeerTools(ToolClient client)
{
    [McpServerTool(Name = "peer_get_card", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Peer + "/card")]
    [Description("Reads a peer card: a short list of lasting facts. By default these are the facts the peer holds about itself; set target to read what the peer holds about another peer. peer_card is null when no card exists yet.")]
    public async Task<CallToolResult> PeerGetCardAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer whose view is read.")] string peer_id,
        [Description("The peer the facts are about; peer_id itself when omitted.")] string? target = null,
        CancellationToken cancellationToken = default)
    {
        var response = await client.CallAsync(c => c.GetPeerCardAsync(workspace_id, peer_id, target, cancellationToken))
            .ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["peer_id"] = peer_id,
            ["target"] = target ?? peer_id,
            ["peer_card"] = JsonSerializer.SerializeToNode(response.PeerCard),
        }, "peer_card");
    }
}
