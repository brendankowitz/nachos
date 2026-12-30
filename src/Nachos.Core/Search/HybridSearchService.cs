using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Memory;

namespace Nachos.Core.Search;

/// <summary>
/// Message search (spec §11.5): vector and lexical candidates retrieved concurrently and fused with
/// <see cref="ReciprocalRankFusion"/>, and range reads of the same candidates (<see cref="ListAsync"/>). Every read takes
/// the request's <see cref="VisibilityPolicy"/>; inputs are trusted (the caller validated them).
/// </summary>
/// <remarks>
/// The embedding generator is optional: without one, search is lexical only rather than unavailable, because the lexical
/// half alone is useful. The host warns about the missing generator once, at startup. The chunker, registered with the
/// generator, caps what is embedded: only the query's first chunk, because the model rejects a longer input as a client
/// error, which no retry can fix. A workspace-scoped vector retrieval compares at most
/// <see cref="SearchOptions.MaxVectorCandidates"/> chunks. Narrower scopes are not capped: they read only their own chunks
/// through index seeks, and a "most recent first" cap would turn those seeks into a scan of every chunk (measured in the M3
/// benchmark: peer search went from 0.6 s to 1.6 s at 1M messages).
/// </remarks>
public sealed class HybridSearchService(
    IMemoryStore store,
    IOptions<NachosOptions> options,
    IEmbeddingGenerator<string, Embedding<float>>? embeddings = null,
    MessageChunker? chunker = null)
{
    /// <summary>How many candidates each method retrieves per requested result.</summary>
    public const int CandidatesPerResult = 4;

    /// <summary>
    /// The <paramref name="limit"/> best visible messages of <paramref name="request"/> for <paramref name="query"/>. A
    /// blank query finds nothing and reads only that the workspace exists. A query with no word (<see cref="LexicalQuery.Terms"/>) skips lexical
    /// retrieval. Lexical retrieval reads the whole query; vector retrieval embeds only its first chunk when there is a
    /// chunker.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace does not exist.</exception>
    /// <exception cref="ServiceUnavailableException">The embedding service failed transiently.</exception>
    public async Task<IReadOnlyList<MessageRecord>> SearchAsync(
        MessageSearchRequest request, string query, int limit, VisibilityPolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var terms = LexicalQuery.Terms(query);
        if (string.IsNullOrWhiteSpace(query) || (terms.Count == 0 && embeddings is null))
        {
            // Nothing to retrieve by: no rows, but a workspace that does not exist is still said to be missing.
            _ = await store.Workspaces.GetAsync(request.WorkspaceName, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Workspace '{request.WorkspaceName}' not found.");
            return [];
        }

        var visible = request with { Filter = policy.RestrictMessages(request.Filter) };
        var take = CandidatesPerResult * limit;
        var vectorCap = request.Scope is MessageSearchScope.Workspace ? options.Value.Search.MaxVectorCandidates : null;
        var vector = VectorAsync();
        var lexical = terms.Count == 0
            ? Task.FromResult<IReadOnlyList<MessageHit>>([])
            : store.Search.LexicalAsync(visible, terms, take, ct);
        await Task.WhenAll(vector, lexical).ConfigureAwait(false);

        var fused = ReciprocalRankFusion.Fuse([await vector.ConfigureAwait(false), await lexical.ConfigureAwait(false)]);
        return [.. fused.Where(policy.Allows).Take(limit)];

        async Task<IReadOnlyList<MessageHit>> VectorAsync()
        {
            if (embeddings is null)
            {
                return [];
            }

            var text = chunker?.FirstChunk(query, ct) ?? query;
            var embedded = await QueryEmbedding.EmbedAsync(embeddings, text, ct).ConfigureAwait(false);
            return await store.Search.VectorAsync(visible, embedded, take, vectorCap, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The first <paramref name="take"/> visible messages of <paramref name="request"/> inside <paramref name="window"/>,
    /// in the window's order. The store reads them narrowed to what <paramref name="policy"/> shows, and every returned
    /// message passes <see cref="VisibilityPolicy.Allows(MessageRecord)"/> again, so a page holds fewer messages than the
    /// store returned only when the policy hides a row. A page can also be short because the window holds fewer than
    /// <paramref name="take"/> candidates.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="take"/> is less than 1 or more than 100.</exception>
    public async Task<IReadOnlyList<MessageRecord>> ListAsync(
        MessageSearchRequest request, MessageWindow window, int take, VisibilityPolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(policy);
        var visible = request with { Filter = policy.RestrictMessages(request.Filter) };
        var listed = await store.Search.ListAsync(visible, window, take, ct).ConfigureAwait(false);
        return [.. listed.Where(policy.Allows)];
    }
}
