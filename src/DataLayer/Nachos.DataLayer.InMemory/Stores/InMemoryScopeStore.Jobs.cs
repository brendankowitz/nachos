using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory.Stores;

internal sealed partial class InMemoryScopeStore
{
    public Task<ScopeStep> BackfillAsync(WorkLease lease, int batchSize, CancellationToken ct) =>
        StepAsync(lease, batchSize, removes: false, ct);

    public Task<ScopeStep> PurgeRemovedAsync(WorkLease lease, int batchSize, CancellationToken ct) =>
        StepAsync(lease, batchSize, removes: true, ct);

    private Task<ScopeStep> StepAsync(WorkLease lease, int batchSize, bool removes, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(lease);
                ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
                var payload = lease.Items[0].Payload;
                var scopeName = payload[ScopePayload.ScopeKey]!.GetValue<string>();
                var sessionName = payload[ScopePayload.SessionKey]!.GetValue<string>();
                var generation = lease.Items.Max(item => item.Payload[ScopePayload.GenerationKey]!.GetValue<int>());
                var workspace = state.FindWorkspace(lease.Items[0].WorkspaceName!) ?? throw new LeaseLostException(lease.WorkUnitKey);
                lock (workspace.Gate)
                {
                    lock (state.Queue.Gate)
                    {
                        state.Queue.RequireHeld(lease);
                        var now = state.Clock.GetUtcNow();
                        if (workspace.IsDeleting || workspace.Sessions.GetValueOrDefault(sessionName) is not { IsDeleting: false } session)
                        {
                            state.Queue.Complete(lease, now, InMemoryConclusionStore.ResourceDeleted);
                            return ScopeStep.Done;
                        }

                        var scope = workspace.Scopes.GetValueOrDefault(scopeName);
                        var member = scope?.Members.GetValueOrDefault(sessionName);
                        if (scope is null || member is null || member.Generation != generation
                            || (member.RemovedAt is not null) != removes || member.Backfill == ScopeBackfillState.Completed)
                        {
                            scope?.Settle(workspace);
                            state.Queue.Complete(lease, now);
                            return ScopeStep.Done;
                        }

                        if (!removes && IsAwaitingDerivation(workspace.Name, session, member.JoinSeq))
                        {
                            return ScopeStep.Waiting;
                        }

                        var observer = ScopeRecord.ObserverName(scopeName);
                        var (more, updated) = removes
                            ? Purge(workspace, observer, sessionName, batchSize, member, now)
                            : Copy(workspace, observer, sessionName, batchSize, member, now);
                        scope.Members[sessionName] = more
                            ? updated
                            : updated with { Backfill = ScopeBackfillState.Completed, BackfillUpdatedAt = now };
                        if (more)
                        {
                            return ScopeStep.More;
                        }

                        scope.Settle(workspace);
                        state.Queue.Complete(lease, now);
                        return ScopeStep.Done;
                    }
                }
            },
            ct);

    private bool IsAwaitingDerivation(string workspaceName, SessionEntry session, long joinSeq) =>
        state.Queue.ItemsOf(workspaceName).Any(item => item.TaskType == WorkTaskType.Representation
            && item.Status is WorkItemStatus.Pending or WorkItemStatus.Failed
            && item.SessionName == session.Record.Name
            && item.MessageId is { } id
            && session.FindMessage(id) is { } message
            && message.Seq < joinSeq);

    private bool IsDeadLettered(string workspaceName, string scopeName, string sessionName, int generation)
    {
        lock (state.Queue.Gate)
        {
            var key = WorkUnitKeys.ScopeBackfill(workspaceName, scopeName, sessionName);
            return state.Queue.ItemsOf(workspaceName).Any(item => item.Status == WorkItemStatus.DeadLettered
                && item.WorkUnitKey == key
                && item.Payload[ScopePayload.GenerationKey]!.GetValue<int>() == generation);
        }
    }

    // The next batch after the cursor, which is the creation order of the last conclusion looked at.
    private (bool More, ScopeMembership Member) Copy(
        WorkspaceEntry workspace, string observer, string sessionName, int batchSize, ScopeMembership member, DateTimeOffset now)
    {
        var batch = workspace.Conclusions.Values
            .Where(c => c.IsLive
                && c.Order > member.BackfillCursor
                && c.Record.SessionName == sessionName
                && c.Record.Level == ConclusionLevel.Explicit
                && c.Record.ObserverName == c.Record.ObservedName
                && workspace.Peers[c.Record.ObserverName].Record.IsInternal == false)
            .OrderBy(c => c.Order)
            .Take(batchSize)
            .ToList();
        // What the scope already holds of the session, read once for the batch; each copy joins it, so equal contents are
        // copied once.
        var held = workspace.Conclusions.Values
            .Where(c => c.IsLive
                && c.Record.ObserverName == observer
                && c.Record.SessionName == sessionName
                && c.Record.Level == ConclusionLevel.Explicit)
            .Select(c => (c.Record.ObservedName, c.Record.Content))
            .ToHashSet();
        var copied = 0;
        foreach (var source in batch)
        {
            if (!held.Add((source.Record.ObservedName, source.Record.Content)))
            {
                continue;
            }

            var key = (observer, source.Record.ObservedName);
            var collection = workspace.GetOrAddCollection(observer, source.Record.ObservedName, now);
            workspace.Collections[key] = collection with { NewExplicitCount = collection.NewExplicitCount + 1, LastActivityAt = now };
            var record = source.Record with
            {
                PublicId = InMemoryConclusionStore.NewPublicId(workspace),
                ObserverName = observer,
                TimesDerived = 1,
                SourceIds = [],
                InternalMetadata = (JsonObject)source.Record.InternalMetadata.DeepClone(),
            };
            workspace.Conclusions.Add(
                record.PublicId, new StoredConclusion(record, source.Embedding, source.State, DeletedAt: null, state.NextOrder()));
            copied++;
        }

        return (batch.Count == batchSize, member with
        {
            BackfillCursor = batch.Count > 0 ? batch[^1].Order : member.BackfillCursor,
            DocsCopied = member.DocsCopied + copied,
            BackfillUpdatedAt = now,
        });
    }

    private (bool More, ScopeMembership Member) Purge(
        WorkspaceEntry workspace, string observer, string sessionName, int batchSize, ScopeMembership member, DateTimeOffset now)
    {
        var batch = workspace.Conclusions.Values
            .Where(c => c.IsLive && c.Record.ObserverName == observer && c.Record.SessionName == sessionName)
            .OrderBy(c => c.Order)
            .Take(batchSize)
            .ToList();
        var twins = batch.SelectMany(c => DreamHistory.Twins(workspace, c)).ToHashSet(StringComparer.Ordinal);
        foreach (var conclusion in batch)
        {
            workspace.Conclusions[conclusion.Record.PublicId] = conclusion with { DeletedAt = now };
        }

        InMemoryConclusionStore.CascadeAndRefresh(
            state,
            workspace,
            [.. batch.Select(c => c.Record.PublicId)],
            twins,
            batch.Select(c => (c.Record.ObserverName, c.Record.ObservedName)),
            now);
        return (batch.Count == batchSize, member);
    }
}
