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
    /// one transaction behind the deletion write barrier.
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
    /// for either reason is enqueued again, at most <see cref="DreamCommit.MaxCardConflictRequeues"/> times in a row.
    /// The first commit that changes a conclusion or the card also creates the item's one <see cref="DreamRunRecord"/>; every
    /// commit of the item marks the conclusions it created or deleted, the support cascade's included, with that run and
    /// records the card (<see cref="DreamCardHistory"/>). A commit that changes nothing creates no run.
    /// </summary>
    /// <exception cref="LeaseLostException">The lease is no longer held, or its item is gone; nothing was written.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A created conclusion's level is not deductive, inductive or contradiction; nothing was written.
    /// </exception>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct);

    /// <summary>Completes the leased dream without effect, fenced; <see cref="DreamOutcome.Deleted"/> when its resource is being deleted.</summary>
    /// <exception cref="LeaseLostException">The lease is no longer held, or its item is gone.</exception>
    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    Task<DreamOutcome> CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct);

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
}
