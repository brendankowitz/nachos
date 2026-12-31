using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.InMemory.Storage;
using DreamPayload = Nachos.DataLayer.InMemory.Storage.WorkQueueState.DreamPayload;

namespace Nachos.DataLayer.InMemory.Stores;

/// <remarks>
/// Every fenced transition takes the workspace gate, then the queue gate (the order every other store uses), checks the
/// lease against the stored item, and only then changes state by steps that cannot fail, so the lease check, the writes
/// and the item's completion are one atomic step (spec §13.1). Caller input is copied before any lock.
/// </remarks>
internal sealed class InMemoryDreamStore(InMemoryState state) : IDreamStore
{
    /// <summary>Guards <see cref="_candidateIds"/>; always taken innermost.</summary>
    private readonly Lock _candidateGate = new();

    /// <summary>
    /// The stable candidate cursor of each collection, by (workspace order, observer, observed): the stand-in for the SQL
    /// <c>Collections.Id</c>, assigned on first sight in workspace and creation order, so it grows with creation.
    /// </summary>
    private readonly Dictionary<(long Workspace, string Observer, string Observed), long> _candidateIds = [];

    private long _lastCandidateId;

    public Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(request);
                var workspace = state.RequireWorkspace(request.WorkspaceName);
                lock (workspace.Gate)
                {
                    workspace.RequireNotDeleting();
                    if (request.SessionName is { } sessionName)
                    {
                        workspace.RequireWritableSession(sessionName);
                    }

                    workspace.RequirePeer(request.ObserverName);
                    workspace.RequirePeer(request.ObservedName);
                    lock (state.Queue.Gate)
                    {
                        return state.Queue.EnqueueDream(request, availableAt, state.Clock.GetUtcNow());
                    }
                }
            },
            ct);

    public Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentOutOfRangeException.ThrowIfNegative(minNewExplicit);
                ArgumentOutOfRangeException.ThrowIfNegative(after);
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
                var candidates = new List<(long Id, DreamCandidate Candidate)>();
                foreach (var workspace in state.AllWorkspaces().OrderBy(w => w.Order))
                {
                    lock (workspace.Gate)
                    {
                        if (workspace.IsDeleting)
                        {
                            continue;
                        }

                        lock (state.Queue.Gate)
                        {
                            foreach (var collection in workspace.Collections.Values.OrderBy(c => c.CreatedAt).ToList())
                            {
                                var id = CandidateId(workspace, collection);
                                if (id > after && collection.NewExplicitCount >= minNewExplicit
                                    && !ScopeRecord.IsObserverName(collection.ObserverName))
                                {
                                    candidates.Add((id, ToCandidate(collection)));
                                }
                            }
                        }
                    }
                }

                var page = candidates.OrderBy(c => c.Id).Take(limit + 1).ToList();
                return page.Count > limit
                    ? new DreamCandidatePage([.. page.Take(limit).Select(c => c.Candidate)], page[limit - 1].Id)
                    : new DreamCandidatePage([.. page.Select(c => c.Candidate)], NextAfter: null);
            },
            ct);

    public Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(thresholds);
                var workspace = RequireWorkspaceOf(lease);
                lock (workspace.Gate)
                {
                    lock (state.Queue.Gate)
                    {
                        var item = state.Queue.RequireDreamItem(lease);
                        var request = DreamPayload.RequestOf(workspace.Name, item.Payload);
                        var now = state.Clock.GetUtcNow();
                        if (IsUnderDeletion(workspace, item))
                        {
                            state.Queue.CompleteWithError(lease, DreamOutcomes.ResourceDeleted, now);
                            return new DreamBegin(request, Snapshot: null, DreamOutcome.Deleted);
                        }

                        if (ScopeRecord.IsObserverName(request.ObserverName))
                        {
                            state.Queue.CompleteWithError(lease, DreamOutcomes.CancelledScope, now);
                            return new DreamBegin(request, Snapshot: null, DreamOutcome.Cancelled);
                        }

                        var started = DreamPayload.IsStarted(item.Payload);
                        if (!started && request.Trigger == DreamTrigger.Idle && FailedGate(workspace, item, request, thresholds, now) is { } error)
                        {
                            state.Queue.CompleteWithError(lease, error, now);
                            return new DreamBegin(request, Snapshot: null, DreamOutcome.Cancelled);
                        }

                        var collection = workspace.GetOrAddCollection(request.ObserverName, request.ObservedName, now);
                        if (!started)
                        {
                            DreamPayload.MarkStarted(item.Payload, collection.NewExplicitCount, now);
                        }

                        var card = CardOf(workspace, request);
                        return new DreamBegin(
                            request,
                            new DreamSnapshot(
                                DreamPayload.SnapshotNewExplicit(item.Payload),
                                collection.LastDreamAt,
                                card,
                                DreamPayload.PhasesDone(item.Payload),
                                DreamPayload.PartialReasons(item.Payload))
                            {
                                CoversDeletion = DreamPayload.CoversDeletion(item.Payload),
                                CardEntriesLostEvidence = card is null
                                    ? []
                                    : CardProvenance.Lost(card.Entries, card.EntrySources, id => IsLiveIn(workspace, id, request)),
                            },
                            Ended: null);
                    }
                }
            },
            ct);

    public Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(request);
                ArgumentNullException.ThrowIfNull(commit);
                var owned = Own(commit);
                var workspace = RequireWorkspaceOf(lease);
                lock (workspace.Gate)
                {
                    lock (state.Queue.Gate)
                    {
                        var item = state.Queue.RequireDreamItem(lease);
                        var key = WorkUnitKeys.Dream(request.Type, request.WorkspaceName, request.ObserverName, request.ObservedName);
                        if (!string.Equals(key, item.WorkUnitKey, StringComparison.Ordinal))
                        {
                            throw new ArgumentException($"The request names '{key}', but the lease holds '{item.WorkUnitKey}'.", nameof(request));
                        }

                        var now = state.Clock.GetUtcNow();
                        if (IsUnderDeletion(workspace, item))
                        {
                            state.Queue.CompleteWithError(lease, DreamOutcomes.ResourceDeleted, now);
                            return new DreamCommitResult(false, 0, 0, 0, Discarded: true, Card: null, DreamOutcome.Deleted);
                        }

                        if (ScopeRecord.IsObserverName(DreamPayload.RequestOf(workspace.Name, item.Payload).ObserverName))
                        {
                            state.Queue.CompleteWithError(lease, DreamOutcomes.CancelledScope, now);
                            return new DreamCommitResult(false, 0, 0, 0, Discarded: true, Card: null, DreamOutcome.Cancelled);
                        }

                        return Apply(workspace, item, lease, request, owned, now);
                    }
                }
            },
            ct);

    public Task<DreamCancelResult> CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var error = reason switch
                {
                    DreamCancelReason.Disabled => DreamOutcomes.CancelledDisabled,
                    DreamCancelReason.ScopeCollection => DreamOutcomes.CancelledScope,
                    _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown cancel reason."),
                };
                var workspace = RequireWorkspaceOf(lease);
                lock (workspace.Gate)
                {
                    lock (state.Queue.Gate)
                    {
                        var item = state.Queue.RequireDreamItem(lease);
                        var now = state.Clock.GetUtcNow();
                        if (IsUnderDeletion(workspace, item))
                        {
                            state.Queue.CompleteWithError(lease, DreamOutcomes.ResourceDeleted, now);
                            return new DreamCancelResult(DreamOutcome.Deleted, CardCleared: false);
                        }

                        var cleared = DreamPayload.CoversDeletion(item.Payload)
                            && SettleCard(workspace, DreamPayload.RequestOf(workspace.Name, item.Payload), now) > 0;
                        state.Queue.CompleteWithError(lease, error, now);
                        return new DreamCancelResult(DreamOutcome.Cancelled, cleared);
                    }
                }
            },
            ct);

    public Task<Page<DreamRunRecord>> ListRunsAsync(
        string workspaceName, string observerName, string observedName, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(page);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var runs = workspace.DreamRuns.Values
                        .Where(run => string.Equals(run.Record.ObserverName, observerName, StringComparison.Ordinal)
                            && string.Equals(run.Record.ObservedName, observedName, StringComparison.Ordinal))
                        .OrderBy(run => run.Record.StartedAt)
                        .ThenBy(run => run.Order);
                    return Paging.ToPage(runs, page, run => run.Out());
                }
            },
            ct);

    public Task<DreamRunDetail?> GetRunAsync(string workspaceName, string runId, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(runId);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    if (workspace.DreamRuns.Values.FirstOrDefault(r => string.Equals(r.Record.Id, runId, StringComparison.Ordinal)) is not { } run)
                    {
                        return null;
                    }

                    var conclusions = workspace.Conclusions.Values.OrderBy(c => c.Order).ToList();
                    return new DreamRunDetail(
                        run.Out(),
                        [
                            .. conclusions.Where(c => c.DreamCreatedRunId == runId)
                                .Select(c => new DreamRunCreation(c.Record.PublicId, c.Record.ObserverName, c.Record.ObservedName)),
                        ],
                        [
                            .. conclusions.Where(c => c.DreamDeletion?.RunId == runId).Select(c => new DreamRunDeletion(
                                c.Record.PublicId,
                                c.Record.ObserverName,
                                c.Record.ObservedName,
                                c.DreamDeletion!.ReplacedById is { } id && workspace.Conclusions.ContainsKey(id) ? id : null,
                                c.DreamDeletion.Cause)),
                        ]);
                }
            },
            ct);

    public Task<IReadOnlyList<long>> ListDeadLetteredDeletionRefreshesAsync(int limit, CancellationToken ct) =>
        state.Run<IReadOnlyList<long>>(
            () =>
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
                List<(long Id, string Workspace)> items;
                lock (state.Queue.Gate)
                {
                    items = [.. state.Queue.DreamItems().Where(IsUnsettledDeadLetter).Select(item => (item.Id, item.WorkspaceName!))];
                }

                // Asked outside the queue's gate, because a workspace's gate comes first in the lock order.
                return [.. items.Where(item => IsActive(item.Workspace)).Select(item => item.Id).Take(limit)];

                bool IsActive(string name)
                {
                    if (state.FindWorkspace(name) is not { } workspace)
                    {
                        return false;
                    }

                    lock (workspace.Gate)
                    {
                        return !workspace.IsDeleting;
                    }
                }
            },
            ct);

    public Task<DreamCardClearing?> SettleDeadLetteredDeletionRefreshAsync(long workItemId, CancellationToken ct) =>
        state.Run(
            () =>
            {
                string? workspaceName;
                lock (state.Queue.Gate)
                {
                    workspaceName = state.Queue.DreamItems().FirstOrDefault(item => item.Id == workItemId)?.WorkspaceName;
                }

                if (workspaceName is null || state.FindWorkspace(workspaceName) is not { } workspace)
                {
                    return null;
                }

                lock (workspace.Gate)
                {
                    lock (state.Queue.Gate)
                    {
                        // Read again: the workspace's gate comes first in the lock order, and the item may have gone meanwhile.
                        if (workspace.IsDeleting
                            || state.Queue.DreamItems().FirstOrDefault(i => i.Id == workItemId) is not { } item
                            || !IsUnsettledDeadLetter(item))
                        {
                            return null;
                        }

                        var request = DreamPayload.RequestOf(workspace.Name, item.Payload);
                        var dropped = SettleCard(workspace, request, state.Clock.GetUtcNow());
                        DreamPayload.MarkSettled(item.Payload);
                        return dropped == 0
                            ? null
                            : new DreamCardClearing(item.Id, workspace.Name, request.ObserverName, request.ObservedName, dropped);
                    }
                }
            },
            ct);

    public Task<int> PruneRunsAsync(TimeSpan retention, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
                var now = state.Clock.GetUtcNow();
                var pruned = 0;
                foreach (var workspace in state.AllWorkspaces())
                {
                    lock (workspace.Gate)
                    {
                        lock (state.Queue.Gate)
                        {
                            pruned += PruneRuns(workspace, run => now - (run.CompletedAt ?? run.StartedAt) >= retention);
                        }
                    }
                }

                return pruned;
            },
            ct);

    private int PruneRuns(WorkspaceEntry workspace, Func<DreamRunRecord, bool> isOld)
    {
        var open = state.Queue.DreamItems().Where(item => item.IsOpen).Select(item => item.Id).ToHashSet();
        var restorable = workspace.Conclusions.Values.Where(c => c.RestorableUntil is not null).Select(c => c.DreamDeletion?.RunId).ToHashSet();
        var pruned = workspace.DreamRuns
            .Where(pair => isOld(pair.Value.Record) && !open.Contains(pair.Key) && !restorable.Contains(pair.Value.Record.Id))
            .ToDictionary(pair => pair.Value.Record.Id, pair => pair.Key, StringComparer.Ordinal);
        bool IsPruned(string? runId) => runId is not null && pruned.ContainsKey(runId);
        foreach (var (id, conclusion) in workspace.Conclusions
                     .Where(c => IsPruned(c.Value.DreamCreatedRunId) || IsPruned(c.Value.DreamDeletion?.RunId)).ToList())
        {
            workspace.Conclusions[id] = conclusion with
            {
                DreamCreatedRunId = IsPruned(conclusion.DreamCreatedRunId) ? null : conclusion.DreamCreatedRunId,
                DreamDeletion = IsPruned(conclusion.DreamDeletion?.RunId) ? null : conclusion.DreamDeletion,
            };
        }

        foreach (var item in pruned.Values)
        {
            workspace.DreamRuns.Remove(item);
        }

        return pruned.Count;
    }

    private static bool IsUnsettledDeadLetter(QueuedItem item) =>
        item.Status == WorkItemStatus.DeadLettered && DreamPayload.CoversDeletion(item.Payload) && !DreamPayload.IsSettled(item.Payload);

    /// <summary>
    /// The phase's writes (D7, D22, D27), in the SQL provider's order: the collection, the tombstones and their cascade, the
    /// created conclusions re-resolved against what is live now, the card, then the item's progress and completion.
    /// </summary>
    private DreamCommitResult Apply(
        WorkspaceEntry workspace, QueuedItem item, WorkLease lease, DreamRequest request, OwnedCommit commit, DateTimeOffset now)
    {
        var (observer, observed) = (request.ObserverName, request.ObservedName);
        var card = workspace.PeerCards.GetValueOrDefault((observer, observed));
        var collection = workspace.GetOrAddCollection(observer, observed, now);
        if (commit.Complete && request.Type == DreamType.Omni)
        {
            workspace.Collections[(observer, observed)] = collection with
            {
                NewExplicitCount = Math.Max(0, collection.NewExplicitCount - DreamPayload.SnapshotNewExplicit(item.Payload)),
                LastDreamAt = now,
            };
        }

        bool IsLiveHere(string id) =>
            workspace.Conclusions.GetValueOrDefault(id) is { IsLive: true } stored && stored.InCollection(observer, observed);

        // Evidence is rechecked before anything is tombstoned: a deletion whose replacement is gone, or is itself being
        // deleted, is skipped, so the target and its replacement are never both lost.
        var dropped = 0;
        var applied = new List<DreamTombstone>();
        var targets = commit.Tombstones.Select(t => t.ConclusionId).ToHashSet(StringComparer.Ordinal);
        foreach (var tombstone in commit.Tombstones)
        {
            var (id, replacedBy, expected) = tombstone;
            if (workspace.Conclusions.GetValueOrDefault(id) is not { } stored || !stored.InCollection(observer, observed))
            {
                dropped++;
            }
            else if (!stored.IsLive)
            {
                continue;
            }
            // A target whose text changed since the deletion was staged says something the dream never judged.
            else if (targets.Contains(replacedBy) || !IsLiveHere(replacedBy)
                || !string.Equals(stored.Record.Content, expected, StringComparison.Ordinal))
            {
                dropped++;
            }
            else
            {
                applied.Add(tombstone);
            }
        }

        // One record per work item, created by the first change of any of its commits.
        string RunId() => RunOf(workspace, item).Record.Id;

        var tombstoned = 0;
        if (applied.Count > 0)
        {
            var runId = RunId();
            foreach (var target in applied)
            {
                workspace.Conclusions[target.ConclusionId] = workspace.Conclusions[target.ConclusionId] with
                {
                    DeletedAt = now,
                    DreamDeletion = new DreamDeletionMark(runId, target.ReplacedById, target.Reason),
                };
            }

            string[] gone =
            [
                .. applied.Select(t => t.ConclusionId),
                .. ConclusionSupportCascade.Run(workspace, applied.Select(t => t.ConclusionId), now, runId),
            ];
            DreamHistory.Keep(workspace, gone, commit.RestorableUntil(now), now);
            tombstoned = gone.Length;
        }

        // A superseded source is not a lost one: the card's ids follow the replacement.
        var superseded = applied.ToDictionary(t => t.ConclusionId, t => t.ReplacedById, StringComparer.Ordinal);

        var created = 0;

        // Twins are compared over sources that still exist: a purged source no longer counts, as on SQL, whose link rows
        // to a purged source drop out of the comparison.
        var existing = workspace.Conclusions.Values
            .Where(c => c.IsLive && c.InCollection(observer, observed))
            .Select(c => DedupeKey(c.Record.Content, c.Record.Level, c.Record.SourceIds.Where(workspace.Conclusions.ContainsKey)))
            .ToHashSet();
        foreach (var row in commit.Created)
        {
            if (!IsSupported(workspace, row, observer, observed))
            {
                dropped++;
                continue;
            }

            if (!existing.Add(DedupeKey(row.Source.Content, row.Source.Level, row.SourceIds)))
            {
                continue;
            }

            var record = new ConclusionRecord(
                NewPublicId(workspace),
                workspace.Name,
                observer,
                observed,
                SessionName: null,
                row.Source.Level,
                row.Source.Content,
                TimesDerived: 1,
                row.SourceIds,
                row.Metadata,
                now);
            var embeddingState = row.Embedding is null ? EmbeddingState.Pending : EmbeddingState.Synced;
            workspace.Conclusions.Add(record.PublicId, new StoredConclusion(record, row.Embedding, embeddingState, null, state.NextOrder())
            {
                DreamCreatedRunId = RunId(),
            });
            created++;
        }

        var reasons = DreamPayload.PartialReasons(item.Payload).Concat(commit.PartialReasons).ToList();
        var cardConflict = false;
        var cardChanged = false;
        // The card is written whole or not at all: an entry's source that is gone by now would stay on the card.
        var cardSourceGone = commit.CardEntries is not null && !commit.CardSourceIds.All(IsLiveHere);
        if (commit.CardEntries is { } entries && !cardSourceGone)
        {
            if (card?.UpdatedAt == commit.ExpectedCardUpdatedAt)
            {
                cardChanged = true;
                var replaces = request.Type == DreamType.CardRefresh && DreamPayload.CoversDeletion(item.Payload);
                workspace.PeerCards[(observer, observed)] = InMemoryPeerCardStore.Out(
                    new PeerCardRecord(
                        workspace.Name,
                        observer,
                        observed,
                        entries,
                        PeerCardRecord.NextUpdatedAt(now, card?.UpdatedAt),
                        PeerCardAuthor.Dream)
                    {
                        EntrySources = CardProvenance.Merge(
                            card?.Entries ?? [],
                            CardProvenance.Supersede(card?.EntrySources ?? CardProvenance.None, superseded),
                            entries,
                            commit.CardEntrySources,
                            ids => replaces && !ids.All(IsLiveHere)),
                    });
            }
            else
            {
                cardConflict = true;
                reasons.Add(DreamPartialReason.CardConflict);
            }
        }

        // The card this commit did not write (or wrote, where this changes nothing) follows the replacements too.
        if (workspace.PeerCards.GetValueOrDefault((observer, observed)) is { } stale
            && stale.EntrySources.Values.Any(ids => ids.Any(superseded.ContainsKey)))
        {
            cardChanged = true;
            workspace.PeerCards[(observer, observed)] =
                stale with { EntrySources = CardProvenance.Supersede(stale.EntrySources, superseded) };
        }

        if (dropped > 0 || cardSourceGone)
        {
            reasons.Add(DreamPartialReason.InvalidReference);
        }

        var covers = request.Type == DreamType.CardRefresh && DreamPayload.CoversDeletion(item.Payload);
        var requeues = DreamPayload.ConflictRequeues(item.Payload);
        var cleared = false;
        if (commit.Complete && covers)
        {
            // Refused its card write, the refresh gets another try. Ending any other way, it must leave no entry resting on
            // deleted evidence.
            if ((cardConflict || cardSourceGone) && requeues < DreamCommit.MaxCardConflictRequeues)
            {
                EnqueueDeletionRefresh(request, requeues + 1, now);
            }
            else if (DropLostEntries(workspace, request, now) > 0)
            {
                cleared = true;
                reasons.Add(DreamPartialReason.CardCleared);
            }
        }

        if (cardChanged || cleared)
        {
            RecordCard(workspace, item, card, workspace.PeerCards[(observer, observed)], keepsNoText: covers || commit.RestorableUntil(now) is null);
        }

        if (covers)
        {
            // An entry without recorded sources may have put the deleted text into a copy taken since the deletion.
            DreamHistory.ForgetCards(workspace, new HashSet<(string, string)> { (observer, observed) });
        }

        DreamPayload.RecordProgress(item.Payload, commit.Phase, reasons);

        DreamOutcome? terminal = null;
        if (commit.Complete)
        {
            var persisted = DreamPayload.PartialReasons(item.Payload);
            state.Queue.CompleteWithError(lease, DreamOutcomes.PartialError(persisted), now);
            terminal = persisted.Count == 0 ? DreamOutcome.Succeeded : DreamOutcome.PartiallySucceeded;
            if (workspace.DreamRuns.TryGetValue(item.Id, out var run))
            {
                workspace.DreamRuns[item.Id] = run with { Record = run.Record with { CompletedAt = now, Outcome = terminal } };
            }
        }

        return new DreamCommitResult(cardConflict, created, tombstoned, dropped, Discarded: false, CardOf(workspace, request), terminal)
        {
            Applied = [.. applied.Select(t => new DreamAppliedTombstone(t.ConclusionId, t.ReplacedById))],
            CardCleared = cleared,
        };
    }

    /// <summary>The item's dream run, created on first use.</summary>
    private StoredDreamRun RunOf(WorkspaceEntry workspace, QueuedItem item)
    {
        if (!workspace.DreamRuns.TryGetValue(item.Id, out var run))
        {
            var request = DreamPayload.RequestOf(workspace.Name, item.Payload);
            run = new StoredDreamRun(
                new DreamRunRecord(
                    PublicId.New(),
                    workspace.Name,
                    request.ObserverName,
                    request.ObservedName,
                    request.Type,
                    request.Trigger,
                    DreamPayload.StartedAt(item.Payload),
                    CompletedAt: null,
                    Outcome: null,
                    DreamCardHistory.Unchanged),
                state.NextOrder());
            workspace.DreamRuns.Add(item.Id, run);
        }

        return run;
    }

    /// <summary>Records on the item's run that this commit changed the card.</summary>
    private void RecordCard(WorkspaceEntry workspace, QueuedItem item, PeerCardRecord? before, PeerCardRecord after, bool keepsNoText)
    {
        var run = RunOf(workspace, item);
        var history = run.Record.Card.Record(
            before,
            after,
            keepsNoText,
            id => workspace.Conclusions.GetValueOrDefault(id) is { } source
                && source.InCollection(run.Record.ObserverName, run.Record.ObservedName)
                && (source.IsLive || (source.DreamDeletion?.RunId == run.Record.Id && source.RestorableUntil is not null)));
        workspace.DreamRuns[item.Id] = run with { Record = run.Record with { Card = history } };
    }

    /// <summary>
    /// Cleans up after a refresh that covered a deletion and never ran to its end: <see cref="DropLostEntries"/>, and the
    /// pair's runs lose their card copies. Returns how many entries were removed.
    /// </summary>
    private int SettleCard(WorkspaceEntry workspace, DreamRequest request, DateTimeOffset now)
    {
        var dropped = DropLostEntries(workspace, request, now);
        DreamHistory.ForgetCards(workspace, new HashSet<(string, string)> { (request.ObserverName, request.ObservedName) });
        return dropped;
    }

    /// <summary>
    /// Removes the card's entries that rest on a conclusion no longer live, keeps the others, and when there were any queues
    /// one fresh refresh. With none lost nothing is queued, so this cannot repeat by itself.
    /// </summary>
    private int DropLostEntries(WorkspaceEntry workspace, DreamRequest request, DateTimeOffset now)
    {
        var pair = (request.ObserverName, request.ObservedName);
        if (workspace.PeerCards.GetValueOrDefault(pair) is not { } card)
        {
            return 0;
        }

        var lost = CardProvenance.Lost(card.Entries, card.EntrySources, id => IsLiveIn(workspace, id, request));
        if (lost.Count == 0)
        {
            return 0;
        }

        string[] kept = [.. card.Entries.Except(lost, StringComparer.Ordinal)];
        workspace.PeerCards[pair] = card with
        {
            Entries = kept,
            UpdatedAt = PeerCardRecord.NextUpdatedAt(now, card.UpdatedAt),
            UpdatedBy = PeerCardAuthor.Dream,
            EntrySources = CardProvenance.Retain(card.Entries, card.EntrySources, kept),
        };
        EnqueueDeletionRefresh(request, conflictRequeues: 0, now);
        return lost.Count;
    }

    private void EnqueueDeletionRefresh(DreamRequest request, int conflictRequeues, DateTimeOffset now) =>
        state.Queue.EnqueueDream(
            new DreamRequest(
                request.WorkspaceName, DreamType.CardRefresh, request.ObserverName, request.ObservedName,
                Rebuild: false, SessionName: null, DreamTrigger.Deletion),
            now + DreamDefaults.DeletionRefreshDelay,
            now,
            conflictRequeues);

    /// <summary>
    /// True when a created conclusion still has the support it claims: it belongs to the dream's collection and every source
    /// is a live conclusion of that collection, at least two for an inductive one and one otherwise (D27).
    /// </summary>
    private static bool IsSupported(WorkspaceEntry workspace, OwnedConclusion row, string observer, string observed) =>
        string.Equals(row.Source.ObserverName, observer, StringComparison.Ordinal)
        && string.Equals(row.Source.ObservedName, observed, StringComparison.Ordinal)
        && row.SourceIds.Length >= (row.Source.Level == ConclusionLevel.Inductive ? 2 : 1)
        && row.SourceIds.All(id => workspace.Conclusions.GetValueOrDefault(id) is { IsLive: true } source && source.InCollection(observer, observed));

    /// <summary>
    /// The gate an unstarted idle item fails now (D21, D34), or null: the activity gate (activity since the item was enqueued,
    /// within the idle window, or a pending derivation) outranks the count and interval gates.
    /// </summary>
    private string? FailedGate(
        WorkspaceEntry workspace, QueuedItem item, DreamRequest request, DreamGateThresholds thresholds, DateTimeOffset now)
    {
        var collection = workspace.Collections.GetValueOrDefault((request.ObserverName, request.ObservedName));
        if (collection?.LastActivityAt is { } activity
            && (now - activity < thresholds.Idle || activity > DreamPayload.EnqueuedAt(item.Payload)))
        {
            return DreamOutcomes.CancelledNewActivity;
        }

        if (state.Queue.HasPendingDerivation(workspace.Name, request.ObserverName, request.ObservedName))
        {
            return DreamOutcomes.CancelledNewActivity;
        }

        var lastAttempt = Latest(collection?.LastDreamAt, LastFailedOmniAt(workspace.Name, request.ObserverName, request.ObservedName));
        return (collection?.NewExplicitCount ?? 0) < thresholds.MinNewExplicit || (lastAttempt is { } last && now - last < thresholds.MinInterval)
            ? DreamOutcomes.CancelledNotDue
            : null;
    }

    private DateTimeOffset? LastFailedOmniAt(string workspaceName, string observerName, string observedName) =>
        state.Queue.LastDeadLetteredAt(WorkUnitKeys.Dream(DreamType.Omni, workspaceName, observerName, observedName));

    private DreamCandidate ToCandidate(CollectionRecord collection) => new(
        collection.WorkspaceName,
        collection.ObserverName,
        collection.ObservedName,
        collection.NewExplicitCount,
        collection.LastActivityAt,
        collection.LastDreamAt,
        LastFailedOmniAt(collection.WorkspaceName, collection.ObserverName, collection.ObservedName),
        state.Queue.HasPendingDerivation(collection.WorkspaceName, collection.ObserverName, collection.ObservedName));

    private long CandidateId(WorkspaceEntry workspace, CollectionRecord collection)
    {
        lock (_candidateGate)
        {
            var key = (workspace.Order, collection.ObserverName, collection.ObservedName);
            if (!_candidateIds.TryGetValue(key, out var id))
            {
                id = ++_lastCandidateId;
                _candidateIds.Add(key, id);
            }

            return id;
        }
    }

    /// <exception cref="ArgumentException">The lease does not hold exactly one dream item.</exception>
    /// <exception cref="LeaseLostException">The workspace is gone, and with it the lease's item.</exception>
    private WorkspaceEntry RequireWorkspaceOf(WorkLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.Items is not [{ TaskType: WorkTaskType.Dream, WorkspaceName: { } workspaceName }])
        {
            throw new ArgumentException($"The lease on '{lease.WorkUnitKey}' does not hold exactly one dream item.", nameof(lease));
        }

        return state.FindWorkspace(workspaceName) ?? throw new LeaseLostException(lease.WorkUnitKey);
    }

    /// <summary>True when the dream runs under a resource being deleted: its workspace or its scoped session (D30).</summary>
    private static bool IsUnderDeletion(WorkspaceEntry workspace, QueuedItem item) =>
        workspace.IsDeleting
        || (item.SessionName is { } name && workspace.Sessions.GetValueOrDefault(name) is not { IsDeleting: false });

    private static bool IsLiveIn(WorkspaceEntry workspace, string id, DreamRequest request) =>
        workspace.Conclusions.GetValueOrDefault(id) is { IsLive: true } stored
        && stored.InCollection(request.ObserverName, request.ObservedName);

    private static PeerCardRecord? CardOf(WorkspaceEntry workspace, DreamRequest request) =>
        workspace.PeerCards.TryGetValue((request.ObserverName, request.ObservedName), out var card)
            ? InMemoryPeerCardStore.Out(card)
            : null;

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    private static (string Content, ConclusionLevel Level, string Sources) DedupeKey(
        string content, ConclusionLevel level, IEnumerable<string> sourceIds) =>
        (content, level, string.Join('\n', sourceIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

    /// <summary>Store-owned, validated copies of the commit's input; no lock is held.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A created conclusion's level, or a partial reason, is not one a dream commits.</exception>
    private static OwnedCommit Own(DreamCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit.Created);
        ArgumentNullException.ThrowIfNull(commit.Tombstones);
        ArgumentNullException.ThrowIfNull(commit.PartialReasons);
        if (commit.Created.FirstOrDefault(c => c.Level is not (ConclusionLevel.Deductive or ConclusionLevel.Inductive or ConclusionLevel.Contradiction)) is { } misplaced)
        {
            throw new ArgumentOutOfRangeException(nameof(commit), misplaced.Level, "A dream creates only deductive, inductive or contradiction conclusions.");
        }

        // Progress is recorded after the commit's writes, which this provider cannot roll back: reject an undefined reason first.
        foreach (var reason in commit.PartialReasons)
        {
            _ = DreamOutcomes.ReasonName(reason);
        }

        return new OwnedCommit(
            [
                .. commit.Created.Select(c => new OwnedConclusion(
                    c,
                    JsonCopy.Own(c.InternalMetadata, "internal_metadata"),
                    VectorMath.OwnOptional(c.Embedding, nameof(commit)),
                    [.. c.SourceIds.Distinct(StringComparer.Ordinal)])),
            ],
            [.. commit.Tombstones.DistinctBy(t => t.ConclusionId, StringComparer.Ordinal)],
            commit.CardEntries is null ? null : [.. commit.CardEntries],
            commit.ExpectedCardUpdatedAt,
            commit.Phase,
            [.. commit.PartialReasons],
            commit.Complete,
            [.. commit.CardSourceIds.Distinct(StringComparer.Ordinal)],
            commit.CardEntrySources.ToDictionary(
                pair => pair.Key, pair => (IReadOnlyList<string>)[.. pair.Value], StringComparer.Ordinal),
            commit.RestorableUntil);
    }

    /// <summary>A public id unused in the workspace, so the insert cannot fail on a (astronomically unlikely) collision.</summary>
    private static string NewPublicId(WorkspaceEntry workspace)
    {
        string id;
        do
        {
            id = PublicId.New();
        }
        while (workspace.Conclusions.ContainsKey(id));

        return id;
    }

    private sealed record OwnedConclusion(NewConclusion Source, JsonObject Metadata, float[]? Embedding, string[] SourceIds);

    private sealed record OwnedCommit(
        IReadOnlyList<OwnedConclusion> Created,
        IReadOnlyList<DreamTombstone> Tombstones,
        string[]? CardEntries,
        DateTimeOffset? ExpectedCardUpdatedAt,
        DreamPhase? Phase,
        IReadOnlyList<DreamPartialReason> PartialReasons,
        bool Complete,
        string[] CardSourceIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>> CardEntrySources,
        Func<DateTimeOffset, DateTimeOffset?> RestorableUntil);
}
