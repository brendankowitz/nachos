using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Llm;

/// <summary>Embedding requests whose vectors go into the store, so their number and size are checked.</summary>
internal static class EmbeddingRequests
{
    /// <summary>
    /// Embedded after inputs were refused (<see cref="ProviderFailure.IsInputRefusal"/>), to tell bad inputs from a generator
    /// that refuses all.
    /// </summary>
    public const string ProbeText = "embedding health check";

    /// <summary>The vectors of <paramref name="texts"/>, in their order, from one request.</summary>
    /// <exception cref="EmbeddingShapeException">The generator returned the wrong number or size of vectors.</exception>
    public static async Task<IReadOnlyList<ReadOnlyMemory<float>>> GenerateAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var embeddings = await generator.GenerateAsync(texts, cancellationToken: ct).ConfigureAwait(false);
        if (embeddings.Count != texts.Count || embeddings.Any(e => e.Vector.Length != VectorSpace.Dimensions))
        {
            throw FailureReasons.With(
                new EmbeddingShapeException(
                    $"The embedding generator returned {embeddings.Count} vectors for {texts.Count} texts, or vectors " +
                    $"that are not {VectorSpace.Dimensions} long. Check the Embeddings configuration."),
                FailureReasons.WrongVectors);
        }

        return [.. embeddings.Select(e => e.Vector)];
    }
}
