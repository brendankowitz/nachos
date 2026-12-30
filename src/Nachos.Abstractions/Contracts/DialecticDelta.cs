using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>A piece of a streamed chat answer.</summary>
public sealed record DialecticDelta(
    [property: JsonPropertyName("content")] string Content);
