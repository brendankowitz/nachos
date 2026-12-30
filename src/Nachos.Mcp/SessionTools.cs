using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>The tools about sessions.</summary>
internal sealed class SessionTools(ToolClient client)
{
    private const int DefaultContextTokens = 4_000;
    private const int MaxContextTokens = 20_000;

    [McpServerTool(Name = "session_get_context", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Session + "/context")]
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
