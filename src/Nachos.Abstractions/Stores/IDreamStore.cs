using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;

namespace Nachos.Abstractions.Stores;

/// <summary>
/// Dream items and their fenced transitions (spec §10.4). A dream item is a work item of
/// <see cref="WorkTaskType.Dream"/> in the unit <see cref="Work.WorkUnitKeys.Dream"/>; it is always leased alone.
/// </summary>
public interface IDreamStore
{
    /// <summary>
    /// Enqueues the request, promotes the unit's unstarted item to it, or does nothing, by the dedupe rules (D5, D29), in
    /// one transaction behind the deletion write barrier. A request whose observer is a scope's does nothing: no dream
    /// runs over a scope, so <see cref="ListCandidatesAsync"/> lists none of its collections either, and
    /// <see cref="BeginAsync"/> and <see cref="CommitAsync"/> end an item of one as cancelled, writing no memory.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace or the named session does not exist.</exception>
    /// <exception cref="ConflictException">The workspace or the named session is being deleted.</exception>
    Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct);

    /// <summary>
    /// Collections of every workspace with at least <paramref name="minNewExplicit"/> new explicit conclusions, after the
    /// cursor <paramref name="after"/> (0 for the first page), at most <paramref name="limit"/>.
    /// </summary>
    Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct);

    /// <summary>
    /// Starts (or resumes) the leased dream: completes it when its resource is being deleted or, for an unstarted idle
    /// item, a gate of <paramref name="thresholds"/> fails; otherwise persists the snapshot on first start.
    /// </summary>
    /// <exception cref="LeaseLostException">The lease is no longer held, or its item is gone.</exception>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct);

    /// <summary>
    /// Applies one phase of the leased dream in one fenced transaction, completing the item when asked. Evidence is rechecked
    /// inside it: a tombstone whose replacement is no longer live, or is itself being deleted, or whose target's content has
    /// changed since it was staged, is skipped and counted as
    /// dropped, and a card one of whose source conclusions is no longer live is left unchanged; either adds
    /// <see cref="DreamPartialReason.InvalidReference"/>. A card refresh that covers a deletion and whose card write is refused
    /// for either reason is enqueued again, at most <see cref="DreamCommit.MaxCardConflictRequeues"/> times in a row. One that
    /// completes any other way removes the card's entries that still rest on a conclusion no longer live, and when there were
    /// any, enqueues one fresh refresh (<see cref="DreamCommitResult.CardCleared"/>).
    /// The first commit that changes a conclusion or the card also creates the item's one <see cref="DreamRunRecord"/>; every
    /// commit of the item marks the conclusions it created or deleted, the support cascade's included, with that run and
    /// records the card (<see cref="DreamCardHistory"/>). A commit that changes nothing creates no run.
    /// </summary>
    /// <remarks>
    /// A conclusion the commit deletes loses its embedding and, with a <see cref="DreamCommit.HistoryRetention"/>, stays
    /// restorable until that has passed, unless it derives, through any of its sources, from a conclusion that is purged or
    /// was deleted without being restorable. A card refresh that covers a deletion also removes the card copies of all the
    /// pair's runs.
    /// </remarks>
    /// <exception cref="LeaseLostException">The lease is no longer held, or its item is gone; nothing was written.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A created conclusion's level is not deductive, inductive or contradiction; nothing was written.
    /// </exception>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct);

    /// <summary>
    /// Completes the leased dream without running it, fenced; <see cref="DreamOutcome.Deleted"/> when its resource is being
    /// deleted. A card refresh that covers a deletion is settled as <see cref="SettleDeadLetteredDeletionRefreshAsync"/>
    /// describes, in the same transaction.
    /// </summary>
    /// <exception cref="LeaseLostException">The lease is no longer held, or its item is gone.</exception>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    Task<DreamCancelResult> CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct);

    /// <summary>
    /// The dream runs that changed something in the collection (<paramref name="observerName"/>,
    /// <paramref name="observedName"/>), by <see cref="DreamRunRecord.StartedAt"/>; none when there is no such collection.
    /// </summary>
    /// <exception cref="NotFoundException">The workspace does not exist.</exception>
    Task<Page<DreamRunRecord>> ListRunsAsync(
        string workspaceName, string observerName, string observedName, PageRequest page, CancellationToken ct);

    /// <summary>The workspace's dream run <paramref name="runId"/> with the conclusions it marked, or null.</summary>
    /// <exception cref="NotFoundException">The workspace does not exist.</exception>
    Task<DreamRunDetail?> GetRunAsync(string workspaceName, string runId, CancellationToken ct);

    /// <summary>
    /// The work items of dead-lettered card refreshes that covered a deletion and are not settled yet, oldest first, in
    /// workspaces not being deleted.
    /// </summary>
    Task<IReadOnlyList<long>> ListDeadLetteredDeletionRefreshesAsync(int limit, CancellationToken ct);

    /// <summary>
    /// Settles one item of <see cref="ListDeadLetteredDeletionRefreshesAsync"/>, once: removes the card's entries that rest on
    /// a conclusion no longer live, keeping the others and those without recorded sources; removes the card copies of the
    /// pair's runs; and enqueues one fresh refresh when entries were removed.
    /// </summary>
    /// <returns>What was removed, or null when nothing was (the item may also be settled or gone already).</returns>
    Task<DreamCardClearing?> SettleDeadLetteredDeletionRefreshAsync(long workItemId, CancellationToken ct);

    /// <summary>
    /// Deletes the runs that ended at least <paramref name="retention"/> ago (one that never completed counts from its start),
    /// in every workspace, and clears the marks that name them. A run whose item is still open, or that deleted a conclusion
    /// still kept as restorable, is left.
    /// </summary>
    /// <returns>How many runs were deleted.</returns>
    Task<int> PruneRunsAsync(TimeSpan retention, CancellationToken ct);
}
