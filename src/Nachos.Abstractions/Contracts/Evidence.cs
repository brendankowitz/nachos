using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>
/// What a chat answer was built from, collated from what was read rather than reported by the model. Empty lists mean
/// evidence was asked for and nothing was read.
/// </summary>
/// <param name="Conclusions">The conclusions supplied to the model.</param>
/// <param name="Messages">The messages supplied to the model, by identity only.</param>
/// <param name="ToolCalls">Every tool call that executed successfully, in call order.</param>
/// <param name="ReasoningTraceId">The request's trace id, or null when no trace was active.</param>
public sealed record Evidence(
    [property: JsonPropertyName("conclusions")] IReadOnlyList<EvidenceObservation> Conclusions,
    [property: JsonPropertyName("messages")] IReadOnlyList<EvidenceMessageRef> Messages,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<EvidenceToolCall> ToolCalls,
    [property: JsonPropertyName("reasoning_trace_id")] string? ReasoningTraceId);
