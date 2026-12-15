using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;

namespace Nachos.Evals.Tests;

/// <summary>
/// A store that holds the Deriver between its commit and its dedup sample: once a <see cref="IConclusionStore.CommitDerivationAsync"/>
/// leaves its workspace with no pending or in-progress work, the commit is applied and then does not return until the
/// worker is stopped. The Deriver publishes <c>nachos.dedup.ratio</c> only after the commit returns, so the queue already
/// reads as drained while that batch's sample is still unpublished. Everything else passes through.
/// </summary>
/// <remarks>
/// The worker's stop is its stopping token, which its loops pass to <see cref="IWorkQueue.TryAcquireAsync"/> (the reconciler
/// leases with <see cref="IWorkQueue.TryLeaseAsync"/> instead). The commit's own token is no use: it is the lease keeper's,
/// which a renewal also cancels on finding the lease already completed by the commit, long before the worker stops.
/// </remarks>
internal sealed class CommitPausingStore : IMemoryStore
{
    /// <summary>
    /// How long a held commit waits for the worker to stop: far longer than a host takes to stop it, and shorter than
    /// <see cref="EvalHost"/>'s 30-second wait for a stopped service, so a hold nothing releases is reported here, by name.
    /// </summary>
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);

    private readonly IMemoryStore _inner;
    private readonly StopObservingQueue _queue;
    private readonly PausingConclusionStore _conclusions;

    public CommitPausingStore(IMemoryStore inner)
    {
        _inner = inner;
        _queue = new StopObservingQueue(inner.WorkQueue);
        _conclusions = new PausingConclusionStore(inner.Conclusions, _queue);
    }

    /// <summary>How many commits were held: each the last of its workspace.</summary>
    public int PausedCommits => _conclusions.Paused;

    /// <summary>How many held commits the watchdog let go because the worker had not stopped; a passing run has none.</summary>
    public int HoldsReleasedByWatchdog => _conclusions.ReleasedByWatchdog;

    public IWorkspaceStore Workspaces => _inner.Workspaces;

    public IPeerStore Peers => _inner.Peers;

    public ISessionStore Sessions => _inner.Sessions;

    public IMessageStore Messages => _inner.Messages;

    public IGrantStore Grants => _inner.Grants;

    public IIdempotencyStore Idempotency => _inner.Idempotency;

    public IConclusionStore Conclusions => _conclusions;

    public IPeerCardStore PeerCards => _inner.PeerCards;

    public IWorkQueue WorkQueue => _queue;

    public IEmbeddingStore Embeddings => _inner.Embeddings;

    public ISummaryStore Summaries => _inner.Summaries;

    public IMessageSearch Search => _inner.Search;

    public IDeletionStore Deletion => _inner.Deletion;

    public bool IsTransientFailure(Exception exception) => _inner.IsTransientFailure(exception);

    public bool IsUnavailableFailure(Exception exception) => _inner.IsUnavailableFailure(exception);

    /// <summary>The work queue, recording the worker's stopping token from its acquisitions.</summary>
    private sealed class StopObservingQueue(IWorkQueue inner) : IWorkQueue
    {
        /// <summary>
        /// The token of the latest acquisition, which every loop of the worker passes. Set before the lease it returns
        /// exists, so a commit under that lease always reads it.
        /// </summary>
        public CancellationToken WorkerStopping { get; private set; }

        public Task<WorkLease?> TryAcquireAsync(
            string owner, IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, TimeSpan leaseDuration, CancellationToken ct)
        {
            WorkerStopping = ct;
            return inner.TryAcquireAsync(owner, taskTypes, leaseDuration, ct);
        }

        public Task<WorkLease?> TryLeaseAsync(string workUnitKey, string owner, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.TryLeaseAsync(workUnitKey, owner, leaseDuration, ct);

        public Task RenewAsync(WorkLease lease, TimeSpan leaseDuration, CancellationToken ct) => inner.RenewAsync(lease, leaseDuration, ct);

        public Task CompleteAsync(WorkLease lease, CancellationToken ct) => inner.CompleteAsync(lease, ct);

        public Task ReleaseAsync(WorkLease lease, TimeSpan retryDelay, CancellationToken ct) => inner.ReleaseAsync(lease, retryDelay, ct);

        public Task FailAsync(WorkLease lease, string reason, TimeSpan retryDelay, int maxAttempts, CancellationToken ct) =>
            inner.FailAsync(lease, reason, retryDelay, maxAttempts, ct);

        public Task<QueueStatusRecord> GetStatusAsync(
            string workspaceName, string? observerName, string? senderName, string? sessionName, CancellationToken ct) =>
            inner.GetStatusAsync(workspaceName, observerName, senderName, sessionName, ct);

        public Task<QueueBacklog> GetBacklogAsync(IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, CancellationToken ct) =>
            inner.GetBacklogAsync(taskTypes, ct);

        public Task<int> PruneSucceededAsync(TimeSpan retention, CancellationToken ct) => inner.PruneSucceededAsync(retention, ct);
    }

    private sealed class PausingConclusionStore(IConclusionStore inner, StopObservingQueue queue) : IConclusionStore
    {
        private int _paused;
        private int _releasedByWatchdog;

        public int Paused => Volatile.Read(ref _paused);

        public int ReleasedByWatchdog => Volatile.Read(ref _releasedByWatchdog);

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
            var workerStopping = queue.WorkerStopping;
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(workerStopping);
            watchdog.CancelAfter(Watchdog);
            await Task.Delay(Timeout.InfiniteTimeSpan, watchdog.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!workerStopping.IsCancellationRequested)
            {
                Interlocked.Increment(ref _releasedByWatchdog);
            }

            // The commit itself succeeded either way, so it returns normally and the Deriver goes on to publish its sample.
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
