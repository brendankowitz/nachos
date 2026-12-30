namespace Nachos.Core.Llm;

/// <summary>
/// The generator answered a text with a vector that has a NaN or infinite component, which no store accepts. Of that text,
/// unless a probe is answered so too.
/// </summary>
internal sealed class EmbeddingNotFiniteException() : InvalidOperationException(
    "The embedding generator returned a vector with a component that is not a finite number.");
