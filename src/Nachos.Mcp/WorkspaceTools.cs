using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Nachos.Mcp;

/// <summary>The tools about a whole workspace.</summary>
internal sealed class WorkspaceTools(ToolClient client)
{
    [McpServerTool(Name = "workspace_queue_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Workspace + "/queue/status")]
    [Description("Shows how much of a workspace's background reasoning is done: total, completed, in-progress and pending work items, overall and per session. Use it to check whether recent messages have been processed into memory yet.")]
    public async Task<CallToolResult> WorkspaceQueueStatusAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("Count only work for this observing peer.")] string? observer_id = null,
        [Description("Count only work on messages this peer sent.")] string? sender_id = null,
        [Description("Count only work in this session.")] string? session_id = null,
        CancellationToken cancellationToken = default)
    {
        var status = await client.CallAsync(c =>
            c.GetQueueStatusAsync(workspace_id, observer_id, sender_id, session_id, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["total_work_units"] = status.TotalWorkUnits,
            ["completed_work_units"] = status.CompletedWorkUnits,
            ["in_progress_work_units"] = status.InProgressWorkUnits,
            ["pending_work_units"] = status.PendingWorkUnits,
            ["sessions"] = JsonSerializer.SerializeToNode(status.Sessions),
        }, "sessions");
    }
}
