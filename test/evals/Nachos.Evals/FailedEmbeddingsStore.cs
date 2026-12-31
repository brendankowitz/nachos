using System.Collections.Concurrent;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;

namespace Nachos.Evals;

/// <summary>
/// The run's store, recording every embedding the reconciler gives up on (<see cref="IEmbeddingStore.MarkFailedAsync"/>).
/// Such an item leaves the backlog without a vector, so the queue drains while its text is missing from vector reads, and
/// the store offers no count of them. Everything else passes straight through. Thread-safe, as the store it wraps.
/// </summary>
/// <remarks>
/// A failure is recorded before the store is told, so a reader that sees the backlog drained also sees every failure that
/// drained it. A mark the store then rejects stays recorded, since the reconciler gave up on the item either way; a repeated
/// mark is recorded once.
/// </remarks>
/// <param name="betweenUpdates">Test-only: awaited between recording a failure and marking it in the store.</param>
internal sealed class FailedEmbeddingsStore(IMemoryStore inner, Func<Task>? betweenUpdates = null) : IMemoryStore
{
    private readonly ConcurrentDictionary<PendingEmbedding, byte> _failed = new();

    /// <summary>Every item marked failed so far, in any workspace, each once.</summary>
    public IReadOnlyList<PendingEmbedding> Failed => [.. _failed.Keys];

    public IWorkspaceStore Workspaces => inner.Workspaces;

    public IPeerStore Peers => inner.Peers;

    public ISessionStore Sessions => inner.Sessions;

    public IScopeStore Scopes => inner.Scopes;

    public IMessageStore Messages => inner.Messages;

    public IGrantStore Grants => inner.Grants;

    public IIdempotencyStore Idempotency => inner.Idempotency;

    public IConclusionStore Conclusions => inner.Conclusions;

    public IPeerCardStore PeerCards => inner.PeerCards;

    public IWorkQueue WorkQueue => inner.WorkQueue;

    public IEmbeddingStore Embeddings => new RecordingEmbeddingStore(inner.Embeddings, _failed, betweenUpdates);

    public ISummaryStore Summaries => inner.Summaries;

    public IMessageSearch Search => inner.Search;

    public IDeletionStore Deletion => inner.Deletion;

    public IDreamStore Dreams => inner.Dreams;

    public bool IsTransientFailure(Exception exception) => inner.IsTransientFailure(exception);

    public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

    private sealed class RecordingEmbeddingStore(
        IEmbeddingStore inner, ConcurrentDictionary<PendingEmbedding, byte> failed, Func<Task>? betweenUpdates) : IEmbeddingStore
    {
        public async Task MarkFailedAsync(PendingEmbedding pending, CancellationToken ct)
        {
            failed.TryAdd(pending, 0);
            if (betweenUpdates is not null)
            {
                await betweenUpdates().ConfigureAwait(false);
            }

            await inner.MarkFailedAsync(pending, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<PendingEmbedding>> ListPendingAsync(int limit, CancellationToken ct) => inner.ListPendingAsync(limit, ct);

        public Task<IReadOnlyList<PendingEmbedding>> ListPendingAsync(int limit, int skip, CancellationToken ct) =>
            inner.ListPendingAsync(limit, skip, ct);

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
