namespace Nachos.Core.Llm;

/// <summary>
/// The generator answered with vectors of the wrong number or size, or a probe with one that is not finite: its
/// configuration, not an input.
/// </summary>
internal sealed class EmbeddingShapeException(string message) : InvalidOperationException(message);
