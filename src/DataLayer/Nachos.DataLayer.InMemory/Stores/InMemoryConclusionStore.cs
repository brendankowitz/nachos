using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory.Stores;

/// <remarks>
/// Writes follow the append's discipline: caller input (JSON, vectors) is copied and validated before any lock, every
/// reference is checked under the workspace gate before the first change, and only then is state changed by steps that
/// cannot fail, so an exception leaves nothing behind. <see cref="CommitDerivationAsync"/> also holds the queue gate,
/// which makes the lease check, the writes and the completion one atomic step.
/// </remarks>
internal sealed class InMemoryConclusionStore(InMemoryState state) : IConclusionStore
{
    /// <summary>The completion reason of a worker commit discarded under a resource being deleted (spec §13.1).</summary>
    public const string ResourceDeleted = "resource_deleted";

    public Task<CollectionRecord?> GetCollectionAsync(
        string workspaceName, string observerName, string observedName, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    return workspace.Collections.GetValueOrDefault((observerName, observedName));
                }
            },
            ct);

    public Task<ConclusionRecord?> FindExactAsync(
        string workspaceName,
        string observerName,
        string observedName,
        ConclusionLevel level,
        string content,
        string? restrictToSession,
        CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var match = workspace.Conclusions.Values
                        .Where(c => c.IsLive
                            && c.InCollection(observerName, observedName)
                            && c.InSession(restrictToSession)
                            && c.Record.Level == level
                            && string.Equals(c.Record.Content, content, StringComparison.Ordinal))
                        .MinBy(c => c.Order);
                    return match is null ? null : Out(workspace, match.Record);
                }
            },
            ct);

    public Task<ConclusionMatch?> FindNearestAsync(
        string workspaceName,
        string observerName,
        string observedName,
        ConclusionLevel level,
        ReadOnlyMemory<float> vector,
        double maxDistance,
        string? restrictToSession,
        CancellationToken ct) =>
        state.Run(
            () =>
            {
                var query = VectorMath.Own(vector, nameof(vector));
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var candidates = workspace.Conclusions.Values.Where(c =>
                        c.IsSearchable
                        && c.InCollection(observerName, observedName)
                        && c.InSession(restrictToSession)
                        && c.Record.Level == level);
                    return Nearest(workspace, candidates, query, maxDistance).FirstOrDefault();
                }
            },
            ct);

    public Task<Page<ConclusionRecord>> ListAsync(
        string workspaceName, FilterNode? filter, ConclusionOrder order, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                var prepared = InMemoryFilterEvaluator.Prepare(filter);
                lock (workspace.Gate)
                {
                    var live = workspace.Conclusions.Values
                        .Where(c => c.IsLive && InMemoryFilterEvaluator.Matches(
                            prepared, c.Record, scope => ScopeEntry.Sees(workspace, scope, c.Record)));
                    var ordered = order switch
                    {
                        ConclusionOrder.CreatedAt => live.OrderBy(c => c.Record.CreatedAt),
                        ConclusionOrder.TimesDerived => live.OrderBy(c => c.Record.TimesDerived).ThenBy(c => c.Record.CreatedAt),
                        _ => throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown conclusion order."),
                    };
                    return Paging.ToPage(ordered.ThenBy(c => c.Order), page, c => Out(workspace, c.Record));
                }
            },
            ct);

    public Task<IReadOnlyList<ConclusionMatch>> QueryAsync(
        string workspaceName,
        ReadOnlyMemory<float> vector,
        int topK,
        double? maxDistance,
        FilterNode? filter,
        CancellationToken ct) =>
        state.Run<IReadOnlyList<ConclusionMatch>>(
            () =>
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(topK, 1);
                var query = VectorMath.Own(vector, nameof(vector));
                var workspace = state.RequireWorkspace(workspaceName);
                var prepared = InMemoryFilterEvaluator.Prepare(filter);
                lock (workspace.Gate)
                {
                    var candidates = workspace.Conclusions.Values
                        .Where(c => c.IsSearchable && InMemoryFilterEvaluator.Matches(
                            prepared, c.Record, scope => ScopeEntry.Sees(workspace, scope, c.Record)));
                    return [.. Nearest(workspace, candidates, query, maxDistance ?? double.PositiveInfinity).Take(topK)];
                }
            },
            ct);

    public Task<ConclusionRecord?> GetAsync(string workspaceName, string publicId, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    return workspace.Conclusions.TryGetValue(publicId, out var stored) && stored.IsLive
                        ? Out(workspace, stored.Record)
                        : null;
                }
            },
            ct);

    public Task CommitDerivationAsync(WorkLease lease, DerivationChanges changes, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(lease);
                ArgumentNullException.ThrowIfNull(changes);
                if (lease.Items.Any(item => !string.Equals(item.WorkspaceName, changes.WorkspaceName, StringComparison.Ordinal)))
                {
                    throw new ArgumentException(
                        $"The changes are for workspace '{changes.WorkspaceName}', but the lease on '{lease.WorkUnitKey}' holds work of another workspace.",
                        nameof(changes));
                }

                var inserts = Own(changes.Inserts);
                var replacements = changes.Replacements
                    .Select(r => (r.ConclusionId, r.Content, Embedding: VectorMath.OwnOptional(r.Embedding, nameof(changes))))
                    .ToList();
                var corroborations = changes.Corroborations.ToList();
                var corroborated = corroborations.ToHashSet(StringComparer.Ordinal);
                var corroborationSources = (changes.CorroborationSources ?? new Dictionary<string, IReadOnlyList<string>>())
                    .Where(pair => corroborated.Contains(pair.Key) && pair.Value.Count > 0)
                    .Select(pair => (ConclusionId: pair.Key, MessageIds: pair.Value.ToArray()))
                    .ToList();
                var workspace = state.RequireWorkspace(changes.WorkspaceName);
                lock (workspace.Gate)
                {
                    lock (state.Queue.Gate)
                    {
                        state.Queue.RequireHeld(lease);
                        var now = state.Clock.GetUtcNow();
                        if (IsUnderDeletion(workspace, lease, inserts))
                        {
                            state.Queue.Complete(lease, now, ResourceDeleted);
                            return;
                        }

                        // A scope that no longer holds the session takes nothing from a derivation of it.
                        if (DerivedSession(lease) is { } derived)
                        {
                            bool Lapsed(string observer) => ScopeRecord.IsObserverName(observer)
                                && !workspace.Scopes.Values.Any(scope =>
                                    ScopeRecord.ObserverName(scope.Name) == observer && scope.Holds(derived));
                            bool LapsedTarget(string id) => workspace.Conclusions.GetValueOrDefault(id) is { } target
                                && Lapsed(target.Record.ObserverName);

                            inserts.RemoveAll(c => Lapsed(c.Source.ObserverName));
                            corroborations.RemoveAll(LapsedTarget);
                            corroborated.RemoveWhere(LapsedTarget);
                            corroborationSources.RemoveAll(pair => LapsedTarget(pair.ConclusionId));
                            replacements.RemoveAll(r => LapsedTarget(r.ConclusionId));
                        }

                        // A scope holds a fact once: a backfill may have copied one that this derivation planned to insert.
                        foreach (var planned in inserts.Where(c => ScopeRecord.IsObserverName(c.Source.ObserverName)).ToList())
                        {
                            if (workspace.Conclusions.Values.FirstOrDefault(c => c.IsLive
                                && c.InCollection(planned.Source.ObserverName, planned.Source.ObservedName)
                                && c.InSession(planned.Source.SessionName)
                                && c.Record.Level == planned.Source.Level
                                && string.Equals(c.Record.Content, planned.Source.Content, StringComparison.Ordinal)) is not { } held)
                            {
                                continue;
                            }

                            inserts.Remove(planned);
                            corroborations.Add(held.Record.PublicId);
                            corroborated.Add(held.Record.PublicId);
                            if (planned.Source.InternalMetadata?["source_message_ids"] is JsonArray ids)
                            {
                                corroborationSources.Add((held.Record.PublicId, [.. ids.Select(id => id!.GetValue<string>())]));
                            }
                        }

                        RequireReferences(workspace, inserts);
                        RequireReplacementTargets(
                            replacements.Select(r => r.ConclusionId),
                            id => workspace.Conclusions.GetValueOrDefault(id) is { IsLive: true });

                        var inserted = Insert(workspace, inserts, now);
                        var touched = inserted.Select(c => (c.ObserverName, c.ObservedName)).ToHashSet();

                        // A replacement is a re-derivation, counted once unless the same id is already corroborated.
                        var rederived = corroborations
                            .Concat(replacements.Select(r => r.ConclusionId).Where(id => !corroborated.Contains(id)));
                        foreach (var id in rederived)
                        {
                            Change(workspace, id, touched, c => c with { Record = c.Record with { TimesDerived = c.Record.TimesDerived + 1 } });
                        }

                        foreach (var (id, messageIds) in corroborationSources)
                        {
                            Change(workspace, id, touched, c => c with
                            {
                                Record = c.Record with { InternalMetadata = MergeSourceMessageIds(c.Record.InternalMetadata, messageIds) },
                            });
                        }

                        foreach (var (id, content, embedding) in replacements)
                        {
                            Change(workspace, id, touched, c => c.WithContent(content, embedding));
                        }

                        foreach (var key in touched)
                        {
                            var explicitInserts = inserted.Count(c =>
                                (c.ObserverName, c.ObservedName) == key && c.Level == ConclusionLevel.Explicit);
                            var counters = workspace.Collections[key];
                            workspace.Collections[key] = counters with
                            {
                                NewExplicitCount = counters.NewExplicitCount + explicitInserts,
                                LastActivityAt = now,
                            };
                        }

                        state.Queue.Complete(lease, now);
                    }
                }
            },
            ct);

    public Task<IReadOnlyList<ConclusionRecord>> InsertAsync(
        string workspaceName, IReadOnlyList<NewConclusion> conclusions, CancellationToken ct) =>
        state.Run<IReadOnlyList<ConclusionRecord>>(
            () =>
            {
                var owned = Own(conclusions);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    workspace.RequireNotDeleting();
                    RequireReferences(workspace, owned);
                    foreach (var session in owned.Select(c => c.Source.SessionName).OfType<string>())
                    {
                        workspace.RequireWritableSession(session);
                    }

                    return [.. Insert(workspace, owned, state.Clock.GetUtcNow()).Select(JsonCopy.Out)];
                }
            },
            ct);

    /// <remarks>
    /// One critical section under the workspace gate (D37): the lifecycle check, the row's tombstone, then
    /// <see cref="CascadeAndRefresh"/> from it. Nothing is enqueued when the row is missing, or
    /// is a tombstone that is neither restorable nor cited by the pair's card or a run's copy of it.
    /// </remarks>
    public Task TombstoneAsync(string workspaceName, string publicId, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(publicId);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    workspace.RequireNotDeleting();
                    if (workspace.Conclusions.GetValueOrDefault(publicId) is not { } stored)
                    {
                        return;
                    }

                    var pair = (stored.Record.ObserverName, stored.Record.ObservedName);
                    var twins = DreamHistory.Twins(workspace, stored);
                    if (!stored.IsLive && stored.RestorableUntil is null && twins.Count == 0 && !DreamHistory.CardsCite(workspace, pair, publicId))
                    {
                        return;
                    }

                    var now = state.Clock.GetUtcNow();
                    workspace.Conclusions[publicId] = stored with { DeletedAt = stored.DeletedAt ?? now };
                    CascadeAndRefresh(state, workspace, [publicId], twins, [pair], now);
                }
            },
            ct);

    public Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
        string workspaceName,
        string observerName,
        string observedName,
        IReadOnlyList<string> sourcePublicIds,
        int limit,
        CancellationToken ct) =>
        state.Run<IReadOnlyList<ConclusionRecord>>(
            () =>
            {
                ArgumentNullException.ThrowIfNull(sourcePublicIds);
                ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
                var sources = sourcePublicIds.ToHashSet(StringComparer.Ordinal);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    // A purged source's id stays in its dependents' SourceIds; like SQL's join to existing rows, only
                    // sources still stored (live or tombstoned) find them.
                    return
                    [
                        .. workspace.Conclusions.Values
                            .Where(c => c.IsLive
                                && c.InCollection(observerName, observedName)
                                && c.Record.SourceIds.Any(id => sources.Contains(id) && workspace.Conclusions.ContainsKey(id)))
                            .OrderBy(c => c.Order)
                            .Take(limit)
                            .Select(c => Out(workspace, c.Record)),
                    ];
                }
            },
            ct);

    /// <summary>
    /// The aftermath of tombstoning or removing conclusions, under the workspace gate the caller holds (D11, D28, D37):
    /// runs the support cascade (<see cref="ConclusionSupportCascade"/>) from <paramref name="goneIds"/>, ends the restore
    /// window of everything derived from them, of <paramref name="twinIds"/> and of everything derived from these (<see cref="DreamHistory"/>) and removes the card copies of the touched pairs'
    /// runs, then, unless the workspace is being deleted, enqueues one unscoped deletion <see cref="DreamType.CardRefresh"/>, available
    /// <see cref="DreamDefaults.DeletionRefreshDelay"/> after <paramref name="now"/>, for each pair of
    /// <paramref name="pairs"/> and each pair the cascade or the revocation reached.
    /// </summary>
    internal static void CascadeAndRefresh(
        InMemoryState state,
        WorkspaceEntry workspace,
        IReadOnlyCollection<string> goneIds,
        IReadOnlyCollection<string> twinIds,
        IEnumerable<(string ObserverName, string ObservedName)> pairs,
        DateTimeOffset now)
    {
        var refreshed = pairs.ToHashSet();
        var live = workspace.Conclusions.Values.Where(c => c.IsLive).ToList();
        if (ConclusionSupportCascade.Run(workspace, goneIds, now).Count > 0)
        {
            refreshed.UnionWith(live
                .Where(c => !workspace.Conclusions[c.Record.PublicId].IsLive)
                .Select(c => (c.Record.ObserverName, c.Record.ObservedName)));
        }

        refreshed.UnionWith(DreamHistory.Revoke(workspace, [.. goneIds, .. twinIds]));
        DreamHistory.ForgetCards(workspace, refreshed);
        if (refreshed.Count == 0 || workspace.IsDeleting)
        {
            return;
        }

        lock (state.Queue.Gate)
        {
            foreach (var (observer, observed) in refreshed.OrderBy(pair => pair.ObserverName, StringComparer.Ordinal).ThenBy(pair => pair.ObservedName, StringComparer.Ordinal))
            {
                state.Queue.EnqueueDream(
                    new DreamRequest(workspace.Name, DreamType.CardRefresh, observer, observed, Rebuild: false, SessionName: null, DreamTrigger.Deletion),
                    now + DreamDefaults.DeletionRefreshDelay,
                    now);
            }
        }
    }

    public Task<int> PurgeTombstonesAsync(TimeSpan retention, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var now = state.Clock.GetUtcNow();
                var cutoff = now - retention;
                var purged = 0;
                foreach (var workspace in state.AllWorkspaces())
                {
                    lock (workspace.Gate)
                    {
                        var due = workspace.Conclusions.Values
                            .Where(c => c.DeletedAt <= cutoff && !(c.RestorableUntil > now))
                            .Select(c => c.Record.PublicId)
                            .ToList();
                        DreamHistory.Purge(workspace, due);
                        purged += due.Count;
                    }
                }

                return purged;
            },
            ct);

    /// <summary>
    /// True when the derivation writes under a resource being deleted: the workspace, a session of the lease's items (one
    /// already removed counts), or a session an insert names. Its result is then discarded (spec §13.1).
    /// </summary>
    // The session whose messages the lease derives, or null for other work.
    private static string? DerivedSession(WorkLease lease) =>
        lease.Items is [{ TaskType: WorkTaskType.Representation, SessionName: { } session }, ..] ? session : null;

    private static bool IsUnderDeletion(WorkspaceEntry workspace, WorkLease lease, List<OwnedConclusion> inserts) =>
        workspace.IsDeleting
        || lease.Items.Select(item => item.SessionName).OfType<string>()
            .Any(name => workspace.Sessions.GetValueOrDefault(name) is not { IsDeleting: false })
        || inserts.Select(c => c.Source.SessionName).OfType<string>()
            .Any(name => workspace.Sessions.GetValueOrDefault(name) is { IsDeleting: true });

    /// <summary>Nearest first, ties oldest first, leaving out those farther than <paramref name="maxDistance"/>.</summary>
    private static IEnumerable<ConclusionMatch> Nearest(
        WorkspaceEntry workspace, IEnumerable<StoredConclusion> candidates, float[] query, double maxDistance) =>
        candidates
            .Select(c => (Conclusion: c, Distance: VectorMath.CosineDistance(c.Embedding!, query)))
            .Where(pair => pair.Distance <= maxDistance)
            .OrderBy(pair => pair.Distance)
            .ThenBy(pair => pair.Conclusion.Record.CreatedAt)
            .ThenBy(pair => pair.Conclusion.Order)
            .Select(pair => new ConclusionMatch(Out(workspace, pair.Conclusion.Record), pair.Distance));

    /// <summary>
    /// A detached copy of a stored conclusion for a read. A source that has since been purged is left out of
    /// <c>SourceIds</c>, as the SQL provider's join on the source rows leaves it out.
    /// </summary>
    private static ConclusionRecord Out(WorkspaceEntry workspace, ConclusionRecord record) =>
        JsonCopy.Out(record) with { SourceIds = [.. record.SourceIds.Where(workspace.Conclusions.ContainsKey)] };

    /// <summary>Store-owned, validated copies of the caller's conclusions; no lock is held.</summary>
    private static List<OwnedConclusion> Own(IReadOnlyList<NewConclusion> conclusions)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        return
        [
            .. conclusions.Select(c => new OwnedConclusion(
                c,
                JsonCopy.Own(c.InternalMetadata, "internal_metadata"),
                VectorMath.OwnOptional(c.Embedding, nameof(conclusions)),
                [.. c.SourceIds])),
        ];
    }

    /// <summary>
    /// Fails a derivation that replaces a conclusion no longer there: the replacement's text is new, so skipping it would
    /// lose it. The queue's retry derives the batch again over what is live.
    /// </summary>
    /// <exception cref="ConflictException">A replaced conclusion is missing or tombstoned; the message names ids only.</exception>
    private static void RequireReplacementTargets(IEnumerable<string> targetIds, Func<string, bool> isLive)
    {
        string[] gone = [.. targetIds.Distinct(StringComparer.Ordinal).Where(id => !isLive(id))];
        if (gone.Length > 0)
        {
            throw new ConflictException($"Replaced conclusions no longer exist: {string.Join(", ", gone)}. The batch is derived again.");
        }
    }

    /// <exception cref="NotFoundException">A conclusion names a peer or session that does not exist.</exception>
    private static void RequireReferences(WorkspaceEntry workspace, List<OwnedConclusion> conclusions)
    {
        foreach (var conclusion in conclusions)
        {
            workspace.RequirePeer(conclusion.Source.ObserverName);
            workspace.RequirePeer(conclusion.Source.ObservedName);
            workspace.RequireSessionExists(conclusion.Source.SessionName);
        }
    }

    /// <summary>Inserts validated conclusions, creating their collections; cannot fail.</summary>
    /// <remarks>
    /// Source ids are resolved against the workspace's conclusions (live or tombstoned) as they were before this batch, in
    /// the given order: an id naming no conclusion of the workspace is dropped, as the SQL provider, which stores sources by
    /// row id, must drop it.
    /// </remarks>
    private List<ConclusionRecord> Insert(WorkspaceEntry workspace, List<OwnedConclusion> conclusions, DateTimeOffset now)
    {
        var resolvedSources = conclusions
            .Select(c => (IReadOnlyList<string>)[.. c.SourceIds.Where(workspace.Conclusions.ContainsKey)])
            .ToList();
        var inserted = new List<ConclusionRecord>(conclusions.Count);
        foreach (var ((source, metadata, embedding, _), sourceIds) in conclusions.Zip(resolvedSources))
        {
            workspace.GetOrAddCollection(source.ObserverName, source.ObservedName, now);
            var record = new ConclusionRecord(
                NewPublicId(workspace),
                workspace.Name,
                source.ObserverName,
                source.ObservedName,
                source.SessionName,
                source.Level,
                source.Content,
                TimesDerived: 1,
                sourceIds,
                metadata,
                now);
            var embeddingState = embedding is null ? EmbeddingState.Pending : EmbeddingState.Synced;
            workspace.Conclusions.Add(
                record.PublicId, new StoredConclusion(record, embedding, embeddingState, DeletedAt: null, state.NextOrder()));
            inserted.Add(record);
        }

        return inserted;
    }

    /// <summary>
    /// Replaces a live conclusion through <paramref name="change"/> and records its collection in
    /// <paramref name="touched"/>; a missing or tombstoned one is skipped.
    /// </summary>
    private static void Change(
        WorkspaceEntry workspace,
        string publicId,
        HashSet<(string ObserverName, string ObservedName)>? touched,
        Func<StoredConclusion, StoredConclusion> change)
    {
        if (workspace.Conclusions.TryGetValue(publicId, out var stored) && stored.IsLive)
        {
            workspace.Conclusions[publicId] = change(stored);
            touched?.Add((stored.Record.ObserverName, stored.Record.ObservedName));
        }
    }

    /// <summary>
    /// A copy of <paramref name="metadata"/> with <c>source_message_ids</c> replaced by the ordered, ordinally
    /// de-duplicated union of the ids already there and <paramref name="messageIds"/>.
    /// </summary>
    private static JsonObject MergeSourceMessageIds(JsonObject metadata, string[] messageIds)
    {
        var merged = metadata.DeepClone().AsObject();
        IEnumerable<string> existing = merged["source_message_ids"] is JsonArray ids ? [.. ids.Select(id => id!.GetValue<string>())] : [];
        merged["source_message_ids"] = new JsonArray([.. existing.Concat(messageIds).Distinct(StringComparer.Ordinal).Select(id => JsonValue.Create(id))]);
        return merged;
    }

    /// <summary>A public id unused in the workspace, so the insert cannot fail on a (astronomically unlikely) collision.</summary>
    internal static string NewPublicId(WorkspaceEntry workspace)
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
}
