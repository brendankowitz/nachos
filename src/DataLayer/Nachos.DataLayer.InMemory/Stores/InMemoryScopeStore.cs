using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory.Stores;

internal sealed partial class InMemoryScopeStore(InMemoryState state) : IScopeStore
{
    public Task<(ScopeRecord Scope, bool Created)> GetOrCreateAsync(
        string workspaceName, string name, JsonObject? metadata, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(name);
                if (name.Length > ScopeRecord.MaxNameLength)
                {
                    throw new NachosValidationException($"A scope name has at most {ScopeRecord.MaxNameLength} characters.");
                }

                var owned = JsonCopy.OwnOptional(metadata, "metadata");
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    workspace.RequireNotDeleting();
                    if (workspace.Scopes.TryGetValue(name, out var scope))
                    {
                        scope.Metadata = owned ?? scope.Metadata;
                        return (Record(workspace, scope), false);
                    }

                    var now = state.Clock.GetUtcNow();
                    var observerName = ScopeRecord.ObserverName(name);
                    if (!workspace.Peers.TryGetValue(observerName, out var observer))
                    {
                        observer = new PeerEntry(
                            new PeerRecord(workspaceName, observerName, new JsonObject(), new JsonObject(), IsInternal: true, now),
                            state.NextOrder());
                        workspace.Peers.Add(observerName, observer);
                    }
                    else if (!observer.Record.IsInternal)
                    {
                        throw new ConflictException("a peer already has the scope's observer name");
                    }

                    scope = new ScopeEntry(name, owned ?? new JsonObject(), now, state.NextOrder());
                    workspace.Scopes.Add(name, scope);
                    return (Record(workspace, scope), true);
                }
            },
            ct);

    public Task<ScopeRecord?> GetAsync(string workspaceName, string name, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(name);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    return workspace.Scopes.TryGetValue(name, out var scope) ? Record(workspace, scope) : null;
                }
            },
            ct);

    public Task<long?> GetSettledRemovalAsync(string workspaceName, string name, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(name);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var scope = Require(workspace, name);
                    return scope.IsSettled ? scope.RemovalRevision : (long?)null;
                }
            },
            ct);

    public Task<Page<ScopeRecord>> ListAsync(
        string workspaceName, FilterNode? filter, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                var prepared = InMemoryFilterEvaluator.Prepare(filter);
                lock (workspace.Gate)
                {
                    // A scope has a peer's filterable fields: name, metadata and creation time.
                    var rows = workspace.Scopes.Values
                        .Where(scope => InMemoryFilterEvaluator.Matches(
                            prepared,
                            new PeerRecord(workspaceName, scope.Name, scope.Metadata, new JsonObject(), IsInternal: true, scope.CreatedAt)))
                        .OrderBy(scope => scope.CreatedAt)
                        .ThenBy(scope => scope.Order);
                    return Paging.ToPage(rows, page, scope => Record(workspace, scope));
                }
            },
            ct);

    public Task AddSessionsAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, CancellationToken ct) =>
        ChangeAsync(workspaceName, name, sessionNames, removes: false, ct);

    public Task RemoveSessionsAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, CancellationToken ct) =>
        ChangeAsync(workspaceName, name, sessionNames, removes: true, ct);

    public Task<Page<SessionRecord>> ListSessionsAsync(
        string workspaceName, string name, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(name);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var rows = Current(workspace, Require(workspace, name))
                        .OrderBy(member => member.Membership.AddedAt)
                        .ThenBy(member => member.Session.Order)
                        .Select(member => member.Session);
                    return Paging.ToPage(rows, page, session => JsonCopy.Out(session.Record));
                }
            },
            ct);

    public Task<Page<SessionRecord>> FilterSessionsAsync(
        string workspaceName, string? memberOf, FilterNode? filter, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                var prepared = InMemoryFilterEvaluator.Prepare(filter);
                lock (workspace.Gate)
                {
                    IEnumerable<SessionEntry> sessions;
                    if (memberOf is null)
                    {
                        // A session being deleted is in no scope to any reader, and it is still listed, so it is one of these.
                        var scoped = workspace.Scopes.Values
                            .SelectMany(scope => Current(workspace, scope).Select(member => member.Session.Record.Name))
                            .ToHashSet(StringComparer.Ordinal);
                        sessions = workspace.Sessions.Values.Where(session => !scoped.Contains(session.Record.Name));
                    }
                    else
                    {
                        sessions = Current(workspace, Require(workspace, memberOf)).Select(member => member.Session);
                    }

                    var rows = sessions
                        .Where(session => session.Matches(prepared))
                        .OrderBy(session => session.Record.CreatedAt)
                        .ThenBy(session => session.Order);
                    return Paging.ToPage(rows, page, session => JsonCopy.Out(session.Record));
                }
            },
            ct);

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ListScopeNamesAsync(
        string workspaceName, IReadOnlyCollection<string> sessionNames, CancellationToken ct) =>
        state.Run<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
            () =>
            {
                ArgumentNullException.ThrowIfNull(sessionNames);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                    foreach (var name in sessionNames.Distinct(StringComparer.Ordinal))
                    {
                        if (!workspace.Sessions.TryGetValue(name, out var session) || session.IsDeleting)
                        {
                            continue;
                        }

                        var scopes = workspace.Scopes.Values
                            .Where(scope => scope.Members.TryGetValue(name, out var member) && member.RemovedAt is null)
                            .Select(scope => scope.Name)
                            .Order(StringComparer.Ordinal)
                            .ToArray();
                        if (scopes.Length > 0)
                        {
                            result.Add(name, scopes);
                        }
                    }

                    return result;
                }
            },
            ct);

    public Task<IReadOnlyList<ScopeBackfillStatus>> ListBackfillsAsync(
        string workspaceName, string name, CancellationToken ct) =>
        state.Run<IReadOnlyList<ScopeBackfillStatus>>(
            () =>
            {
                ArgumentNullException.ThrowIfNull(name);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    return
                    [
                        .. Current(workspace, Require(workspace, name))
                            .OrderBy(member => member.Membership.Backfill == ScopeBackfillState.Completed)
                            .ThenBy(member => member.Session.Record.Name, StringComparer.Ordinal)
                            .Take(ScopeRecord.MaxBackfillsListed)
                            .OrderBy(member => member.Session.Record.Name, StringComparer.Ordinal)
                            .Select(member => new ScopeBackfillStatus(
                                member.Session.Record.Name,
                                member.Membership.Backfill == ScopeBackfillState.Pending
                                    && IsDeadLettered(workspaceName, name, member.Session.Record.Name, member.Membership.Generation)
                                        ? ScopeBackfillState.Failed
                                        : member.Membership.Backfill,
                                member.Membership.BackfillUpdatedAt,
                                member.Membership.DocsCopied)),
                    ];
                }
            },
            ct);

    private static ScopeEntry Require(WorkspaceEntry workspace, string name) =>
        workspace.Scopes.GetValueOrDefault(name)
        ?? throw new NotFoundException($"Scope '{name}' not found in workspace '{workspace.Name}'.");

    // A session being deleted is no longer a member to any reader, whatever its membership still says.
    private static IEnumerable<(SessionEntry Session, ScopeMembership Membership)> Current(
        WorkspaceEntry workspace, ScopeEntry scope) =>
        scope.Members
            .Where(member => member.Value.RemovedAt is null)
            .Select(member => (Session: workspace.Sessions[member.Key], Membership: member.Value))
            .Where(member => !member.Session.IsDeleting);

    private static ScopeRecord Record(WorkspaceEntry workspace, ScopeEntry scope) =>
        new(workspace.Name, scope.Name, (JsonObject)scope.Metadata.DeepClone(), scope.CreatedAt, Current(workspace, scope).Count());

    private Task ChangeAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, bool removes, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(name);
                ArgumentNullException.ThrowIfNull(sessionNames);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    workspace.RequireNotDeleting();

                    // Every session is checked before the first change: all or none.
                    var sessions = sessionNames.Distinct(StringComparer.Ordinal)
                        .Select(workspace.RequireWritableSession)
                        .OrderBy(session => session.Order)
                        .ToList();
                    var scope = Require(workspace, name);
                    if (!removes && sessions.Any(session => !scope.Holds(session.Record.Name)
                        && workspace.Scopes.Values.Count(other => other.Holds(session.Record.Name)) >= ScopeRecord.MaxScopesPerSession))
                    {
                        throw new NachosValidationException($"A session is in at most {ScopeRecord.MaxScopesPerSession} scopes.");
                    }

                    var now = state.Clock.GetUtcNow();
                    // Once around the whole batch: no queue reader sees part of one change.
                    lock (state.Queue.Gate)
                    {
                        var changed = false;
                        foreach (var session in sessions)
                        {
                            var sessionName = session.Record.Name;
                            var existing = scope.Members.GetValueOrDefault(sessionName);
                            var member = existing is { RemovedAt: null };
                            if (member != removes)
                            {
                                continue;
                            }

                            var generation = removes ? existing!.Generation : (existing?.Generation ?? 0) + 1;
                            scope.Members[sessionName] = removes
                                ? existing! with { RemovedAt = now, Backfill = ScopeBackfillState.Pending, BackfillUpdatedAt = now }
                                : new ScopeMembership(generation, session.LastSeq + 1, now, null, ScopeBackfillState.Pending, 0, 0, now);
                            changed = true;
                            Enqueue(workspaceName, name, sessionName, generation, removes, now);
                        }

                        if (changed)
                        {
                            scope.Revision++;
                            scope.RemovalRevision += removes ? 1 : 0;
                        }
                    }
                }
            },
            ct);

    // The caller holds the queue gate.
    private void Enqueue(
        string workspaceName, string scopeName, string sessionName, int generation, bool removes, DateTimeOffset now)
    {
        state.Queue.Enqueue(id => new QueuedItem(
            id,
            workspaceName,
            removes ? WorkTaskType.ScopeRemoval : WorkTaskType.ScopeBackfill,
            removes
                ? WorkUnitKeys.ScopeRemoval(workspaceName, scopeName, sessionName)
                : WorkUnitKeys.ScopeBackfill(workspaceName, scopeName, sessionName),
            ScopePayload.Create(scopeName, sessionName, generation),
            0,
            sessionName,
            messageId: null,
            senderName: null,
            observers: [],
            now));
    }
}
