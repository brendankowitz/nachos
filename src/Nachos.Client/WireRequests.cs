using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nachos.Abstractions.Contracts;

namespace Nachos.Client;

// Request bodies, named after their wire-manifest schemas. Null members are omitted on the wire
// (NachosHttpClient's serializer ignores nulls), which is how "unchanged" / "inherit" / "no filter" is expressed.

/// <summary><c>WorkspaceCreate</c>.</summary>
internal sealed record WorkspaceCreate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("metadata")] JsonObject? Metadata,
    [property: JsonPropertyName("configuration")] WorkspaceConfiguration? Configuration);

/// <summary><c>WorkspaceUpdate</c>.</summary>
internal sealed record WorkspaceUpdate(
    [property: JsonPropertyName("metadata")] JsonObject? Metadata,
    [property: JsonPropertyName("configuration")] WorkspaceConfiguration? Configuration);

/// <summary><c>PeerCreate</c>.</summary>
internal sealed record PeerCreate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("metadata")] JsonObject? Metadata,
    [property: JsonPropertyName("configuration")] JsonObject? Configuration);

/// <summary><c>PeerUpdate</c>.</summary>
internal sealed record PeerUpdate(
    [property: JsonPropertyName("metadata")] JsonObject? Metadata,
    [property: JsonPropertyName("configuration")] JsonObject? Configuration);

/// <summary><c>PeerGet</c>: <c>kind</c> is absent for regular peers, else <c>"scope"</c> or <c>"all"</c>.</summary>
internal sealed record PeerGet(
    [property: JsonPropertyName("filters")] JsonObject? Filters,
    [property: JsonPropertyName("kind")] string? Kind);

/// <summary><c>SessionCreate</c>.</summary>
internal sealed record SessionCreate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("metadata")] JsonObject? Metadata,
    [property: JsonPropertyName("configuration")] SessionConfiguration? Configuration,
    [property: JsonPropertyName("peers")] IReadOnlyDictionary<string, SessionPeerConfig>? Peers,
    [property: JsonPropertyName("scopes")] IReadOnlyList<string>? Scopes);

/// <summary><c>WorkspaceSessionGet</c>.</summary>
internal sealed record SessionListBody(
    [property: JsonPropertyName("filters")] JsonObject? Filters,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("in_no_scope")] bool? InNoScope);

/// <summary><c>SessionUpdate</c>.</summary>
internal sealed record SessionUpdate(
    [property: JsonPropertyName("metadata")] JsonObject? Metadata,
    [property: JsonPropertyName("configuration")] SessionConfiguration? Configuration);

/// <summary>The filter-only list bodies: <c>WorkspaceGet</c>, <c>SessionGet</c>, <c>MessageGet</c>.</summary>
internal sealed record FilterBody(
    [property: JsonPropertyName("filters")] JsonObject? Filters);

/// <summary><c>MessageBatchCreate</c>.</summary>
internal sealed record MessageBatchCreate(
    [property: JsonPropertyName("messages")] IReadOnlyList<MessageCreate> Messages);

/// <summary><c>MessageUpdate</c>.</summary>
internal sealed record MessageUpdate(
    [property: JsonPropertyName("metadata")] JsonObject? Metadata);

/// <summary>Body of the Nachos extension route <c>POST /v3/admin/grants</c>.</summary>
internal sealed record GrantCreate(
    [property: JsonPropertyName("object_id")] string ObjectId,
    [property: JsonPropertyName("workspace_id")] string? WorkspaceId,
    [property: JsonPropertyName("role")] string Role);

/// <summary><c>ConclusionBatchCreate</c>.</summary>
internal sealed record ConclusionBatchCreate(
    [property: JsonPropertyName("conclusions")] IReadOnlyList<ConclusionCreate> Conclusions);

/// <summary><c>PeerCardSet</c>.</summary>
internal sealed record PeerCardSet(
    [property: JsonPropertyName("peer_card")] IReadOnlyList<string> PeerCard);

/// <summary>Body of <c>POST W/schedule_dream</c>; a null <c>observed</c> or <c>session_id</c> is left out.</summary>
internal sealed record ScheduleDreamRequest(
    [property: JsonPropertyName("dream_type")] string DreamType,
    [property: JsonPropertyName("observer")] string Observer,
    [property: JsonPropertyName("observed")] string? Observed,
    [property: JsonPropertyName("rebuild")] bool Rebuild,
    [property: JsonPropertyName("session_id")] string? SessionId);
