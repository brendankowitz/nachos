using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>The tools about one peer and what it knows.</summary>
internal sealed class PeerTools(ToolClient client)
{
    // REST's own defaults, which a test compares.
    private const string MaxConclusionsText = "The most conclusions in the representation; 25 when omitted.";
    private const string SearchText = "Puts up to 10 of the conclusions closest to this text before the newest ones; both count towards max_conclusions.";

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

    [McpServerTool(Name = "peer_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/peers/list")]
    [Description("Lists the peers (people and agents) of a workspace, one page at a time, in the order they were created. Metadata and configuration are not included." + Listing.LongPage)]
    public async Task<CallToolResult> PeerListAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description(Listing.PageText)] int page = 1,
        [Description(Listing.SizeText), Range(1, Listing.MaxSize)] int size = Listing.DefaultSize,
        [Description(Listing.ReverseText)] bool reverse = false,
        [Description(Listing.PeerFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = Listing.Page(page, size, reverse);
        var peers = await client.CallAsync(c => c.ListPeersAsync(workspace_id, null, filters, request, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Paged(new() { ["workspace_id"] = workspace_id }, "peers", peers, Listing.Peer);
    }

    [McpServerTool(Name = "peer_list_sessions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Peer + "/sessions")]
    [Description("Lists the sessions a peer is a member of now, one page at a time, in the order they were created. is_active is false once a session is being deleted. Metadata and configuration are not included." + Listing.LongPage)]
    public async Task<CallToolResult> PeerListSessionsAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer whose sessions are listed.")] string peer_id,
        [Description(Listing.PageText)] int page = 1,
        [Description(Listing.SizeText), Range(1, Listing.MaxSize)] int size = Listing.DefaultSize,
        [Description(Listing.ReverseText)] bool reverse = false,
        [Description(Listing.SessionFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = Listing.Page(page, size, reverse);
        var sessions = await client.CallAsync(c => c.ListPeerSessionsAsync(workspace_id, peer_id, filters, request, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Paged(new() { ["workspace_id"] = workspace_id, ["peer_id"] = peer_id }, "sessions", sessions, Listing.Session);
    }

    [McpServerTool(Name = "peer_chat", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false)]
    [RestRoute("POST", Routes.Peer + "/chat")]
    [Description("Asks a question and answers it from what a peer knows. This runs a language model on the server: it costs tokens, takes longer than the other tools and may word the answer differently each time. To only read what is stored, use peer_get_context or peer_search. content is null when nothing was found to answer from.")]
    public async Task<CallToolResult> PeerChatAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer whose knowledge answers.")] string peer_id,
        [Description("The question."), MaxLength(Listing.MaxQueryCharacters)] string query,
        [Description("The peer the question is about; peer_id itself when omitted.")] string? target = null,
        [Description("Use only what was said in this session.")] string? session_id = null,
        [Description("How much work goes into the answer: minimal, low, medium, high or max. More costs more tokens and time.")] string reasoning_level = "low",
        CancellationToken cancellationToken = default)
    {
        var options = new DialecticOptions(query, reasoning_level, SessionId: session_id, Target: target);
        var answer = await client.CallAsync(c => c.ChatAsync(workspace_id, peer_id, options, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["peer_id"] = peer_id,
            ["target"] = target ?? peer_id,
            ["session_id"] = session_id,
            ["content"] = answer.Content,
        }, "content");
    }

    [McpServerTool(Name = "peer_get_context", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Peer + "/context")]
    [Description("Reads what a peer knows in one call: its representation (the newest conclusions it holds, as text, up to max_conclusions) and its card (a short list of lasting facts). By default this is what the peer knows about itself; set target for what it knows about another peer.")]
    public async Task<CallToolResult> PeerGetContextAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer whose view is read.")] string peer_id,
        [Description("The peer the knowledge is about; peer_id itself when omitted.")] string? target = null,
        [Description(SearchText + Listing.InUrl)] string? search_query = null,
        [Description(MaxConclusionsText), Range(1, 100)] int? max_conclusions = null,
        CancellationToken cancellationToken = default)
    {
        var query = new PeerContextQuery(target, search_query, MaxConclusions: max_conclusions);
        var context = await client.CallAsync(c => c.GetPeerContextAsync(workspace_id, peer_id, query, cancellationToken))
            .ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["peer_id"] = context.PeerId,
            ["target"] = context.TargetId,
            ["representation"] = context.Representation,
            ["peer_card"] = JsonSerializer.SerializeToNode(context.PeerCard),
        }, "representation", "peer_card");
    }

    [McpServerTool(Name = "peer_get_representation", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Peer + "/representation")]
    [Description("Reads a peer's representation: the newest conclusions it holds about itself, or about target, as text, up to max_conclusions. Unlike peer_get_context it can be narrowed to one session or by a filter, and it has no card. representation is empty when there are no conclusions.")]
    public async Task<CallToolResult> PeerGetRepresentationAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer whose view is read.")] string peer_id,
        [Description("The peer the conclusions are about; peer_id itself when omitted.")] string? target = null,
        [Description("Use only what was stated in this session.")] string? session_id = null,
        [Description(SearchText), MaxLength(Listing.MaxQueryCharacters)] string? search_query = null,
        [Description(MaxConclusionsText), Range(1, 100)] int? max_conclusions = null,
        [Description(Listing.RepresentationFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = new PeerRepresentationGet(session_id, target, search_query, MaxConclusions: max_conclusions, Filters: filters);
        var response = await client.CallAsync(c => c.GetRepresentationAsync(workspace_id, peer_id, request, cancellationToken))
            .ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["peer_id"] = peer_id,
            ["target"] = target ?? peer_id,
            ["session_id"] = session_id,
            ["representation"] = response.Representation,
        }, "representation");
    }

    [McpServerTool(Name = "peer_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Peer + "/search")]
    [Description("Searches the messages a peer could have seen, from anyone, by meaning and by words, best matches first: those of its sessions sent while it was a member, and those it sent itself. A peer_id that does not exist finds nothing, like a search without matches. Message metadata is not included; message_get reads it." + Listing.LongMatches)]
    public async Task<CallToolResult> PeerSearchAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer whose sessions are searched.")] string peer_id,
        [Description("The text to search for."), MaxLength(Listing.MaxQueryCharacters)] string query,
        [Description(Listing.LimitText), Range(1, Listing.MaxSize)] int limit = Listing.DefaultLimit,
        [Description(Listing.MessageFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var options = new MessageSearchOptions(query, Listing.AtMost(Listing.MaxSize, limit, "limit"), filters);
        var found = await client.CallAsync(c => c.SearchPeerAsync(workspace_id, peer_id, options, cancellationToken)).ConfigureAwait(false);
        return Listing.Entries(new() { ["workspace_id"] = workspace_id, ["peer_id"] = peer_id }, "messages", found, Listing.MessageOfAnySession);
    }

    [McpServerTool(Name = "peer_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/peers")]
    [IfUnanswered("peer_list shows whether the peer exists. Repeating the call changes nothing more.")]
    [Description("Makes sure that a peer (a person or an agent) exists, and returns it. A peer that exists already is returned unchanged, whatever metadata you give; created_at shows when it was created.")]
    public async Task<CallToolResult> PeerCreateAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer id: 1 to 512 letters, digits, underscores or hyphens.")] string peer_id,
        [Description("An object to store with a new peer.")] JsonObject? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var peer = await client.CallAsync(c => c.GetOrCreatePeerAsync(workspace_id, peer_id, metadata, ct: cancellationToken),
            renamed: ("id", "peer_id")).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["peer_id"] = peer.Id,
            ["created_at"] = peer.CreatedAt,
        });
    }

    [McpServerTool(Name = "peer_set_card", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [RestRoute("PUT", Routes.Peer + "/card")]
    [IfUnanswered("peer_get_card shows the card as it is. Repeating the call changes nothing more.")]
    [Description("Replaces a whole peer card, the short list of lasting facts a peer holds about itself or, with target, about another peer. Entries you leave out are gone, so read the card with peer_get_card first. A later dream may rewrite the card.")]
    public async Task<CallToolResult> PeerSetCardAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The peer who holds the facts.")] string peer_id,
        [Description("All entries of the new card, one short fact each: at most 2,000 characters in an entry and 40,000 in all. An empty list empties the card."), MaxLength(100)] string[] peer_card,
        [Description("The peer the facts are about; peer_id itself when omitted.")] string? target = null,
        CancellationToken cancellationToken = default)
    {
        await client.CallAsync(c => c.SetPeerCardAsync(workspace_id, peer_id, peer_card, target, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["peer_id"] = peer_id,
            ["target"] = target ?? peer_id,
        });
    }
}
