using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>The body of <c>POST P/chat</c>: a question put to what a peer knows.</summary>
/// <param name="Query">The question, 1 to 10,000 characters.</param>
/// <param name="ReasoningLevel">One of <c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c> or <c>max</c>. An explicit null is a 422.</param>
/// <param name="Stream">Answers as Server-Sent Events. An explicit null is a 422.</param>
/// <param name="ResponseFormat">A JSON Schema the answer must match; the answer is then a JSON-encoded string.</param>
/// <param name="IncludeEvidence">Reports what was read and run. An explicit null is a 422.</param>
/// <param name="SessionId">Restricts the answer to one session.</param>
/// <param name="Target">The observed peer; the peer itself when null.</param>
/// <param name="Filters">A session allowlist: <c>{"session_id": id | [ids] | {"in": [ids]}}</c>.</param>
/// <param name="Scope">A scope id or a list of them. Until M6, omit it or pass null; any non-null value is a 422.</param>
public sealed record DialecticOptions(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("reasoning_level")] string ReasoningLevel = "low",
    [property: JsonPropertyName("stream")] bool Stream = false,
    [property: JsonPropertyName("response_format")] JsonObject? ResponseFormat = null,
    [property: JsonPropertyName("include_evidence")] bool IncludeEvidence = false,
    [property: JsonPropertyName("session_id")] string? SessionId = null,
    [property: JsonPropertyName("target")] string? Target = null,
    [property: JsonPropertyName("filters")] JsonObject? Filters = null,
    [property: JsonPropertyName("scope")] JsonNode? Scope = null);
