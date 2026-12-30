using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>The JSON answer of <c>POST P/chat</c>.</summary>
/// <param name="Content">The answer, always written; null when nothing was read.</param>
/// <param name="Evidence">What was read and run; absent unless it was asked for.</param>
public sealed record DialecticResponse(
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("evidence"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Evidence? Evidence = null);
