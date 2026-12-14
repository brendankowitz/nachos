using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>One Server-Sent Event of a streamed chat answer.</summary>
/// <param name="Delta">The next piece of the answer; absent on the terminal frame.</param>
/// <param name="Done">True on the terminal frame.</param>
/// <param name="Evidence">What was read and run; only on the terminal frame, and only when asked for.</param>
public sealed record DialecticStreamFrame(
    [property: JsonPropertyName("delta"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]     DialecticDelta? Delta = null,
        [property: JsonPropertyName("done"), JsonRequired] bool Done = false,
        [property: JsonPropertyName("evidence"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Evidence? Evidence = null);
