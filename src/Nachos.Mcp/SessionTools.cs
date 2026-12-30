using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>The tools about sessions.</summary>
internal sealed class SessionTools(ToolClient client)
{
    private const int DefaultContextTokens = 4_000;
    private const int MaxContextTokens = 20_000;

    [McpServerTool(Name = "session_get_context", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Session + "/context")]
    [Description("Loads what is needed to continue a session within a token budget: its most recent messages and a summary of earlier ones. Set peer_target to add what is known about that peer (a representation of the newest conclusions, at most 25, and a card). When the result is too long, the oldest messages are left out first, and omitted.messages says how many.")]
    public async Task<CallToolResult> SessionGetContextAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The most tokens of content to return."), Range(1, MaxContextTokens)] int tokens = DefaultContextTokens,
        [Description("Whether to include the summary; included when omitted.")] bool? summary = null,
        [Description("The peer to describe alongside the messages.")] string? peer_target = null,
        [Description("The peer whose view of peer_target is used; peer_target itself when omitted. Needs peer_target.")] string? peer_perspective = null,
        [Description("Puts up to 10 of the conclusions about peer_target closest to this text before the newest ones.")] string? search_query = null,
        [Description("Whether the conclusions about peer_target come from this session only.")] bool? limit_to_session = null,
        CancellationToken cancellationToken = default)
    {
        var query = new SessionContextQuery(Listing.AtMost(MaxContextTokens, tokens, "tokens"), summary, search_query, peer_target, peer_perspective, LimitToSession: limit_to_session);
        var context = await client.CallAsync(c => c.GetSessionContextAsync(workspace_id, session_id, query, cancellationToken))
            .ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["session_id"] = context.Id,
            ["summary"] = JsonSerializer.SerializeToNode(context.Summary),
            ["peer_representation"] = context.PeerRepresentation,
            ["peer_card"] = JsonSerializer.SerializeToNode(context.PeerCard),
            ["messages"] = new JsonArray([.. context.Messages.Select(Listing.Message)]),
            // Oldest first, and the newest matter most for going on with the session.
        }, new("messages", KeepsEnd: true), "peer_representation", "summary", "peer_card");
    }

    [McpServerTool(Name = "session_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/sessions/list")]
    [Description("Lists the sessions of a workspace, one page at a time, in the order they were created. is_active is false once a session is being deleted. Metadata and configuration are not included." + Listing.LongPage)]
    public async Task<CallToolResult> SessionListAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description(Listing.PageText)] int page = 1,
        [Description(Listing.SizeText), Range(1, Listing.MaxSize)] int size = Listing.DefaultSize,
        [Description(Listing.ReverseText)] bool reverse = false,
        [Description(Listing.SessionFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = Listing.Page(page, size, reverse);
        var sessions = await client.CallAsync(c => c.ListSessionsAsync(workspace_id, filters, request, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Paged(new() { ["workspace_id"] = workspace_id }, "sessions", sessions, Listing.Session);
    }

    [McpServerTool(Name = "session_list_peers", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Session + "/peers")]
    [Description("Lists the peers that are members of a session now, one page at a time, in the order the peers were created. Metadata and configuration are not included." + Listing.LongPage)]
    public async Task<CallToolResult> SessionListPeersAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description(Listing.PageText)] int page = 1,
        [Description(Listing.SizeText), Range(1, Listing.MaxSize)] int size = Listing.DefaultSize,
        CancellationToken cancellationToken = default)
    {
        var request = Listing.Page(page, size);
        var peers = await client.CallAsync(c => c.ListSessionPeersAsync(workspace_id, session_id, request, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Paged(new() { ["workspace_id"] = workspace_id, ["session_id"] = session_id }, "peers", peers, Listing.Peer);
    }

    [McpServerTool(Name = "session_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Session + "/search")]
    [Description("Searches the messages of one session by meaning and by words, best matches first. A session_id that does not exist finds nothing, like a search without matches. Message metadata is not included; message_get reads it." + Listing.LongMatches)]
    public async Task<CallToolResult> SessionSearchAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The text to search for.")] string query,
        [Description(Listing.LimitText), Range(1, Listing.MaxSize)] int limit = Listing.DefaultLimit,
        [Description(Listing.MessageFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var options = new MessageSearchOptions(query, Listing.AtMost(Listing.MaxSize, limit, "limit"), filters);
        var found = await client.CallAsync(c => c.SearchSessionAsync(workspace_id, session_id, options, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Entries(new() { ["workspace_id"] = workspace_id, ["session_id"] = session_id }, "messages", found, Listing.Message);
    }

    [McpServerTool(Name = "session_create", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/sessions")]
    [IfUnanswered("session_list and session_list_peers show the session and its members, but not their observe settings. Repeating the call is safe: it changes nothing more.")]
    [Description("Makes sure that a session exists, and returns it. A session that exists already keeps its metadata, whatever you give; created_at shows when it was created. The peers you give become its members in both cases. For a peer that is a member already, the observe settings you give replace the ones it has in this session, and a setting you leave out goes back to its default.")]
    public async Task<CallToolResult> SessionCreateAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id: 1 to 512 letters, digits, underscores or hyphens.")] string session_id,
        [Description("The peers that take part.")] SessionPeerInput[]? peers = null,
        [Description("An object to store with a new session.")] JsonObject? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var members = peers is null ? null : SessionPeerInput.Map(peers);
        var session = await client.CallAsync(c =>
            c.GetOrCreateSessionAsync(workspace_id, session_id, metadata, peers: members, ct: cancellationToken), renamed: ("id", "session_id"))
            .ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["session_id"] = session.Id,
            ["created_at"] = session.CreatedAt,
        });
    }

    [McpServerTool(Name = "session_add_peers", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Session + "/peers")]
    [IfUnanswered("session_list_peers shows the members, but not their observe settings. Repeating the call is safe: it changes nothing more.")]
    [Description("Adds peers to a session. For a peer that is a member already, the observe settings you give replace the ones it has in this session, and a setting you leave out goes back to its default.")]
    public async Task<CallToolResult> SessionAddPeersAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The peers to add.")] SessionPeerInput[] peers,
        CancellationToken cancellationToken = default)
    {
        var members = SessionPeerInput.Map(peers);
        await client.CallAsync(c => c.AddSessionPeersAsync(workspace_id, session_id, members, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject { ["workspace_id"] = workspace_id, ["session_id"] = session_id });
    }

    [McpServerTool(Name = "session_remove_peers", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [RestRoute("DELETE", Routes.Session + "/peers")]
    [IfUnanswered("session_list_peers shows the members. Repeating the call changes nothing more.")]
    [Description("Ends the membership of peers in a session. A peer's past stays: its messages, what was concluded from them, and its view of the messages sent while it was a member. A peer that is not a member is ignored.")]
    public async Task<CallToolResult> SessionRemovePeersAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The ids of the peers to remove.")] string[] peer_ids,
        CancellationToken cancellationToken = default)
    {
        await client.CallAsync(c => c.RemoveSessionPeersAsync(workspace_id, session_id, peer_ids, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject { ["workspace_id"] = workspace_id, ["session_id"] = session_id });
    }

    [McpServerTool(Name = "session_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [RestRoute("DELETE", Routes.Session)]
    [OffByDefault(ToolSwitch.Deletes)]
    [IfUnanswered("session_list shows the session as not active once its deletion is accepted, and no longer when it is finished. Repeating the call changes nothing more.")]
    [Description("Deletes a session for good, with its messages, its summaries, the conclusions that belong to it and every conclusion that was reasoned only from those. The result says that the deletion was accepted; it finishes later, in the background. From then on nothing can be written to the session, and until it is finished session_list still shows it, as not active. Unless dreams are turned off in the workspace, a model then updates the peer cards concerned, in the background, which costs tokens.")]
    public async Task<CallToolResult> SessionDeleteAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        CancellationToken cancellationToken = default)
    {
        await client.CallAsync(c => c.DeleteSessionAsync(workspace_id, session_id, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new() { ["workspace_id"] = workspace_id, ["session_id"] = session_id, ["accepted"] = true });
    }
}
