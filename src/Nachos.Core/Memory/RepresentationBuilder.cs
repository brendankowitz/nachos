using Microsoft.Extensions.AI;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;

namespace Nachos.Core.Memory;

/// <summary>
/// Builds the working representation one peer holds of another (spec §11.4) from stored conclusions, without a model
/// call.
/// </summary>
/// <remarks>
/// <para>
/// Three sources, in rank order: the semantic matches of the search query (only when one is given), the most frequently
/// derived conclusions (only when asked for), and the most recent ones. A conclusion found by several sources keeps its
/// best rank. When there are more than <see cref="RepresentationQuery.MaxConclusions"/>, the best-ranked survive, and
/// within a source its own order decides (nearest, most derived, newest).
/// </para>
/// <para>
/// The output is one Markdown section per level that has conclusions, in level order, each a bullet list ordered by
/// rank, then creation time, then id, so the same memory always renders the same text.
/// </para>
/// </remarks>
public sealed class RepresentationBuilder(
    IMemoryStore store,
    IEmbeddingGenerator<string, Embedding<float>>? embeddings = null,
    MessageChunker? chunker = null)
{
    /// <summary>The Markdown representation <paramref name="observerName"/> holds of <paramref name="observedName"/>.</summary>
    public async Task<string> BuildAsync(
        string workspaceName,
        string observerName,
        string observedName,
        VisibilityPolicy policy,
        RepresentationQuery query,
        CancellationToken ct)
    {
        var ranked = await RankAsync(workspaceName, observerName, observedName, policy, query, ct).ConfigureAwait(false);
        return ranked.Format(ranked.Count);
    }

    /// <summary>
    /// The conclusions <see cref="BuildAsync"/> would render, best-ranked first, so a caller can render fewer of them
    /// without reading again. A long search query is embedded as its first chunk alone, because the model rejects a longer
    /// input as a client error, which no retry can fix.
    /// </summary>
    public async Task<RankedRepresentation> RankAsync(
        string workspaceName,
        string observerName,
        string observedName,
        VisibilityPolicy policy,
        RepresentationQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(query);
        var filter = policy.Restrict(ConclusionCollection.Filter(observerName, observedName, query.Filter));
        var sources = new List<IReadOnlyList<ConclusionRecord>>(3);
        // A query the chunker finds blank has nothing to search for: the read goes on as if none had been given.
        var text = query.SearchQuery is null || chunker is null ? query.SearchQuery : chunker.FirstChunk(query.SearchQuery, ct);
        if (text is not null)
        {
            var vector = await QueryEmbedding.EmbedAsync(embeddings, text, ct).ConfigureAwait(false);
            var matches = await store.Conclusions.QueryAsync(
                workspaceName, vector, query.SearchTopK, query.SearchMaxDistance, filter, ct).ConfigureAwait(false);
            sources.Add([.. matches.Select(m => m.Conclusion)]);
        }

        var newest = new PageRequest(Size: query.MaxConclusions, Reverse: true);
        if (query.IncludeMostFrequent)
        {
            sources.Add((await store.Conclusions.ListAsync(workspaceName, filter, ConclusionOrder.TimesDerived, newest, ct)
                .ConfigureAwait(false)).Items);
        }

        sources.Add((await store.Conclusions.ListAsync(workspaceName, filter, ConclusionOrder.CreatedAt, newest, ct)
            .ConfigureAwait(false)).Items);

        return new RankedRepresentation(Merge(sources, policy, query.MaxConclusions));
    }

    private static List<(int Rank, ConclusionRecord Conclusion)> Merge(
        List<IReadOnlyList<ConclusionRecord>> sources, VisibilityPolicy policy, int maxConclusions)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<(int Rank, ConclusionRecord Conclusion)>(maxConclusions);
        for (var rank = 0; rank < sources.Count && kept.Count < maxConclusions; rank++)
        {
            foreach (var conclusion in sources[rank])
            {
                if (kept.Count == maxConclusions)
                {
                    break;
                }

                if (policy.Allows(conclusion) && seen.Add(conclusion.PublicId))
                {
                    kept.Add((rank, conclusion));
                }
            }
        }

        return kept;
    }
}
