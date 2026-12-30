namespace Nachos.Core.Deriver;

/// <summary>A validated explicit fact, ready to deduplicate and store.</summary>
/// <param name="Content">Normalized with <see cref="ConclusionDeduplicator.Normalize"/>.</param>
/// <param name="Embedding">
/// The embedding of <paramref name="Content"/>, or null when the embedding provider refused it: the fact then only matches
/// its exact text, and is stored without a vector.
/// </param>
/// <param name="SourceMessageIds">The target peer's messages that state the fact, in batch order.</param>
public sealed record DerivedFact(string Content, ReadOnlyMemory<float>? Embedding, IReadOnlyList<string> SourceMessageIds);
