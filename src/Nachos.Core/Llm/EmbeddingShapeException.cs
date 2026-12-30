namespace Nachos.Core.Llm;

/// <summary>The generator answered with vectors of the wrong number or size: its configuration, not an input.</summary>
internal sealed class EmbeddingShapeException(string message) : InvalidOperationException(message);
