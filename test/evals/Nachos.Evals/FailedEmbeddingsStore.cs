using System.Collections.Concurrent;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;

namespace Nachos.Evals;

/// <summary>
/// The run's store, recording every embedding the reconciler gives up on (<see cref="IEmbeddingStore.MarkFailedAsync"/>).
/// Such an item leaves the backlog without a vector, so the queue drains while its text is missing from vector reads, and
/// the store offers no count of them. Everything else passes straight through. Thread-safe, as the store it wraps.
/// </summary>
internal sealed class FailedEmbeddingsStore(IMemoryStore inner) : IMemoryStore
{
    private readonly ConcurrentQueue<PendingEmbedding> _failed = new();

    /// <summary>Every item marked failed so far, in any workspace.</summary>
    public IReadOnlyList<PendingEmbedding> Failed => [.. _failed];

    public IWorkspaceStore Workspaces => inner.Workspaces;

    public IPeerStore Peers => inner.Peers;

    public ISessionStore Sessions => inner.Sessions;

    public IMessageStore Messages => inner.Messages;

    public IGrantStore Grants => inner.Grants;

    public IIdempotencyStore Idempotency => inner.Idempotency;

    public IConclusionStore Conclusions => inner.Conclusions;

    public IPeerCardStore PeerCards => inner.PeerCards;

    public IWorkQueue WorkQueue => inner.WorkQueue;

    public IEmbeddingStore Embeddings => new RecordingEmbeddingStore(inner.Embeddings, _failed);

    public ISummaryStore Summaries => inner.Summaries;

    public IMessageSearch Search => inner.Search;

    public IDeletionStore Deletion => inner.Deletion;

    public bool IsTransientFailure(Exception exception) => inner.IsTransientFailure(exception);

    public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

    private sealed class RecordingEmbeddingStore(IEmbeddingStore inner, ConcurrentQueue<PendingEmbedding> failed) : IEmbeddingStore
    {
        public async Task MarkFailedAsync(PendingEmbedding pending, CancellationToken ct)
        {
            await inner.MarkFailedAsync(pending, ct).ConfigureAwait(false);
            failed.Enqueue(pending);
        }

        public Task<IReadOnlyList<PendingEmbedding>> ListPendingAsync(int limit, CancellationToken ct) => inner.ListPendingAsync(limit, ct);

        public Task<long> CountPendingAsync(CancellationToken ct) => inner.CountPendingAsync(ct);

        public Task<long> CountPendingAsync(PendingEmbeddingKind kind, CancellationToken ct) => inner.CountPendingAsync(kind, ct);

        public Task SaveAsync(PendingEmbedding pending, ReadOnlyMemory<float> embedding, string embeddingModel, CancellationToken ct) =>
            inner.SaveAsync(pending, embedding, embeddingModel, ct);

        public Task<IReadOnlyList<MessageRecord>> ListUnchunkedMessagesAsync(int limit, CancellationToken ct) =>
            inner.ListUnchunkedMessagesAsync(limit, ct);

        public Task AddChunksAsync(IReadOnlyList<MessageChunk> chunks, CancellationToken ct) => inner.AddChunksAsync(chunks, ct);

        public Task<EmbeddingSpace?> GetSpaceAsync(CancellationToken ct) => inner.GetSpaceAsync(ct);

        public Task<IReadOnlyList<string?>> ListVectorModelsAsync(CancellationToken ct) => inner.ListVectorModelsAsync(ct);

        public Task<EmbeddingSpace> StampSpaceAsync(EmbeddingSpace space, CancellationToken ct) => inner.StampSpaceAsync(space, ct);

        public Task<long> ResetSpaceAsync(EmbeddingSpace space, int batchSize, CancellationToken ct) =>
            inner.ResetSpaceAsync(space, batchSize, ct);
    }
}
