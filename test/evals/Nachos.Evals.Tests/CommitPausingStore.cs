using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;

namespace Nachos.Evals.Tests;

/// <summary>
/// A store that holds the Deriver between its commit and its dedup sample: once a <see cref="IConclusionStore.CommitDerivationAsync"/>
/// leaves its workspace with no pending or in-progress work, the commit is applied and then does not return until the
/// worker is stopped (its token is cancelled). The Deriver publishes <c>nachos.dedup.ratio</c> only after the commit returns,
/// so the queue already reads as drained while that batch's sample is still unpublished. Everything else passes through.
/// </summary>
internal sealed class CommitPausingStore(IMemoryStore inner) : IMemoryStore
{
    private readonly PausingConclusionStore _conclusions = new(inner.Conclusions, inner.WorkQueue);

    /// <summary>How many commits were held: each the last of its workspace.</summary>
    public int PausedCommits => _conclusions.Paused;

    public IWorkspaceStore Workspaces => inner.Workspaces;

    public IPeerStore Peers => inner.Peers;

    public ISessionStore Sessions => inner.Sessions;

    public IMessageStore Messages => inner.Messages;

    public IGrantStore Grants => inner.Grants;

    public IIdempotencyStore Idempotency => inner.Idempotency;

    public IConclusionStore Conclusions => _conclusions;

    public IPeerCardStore PeerCards => inner.PeerCards;

    public IWorkQueue WorkQueue => inner.WorkQueue;

    public IEmbeddingStore Embeddings => inner.Embeddings;

    public ISummaryStore Summaries => inner.Summaries;

    public IMessageSearch Search => inner.Search;

    public IDeletionStore Deletion => inner.Deletion;

    public bool IsTransientFailure(Exception exception) => inner.IsTransientFailure(exception);

    public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

    private sealed class PausingConclusionStore(IConclusionStore inner, IWorkQueue queue) : IConclusionStore
    {
        private int _paused;

        public int Paused => Volatile.Read(ref _paused);

        public async Task CommitDerivationAsync(WorkLease lease, DerivationChanges changes, CancellationToken ct)
        {
            await inner.CommitDerivationAsync(lease, changes, ct).ConfigureAwait(false);
            var status = await queue.GetStatusAsync(lease.Items[0].WorkspaceName!, null, null, null, CancellationToken.None)
                .ConfigureAwait(false);
            if (status.Totals is not { Pending: 0, InProgress: 0 })
            {
                return;
            }

            Interlocked.Increment(ref _paused);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The commit itself succeeded, so it returns normally and the Deriver goes on to publish its sample.
            }
        }

        public Task<CollectionRecord?> GetCollectionAsync(string workspaceName, string observerName, string observedName, CancellationToken ct) =>
            inner.GetCollectionAsync(workspaceName, observerName, observedName, ct);

        public Task<ConclusionRecord?> FindExactAsync(
            string workspaceName, string observerName, string observedName, ConclusionLevel level, string content, string? restrictToSession,
            CancellationToken ct) =>
            inner.FindExactAsync(workspaceName, observerName, observedName, level, content, restrictToSession, ct);

        public Task<ConclusionMatch?> FindNearestAsync(
            string workspaceName, string observerName, string observedName, ConclusionLevel level, ReadOnlyMemory<float> vector,
            double maxDistance, string? restrictToSession, CancellationToken ct) =>
            inner.FindNearestAsync(workspaceName, observerName, observedName, level, vector, maxDistance, restrictToSession, ct);

        public Task<Page<ConclusionRecord>> ListAsync(
            string workspaceName, FilterNode? filter, ConclusionOrder order, PageRequest page, CancellationToken ct) =>
            inner.ListAsync(workspaceName, filter, order, page, ct);

        public Task<IReadOnlyList<ConclusionMatch>> QueryAsync(
            string workspaceName, ReadOnlyMemory<float> vector, int topK, double? maxDistance, FilterNode? filter, CancellationToken ct) =>
            inner.QueryAsync(workspaceName, vector, topK, maxDistance, filter, ct);

        public Task<ConclusionRecord?> GetAsync(string workspaceName, string publicId, CancellationToken ct) =>
            inner.GetAsync(workspaceName, publicId, ct);

        public Task<IReadOnlyList<ConclusionRecord>> InsertAsync(
            string workspaceName, IReadOnlyList<NewConclusion> conclusions, CancellationToken ct) =>
            inner.InsertAsync(workspaceName, conclusions, ct);

        public Task TombstoneAsync(string workspaceName, string publicId, CancellationToken ct) =>
            inner.TombstoneAsync(workspaceName, publicId, ct);

        public Task<int> PurgeTombstonesAsync(TimeSpan retention, CancellationToken ct) => inner.PurgeTombstonesAsync(retention, ct);
    }
}
