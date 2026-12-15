using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>A message that was supplied to the model, by identity only: its content is never repeated.</summary>
public sealed record EvidenceMessageRef(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);
