using Microsoft.Extensions.Options;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Configuration;
using Nachos.Core.Worker;

namespace Nachos.Core.Scopes;

/// <summary>
/// Drives a scope's backfill or removal (spec §11.8): one store step per batch, the lease renewed between them. A step that
/// must wait releases the work, spending no attempt, to be claimed again later.
/// </summary>
public abstract class ScopeWorkHandler : IWorkHandler
{
    private const int BatchSize = 500;

    private static readonly TimeSpan WaitDelay = TimeSpan.FromSeconds(30);

    private readonly IMemoryStore _store;
    private readonly TimeSpan _leaseDuration;

    private protected ScopeWorkHandler(IMemoryStore store, IOptions<NachosOptions> options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _leaseDuration = options.Value.Deriver.LeaseDuration;
    }

    public abstract WorkTaskType TaskType { get; }

    public WorkBatchPolicy BatchPolicy => WorkBatchPolicy.Immediate;

    public async Task HandleAsync(WorkLease lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ScopeStep step;
        while ((step = await StepAsync(_store.Scopes, lease, BatchSize, cancellationToken).ConfigureAwait(false)) == ScopeStep.More)
        {
            await _store.WorkQueue.RenewAsync(lease, _leaseDuration, cancellationToken).ConfigureAwait(false);
        }

        if (step == ScopeStep.Waiting)
        {
            await _store.WorkQueue.ReleaseAsync(lease, WaitDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private protected abstract Task<ScopeStep> StepAsync(IScopeStore scopes, WorkLease lease, int batchSize, CancellationToken ct);
}

/// <summary>Copies a joining session's memory into its scope.</summary>
public sealed class ScopeBackfillHandler(IMemoryStore store, IOptions<NachosOptions> options) : ScopeWorkHandler(store, options)
{
    public override WorkTaskType TaskType => WorkTaskType.ScopeBackfill;

    private protected override Task<ScopeStep> StepAsync(IScopeStore scopes, WorkLease lease, int batchSize, CancellationToken ct) =>
        scopes.BackfillAsync(lease, batchSize, ct);
}

/// <summary>Removes from a scope what it took from a session that left.</summary>
public sealed class ScopeRemovalHandler(IMemoryStore store, IOptions<NachosOptions> options) : ScopeWorkHandler(store, options)
{
    public override WorkTaskType TaskType => WorkTaskType.ScopeRemoval;

    private protected override Task<ScopeStep> StepAsync(IScopeStore scopes, WorkLease lease, int batchSize, CancellationToken ct) =>
        scopes.PurgeRemovedAsync(lease, batchSize, ct);
}
