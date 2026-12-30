using System.Collections.Concurrent;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;

namespace Nachos.Evals.Tests;

/// <summary>
/// A store that holds the Deriver between its commit and its dedup sample: once a <see cref="IConclusionStore.CommitDerivationAsync"/>
/// leaves its workspace with no outstanding work (<see cref="IWorkQueue.CountOutstandingAsync"/>, which the eval host's drain
/// waits on), the commit is applied and then does not return until the
/// worker is stopped. The Deriver publishes <c>nachos.dedup.ratio</c> only after the commit returns, so the queue already
/// reads as drained while that batch's sample is still unpublished. Once a commit is held its lease reads as lost, so
/// the lease keeper cancels the commit's token at its next renewal, well before the worker stops; never earlier, though
/// the commit itself ends the lease, so the hold and its lease-loss observer are always in place when that token is cancelled.
/// </summary>
/// <remarks>
/// <para>
/// The worker's stop is its stopping token, which its loops pass to <see cref="IWorkQueue.TryAcquireAsync"/> (the reconciler
/// leases with <see cref="IWorkQueue.TryLeaseAsync"/> instead). The commit's own token is no use: it is the lease keeper's,
/// which a lost lease cancels while the worker runs on.
/// </para>
/// <para>
/// The queue's status (<see cref="IWorkQueue.GetStatusAsync"/>) is withheld from every reader until
/// <see cref="RevealQueueStatus"/>, so a host waiting for a drained queue cannot stop the worker before the test lets it.
/// Everything else passes through.
/// </para>
/// <para>
/// Three hooks let a test reach the drain's count and the commit gate causally instead of waiting out a delay:
/// <see cref="NextOutstandingCount"/> hands over what the host's own next <see cref="IWorkQueue.CountOutstandingAsync"/>
/// measured (a poll that began after it was asked for, so the host had by then acted on the one before);
/// <see cref="CommitGatesSettled"/> says every commit that began has made its gate decision; and, if asked for at
/// construction, dream items stay out of the worker's admission (<see cref="IWorkQueue.TryAcquireAsync"/>) until
/// <see cref="AdmitDreams"/>, so a due dream no lease holds stays queued for as long as the test needs.
/// </para>
/// </remarks>
internal sealed class CommitPausingStore : IMemoryStore
{
    /// <summary>
    /// How long a held commit waits for the worker to stop: far longer than a host takes to stop it, and shorter than
    /// <see cref="EvalHost"/>'s 30-second shutdown limit, so a hold nothing releases is reported here, by name.
    /// </summary>
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);

    private readonly IMemoryStore _inner;
    private readonly ControlledQueue _queue;
    private readonly PausingConclusionStore _conclusions;

    /// <param name="inner">The store to hold commits of.</param>
    /// <param name="holdDreamAdmission">Whether the worker is kept from leasing dream items until <see cref="AdmitDreams"/>.</param>
    public CommitPausingStore(IMemoryStore inner, bool holdDreamAdmission = false)
    {
        _inner = inner;
        _queue = new ControlledQueue(inner.WorkQueue, holdDreamAdmission);
        _conclusions = new PausingConclusionStore(inner.Conclusions, _queue);
    }

    /// <summary>Completes once a commit is held.</summary>
    public Task CommitHeld => _conclusions.Held.Task;

    /// <summary>
    /// Completes once a held commit's token is first cancelled after its hold is set up, which until the worker stops only
    /// its lease being lost does; true if the hold's wait had already ended by then, as a wait that ends on the lease's token
    /// would have. It completes from the last-run of the callbacks registered on that token since the hold began, so any the
    /// hold registered have run by then.
    /// </summary>
    public Task<bool> LeaseLostWhileHeld => _conclusions.LeaseLost.Task;

    /// <summary>How many commits were held: each the last of its workspace.</summary>
    public int PausedCommits => _conclusions.Paused;

    /// <summary>How many held commits have returned, however they were released.</summary>
    public int HoldsEnded => _conclusions.Ended;

    /// <summary>How many held commits returned because the worker was stopping.</summary>
    public int HoldsReleasedByWorkerStop => _conclusions.ReleasedByWorkerStop;

    /// <summary>How many held commits the watchdog let go because the worker had not stopped; a passing run has none.</summary>
    public int HoldsReleasedByWatchdog => _conclusions.ReleasedByWatchdog;

    /// <summary>Lets <see cref="IWorkQueue.GetStatusAsync"/> readers, waiting or yet to come, through.</summary>
    public void RevealQueueStatus() => _queue.RevealStatus();

    /// <summary>
    /// The outstanding count (<see cref="IWorkQueue.CountOutstandingAsync"/>) of the first call that begins after this one:
    /// the host's drain polls it, so a second result in a row means the drain acted on the first and kept waiting.
    /// </summary>
    public Task<int> NextOutstandingCount() => _queue.NextCount();

    /// <summary>
    /// Whether every commit that began has made its gate decision (held, or let go), so <see cref="PausedCommits"/> is final
    /// for them. A commit's lease ends inside it, so read this after observing that no lease is held.
    /// </summary>
    public bool CommitGatesSettled => _conclusions.GatesSettled;

    /// <summary>Lets the worker lease dream items, if construction held them back.</summary>
    public void AdmitDreams() => _queue.AdmitDreams();

    public IWorkspaceStore Workspaces => _inner.Workspaces;

    public IPeerStore Peers => _inner.Peers;

    public ISessionStore Sessions => _inner.Sessions;

    public IScopeStore Scopes => _inner.Scopes;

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

    public IDreamStore Dreams => _inner.Dreams;

    public bool IsTransientFailure(Exception exception) => _inner.IsTransientFailure(exception);

    public bool IsUnavailableFailure(Exception exception) => _inner.IsUnavailableFailure(exception);

    /// <summary>
    /// The work queue, recording the worker's stopping token from its acquisitions, reporting a lease lost at its renewal
    /// only once revoked, withholding its status until revealed, reporting its outstanding counts to a waiting test, and
    /// leaving dream items out of the worker's admission while they are held back.
    /// </summary>
    private sealed class ControlledQueue(IWorkQueue inner, bool dreamsHeld) : IWorkQueue
    {
        private readonly TaskCompletionSource _statusRevealed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<(string WorkUnitKey, long FencingToken), bool> _committed = new();
        private volatile WorkLease? _revoked;
        private volatile bool _dreamsHeld = dreamsHeld;
        private TaskCompletionSource<int>? _nextCount;

        /// <summary>The queue itself, its status never withheld.</summary>
        public IWorkQueue Inner => inner;

        /// <summary>
        /// The token of the latest acquisition, which every loop of the worker passes. Set before the lease it returns
        /// exists, so a commit under that lease always reads it.
        /// </summary>
        public CancellationToken WorkerStopping { get; private set; }

        /// <summary>
        /// Marks <paramref name="lease"/> as committing, before its commit runs: the commit ends the lease, and from then on a
        /// renewal that finds it ended reads it as still held until it is revoked.
        /// </summary>
        public void Committing(WorkLease lease) => _committed.TryAdd((lease.WorkUnitKey, lease.FencingToken), true);

        /// <summary>Makes every later renewal of <paramref name="lease"/> fail as a lease lost to another owner would.</summary>
        public void Revoke(WorkLease lease) => _revoked = lease;

        public void RevealStatus() => _statusRevealed.TrySetResult();

        public void AdmitDreams() => _dreamsHeld = false;

        /// <summary>Completes with the result of the first <see cref="CountOutstandingAsync"/> call that begins after this one.</summary>
        public Task<int> NextCount()
        {
            var next = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _nextCount, next);
            return next.Task;
        }

        public Task<WorkLease?> TryAcquireAsync(
            string owner, IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, TimeSpan leaseDuration, CancellationToken ct)
        {
            WorkerStopping = ct;
            var admitted = _dreamsHeld
                ? taskTypes.Where(type => type.Key != WorkTaskType.Dream).ToDictionary()
                : taskTypes;
            return inner.TryAcquireAsync(owner, admitted, leaseDuration, ct);
        }

        public Task<WorkLease?> TryLeaseAsync(string workUnitKey, string owner, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.TryLeaseAsync(workUnitKey, owner, leaseDuration, ct);

        public async Task RenewAsync(WorkLease lease, TimeSpan leaseDuration, CancellationToken ct)
        {
            if (IsRevoked(lease))
            {
                throw new LeaseLostException(lease.WorkUnitKey);
            }

            try
            {
                await inner.RenewAsync(lease, leaseDuration, ct).ConfigureAwait(false);
            }
            catch (LeaseLostException) when (_committed.ContainsKey((lease.WorkUnitKey, lease.FencingToken)) && !IsRevoked(lease))
            {
                // Its commit ended it. Reporting that would cancel the commit's token while its hold is still being set up.
            }
        }

        public Task CompleteAsync(WorkLease lease, CancellationToken ct) => inner.CompleteAsync(lease, ct);

        public Task ReleaseAsync(WorkLease lease, TimeSpan retryDelay, CancellationToken ct) => inner.ReleaseAsync(lease, retryDelay, ct);

        public Task FailAsync(WorkLease lease, string reason, TimeSpan retryDelay, int maxAttempts, CancellationToken ct) =>
            inner.FailAsync(lease, reason, retryDelay, maxAttempts, ct);

        public async Task<QueueStatusRecord> GetStatusAsync(
            string workspaceName, string? observerName, string? senderName, string? sessionName, CancellationToken ct)
        {
            await _statusRevealed.Task.WaitAsync(ct).ConfigureAwait(false);
            return await inner.GetStatusAsync(workspaceName, observerName, senderName, sessionName, ct).ConfigureAwait(false);
        }

        public Task<QueueBacklog> GetBacklogAsync(IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> taskTypes, CancellationToken ct) =>
            inner.GetBacklogAsync(taskTypes, ct);

        public async Task<int> CountOutstandingAsync(string workspaceName, CancellationToken ct)
        {
            // Read before the count, so only a call that began after NextCount was asked for answers it.
            var waiting = Volatile.Read(ref _nextCount);
            var count = await inner.CountOutstandingAsync(workspaceName, ct).ConfigureAwait(false);
            waiting?.TrySetResult(count);
            return count;
        }

        public Task<int> PruneSucceededAsync(TimeSpan retention, CancellationToken ct) => inner.PruneSucceededAsync(retention, ct);

        private bool IsRevoked(WorkLease lease) =>
            _revoked is { } revoked && revoked.WorkUnitKey == lease.WorkUnitKey && revoked.FencingToken == lease.FencingToken;
    }

    private sealed class PausingConclusionStore(IConclusionStore inner, ControlledQueue queue) : IConclusionStore
    {
        private int _paused;
        private int _commits;
        private int _gated;
        private int _ended;
        private int _releasedByWorkerStop;
        private int _releasedByWatchdog;

        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> LeaseLost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Paused => Volatile.Read(ref _paused);

        /// <summary>Whether every commit that began has decided to hold or to let go, so <see cref="Paused"/> counts it.</summary>
        public bool GatesSettled => Volatile.Read(ref _gated) == Volatile.Read(ref _commits);

        public int Ended => Volatile.Read(ref _ended);

        public int ReleasedByWorkerStop => Volatile.Read(ref _releasedByWorkerStop);

        public int ReleasedByWatchdog => Volatile.Read(ref _releasedByWatchdog);

        public async Task CommitDerivationAsync(WorkLease lease, DerivationChanges changes, CancellationToken ct)
        {
            Interlocked.Increment(ref _commits);
            queue.Committing(lease);
            await inner.CommitDerivationAsync(lease, changes, ct).ConfigureAwait(false);
            // The drain's own measure (D40), not the queue's status: a dream delayed to a later time is pending, but not outstanding.
            var drained = await queue.Inner.CountOutstandingAsync(lease.Items[0].WorkspaceName!, CancellationToken.None).ConfigureAwait(false) == 0;
            if (drained)
            {
                Interlocked.Increment(ref _paused);
            }

            Interlocked.Increment(ref _gated);
            if (!drained)
            {
                return;
            }

            // The lease-loss observer, registered before anything the hold waits on: a token runs its callbacks synchronously,
            // last-registered first, so a wait that ends on this token has completed when this reads it. It is never
            // unregistered nor the wait cleared, since a wait ending in an earlier callback may resume this commit inline,
            // on the thread running the callbacks, through to its end before this callback runs.
            Task? hold = null;
            _ = ct.Register(() => ReportLeaseLost(Volatile.Read(ref hold)));
            var workerStopping = queue.WorkerStopping;
            using var watchdog = new CancellationTokenSource(Watchdog);
            using var release = CancellationTokenSource.CreateLinkedTokenSource(workerStopping, watchdog.Token);
            var wait = Task.Delay(Timeout.InfiniteTimeSpan, release.Token);
            Volatile.Write(ref hold, wait);
            // Only now can a renewal find the lease lost and cancel the commit's token.
            queue.Revoke(lease);
            Held.TrySetResult();
            await wait.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (workerStopping.IsCancellationRequested)
            {
                Interlocked.Increment(ref _releasedByWorkerStop);
            }
            else if (watchdog.IsCancellationRequested)
            {
                Interlocked.Increment(ref _releasedByWatchdog);
            }

            Interlocked.Increment(ref _ended);

            // The commit itself succeeded either way, so it returns normally and the Deriver goes on to publish its sample.
        }

        /// <summary>Reports a held commit's lease lost, with whether the hold's wait had already ended.</summary>
        private void ReportLeaseLost(Task? hold)
        {
            if (hold is not null)
            {
                LeaseLost.TrySetResult(hold.IsCompleted);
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

        public Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
            string workspaceName,
            string observerName,
            string observedName,
            IReadOnlyList<string> sourcePublicIds,
            int limit,
            CancellationToken ct) =>
            inner.ListDerivedFromAsync(workspaceName, observerName, observedName, sourcePublicIds, limit, ct);

        public Task<int> PurgeTombstonesAsync(TimeSpan retention, CancellationToken ct) => inner.PurgeTombstonesAsync(retention, ct);
    }
}
