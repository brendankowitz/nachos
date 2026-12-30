using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>The MCP tools, written once against <see cref="INachosClient"/>. Method parameters are the wire argument names.</summary>
internal sealed class NachosTools(ToolClient client)
{
    private const string Workspace = "/v3/workspaces/{workspace_id}";
    private const int DefaultContextTokens = 4_000;
    private const int MaxContextTokens = 20_000;

    [McpServerTool(Name = "workspace_queue_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Workspace + "/queue/status")]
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

    [McpServerTool(Name = "peer_get_card", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Workspace + "/peers/{peer_id}/card")]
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

    [McpServerTool(Name = "session_get_context", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Workspace + "/sessions/{session_id}/context")]
    [Description("Loads what is needed to continue a session within a token budget: its most recent messages and a summary of earlier ones. Set peer_target to add what is known about that peer (a representation and a card). When the result is too long, the oldest messages are left out first, and omitted.messages says how many.")]
    public async Task<CallToolResult> SessionGetContextAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The most tokens of content to return."), Range(1, MaxContextTokens)] int tokens = DefaultContextTokens,
        [Description("Whether to include the summary; included when omitted.")] bool? summary = null,
        [Description("The peer to describe alongside the messages.")] string? peer_target = null,
        [Description("The peer whose view of peer_target is used; peer_target itself when omitted. Needs peer_target.")] string? peer_perspective = null,
        [Description("Adds the facts about peer_target closest to this text.")] string? search_query = null,
        [Description("Whether the facts about peer_target come from this session only.")] bool? limit_to_session = null,
        CancellationToken cancellationToken = default)
    {
        if (tokens > MaxContextTokens)
        {
            throw new NachosValidationException($"tokens must be at most {MaxContextTokens}.");
        }

        var query = new SessionContextQuery(tokens, summary, search_query, peer_target, peer_perspective, LimitToSession: limit_to_session);
        var context = await client.CallAsync(c => c.GetSessionContextAsync(workspace_id, session_id, query, cancellationToken))
            .ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["session_id"] = context.Id,
            ["summary"] = JsonSerializer.SerializeToNode(context.Summary),
            ["peer_representation"] = context.PeerRepresentation,
            ["peer_card"] = JsonSerializer.SerializeToNode(context.PeerCard),
            ["messages"] = new JsonArray([.. context.Messages.Select(message => new JsonObject
            {
                ["id"] = message.Id,
                ["peer_id"] = message.PeerId,
                ["created_at"] = message.CreatedAt,
                ["token_count"] = message.TokenCount,
                ["content"] = message.Content,
            })]),
            // Oldest first, and the newest matter most for going on with the session.
        }, new("messages", KeepsEnd: true), "peer_representation", "summary", "peer_card");
    }
}
