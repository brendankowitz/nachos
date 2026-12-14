using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>A conclusion that was supplied to the model.</summary>
/// <param name="Id">The conclusion's public id.</param>
/// <param name="Content">The conclusion text.</param>
/// <param name="ObserverId">The peer that holds the conclusion.</param>
/// <param name="ObservedId">The peer it is about.</param>
/// <param name="SessionId">The session an explicit conclusion was stated in; null when it is not session-attributed.</param>
/// <param name="Level">One of <c>explicit</c>, <c>deductive</c>, <c>inductive</c> or <c>contradiction</c>.</param>
/// <param name="SourceIds">The ids of the conclusions this one was reasoned from; empty for explicit conclusions.</param>
/// <param name="CreatedAt">When the conclusion was created.</param>
public sealed record EvidenceObservation(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("observer_id")] string ObserverId,
    [property: JsonPropertyName("observed_id")] string ObservedId,
    [property: JsonPropertyName("session_id")] string? SessionId,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("source_ids")] IReadOnlyList<string> SourceIds,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);
