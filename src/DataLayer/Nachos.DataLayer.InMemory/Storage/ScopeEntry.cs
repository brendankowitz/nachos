using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;

namespace Nachos.DataLayer.InMemory.Storage;

/// <summary>A stored scope with its memberships by session name. Guarded by its workspace's gate.</summary>
internal sealed class ScopeEntry(string name, JsonObject metadata, DateTimeOffset createdAt, long order)
{
    public string Name { get; } = name;

    public JsonObject Metadata { get; set; } = metadata;

    public DateTimeOffset CreatedAt { get; } = createdAt;

    public long Order { get; } = order;

    /// <summary>Membership changes, those that removed a session, and the last of those whose copies are gone.</summary>
    public long Revision { get; set; }

    public long RemovalRevision { get; set; }

    public long PurgedRevision { get; set; }

    public Dictionary<string, ScopeMembership> Members { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Records that no removal is outstanding, once no ended membership is still to be purged and no member is being
    /// deleted. The caller holds the workspace gate.
    /// </summary>
    public void Settle(WorkspaceEntry workspace)
    {
        if (!Members.Any(member => (member.Value.RemovedAt is not null && member.Value.Backfill != ScopeBackfillState.Completed)
            || workspace.Sessions.GetValueOrDefault(member.Key) is { IsDeleting: true }))
        {
            PurgedRevision = RemovalRevision;
        }
    }

    /// <summary>Whether no removed session's copies are still in the scope.</summary>
    public bool IsSettled => PurgedRevision >= RemovalRevision;

    /// <summary>What <see cref="FilterNode.ScopeView"/> shows of the conclusions. The caller holds the workspace gate.</summary>
    public static bool Sees(WorkspaceEntry workspace, string scopeName, ConclusionRecord conclusion) =>
        workspace.Scopes.TryGetValue(scopeName, out var scope)
        && string.Equals(conclusion.ObserverName, ScopeRecord.ObserverName(scopeName), StringComparison.Ordinal)
        && (conclusion.Level == ConclusionLevel.Explicit
            ? conclusion.SessionName is { } session && scope.Shows(workspace, session)
            : scope.IsSettled);

    /// <summary>What <see cref="FilterNode.ScopeView"/> shows of the messages. The caller holds the workspace gate.</summary>
    public static bool Sees(WorkspaceEntry workspace, string scopeName, MessageRecord message) =>
        workspace.Scopes.TryGetValue(scopeName, out var scope) && scope.Shows(workspace, message.SessionName);

    private bool Shows(WorkspaceEntry workspace, string sessionName) =>
        Holds(sessionName) && workspace.Sessions.GetValueOrDefault(sessionName) is { IsDeleting: false };

    /// <summary>Whether the session is a current member.</summary>
    public bool Holds(string sessionName) => Members.TryGetValue(sessionName, out var member) && member.RemovedAt is null;
}

/// <summary>A session's membership of a scope. A removed one is kept, so its generation goes on counting.</summary>
internal sealed record ScopeMembership(
    int Generation,
    long JoinSeq,
    DateTimeOffset AddedAt,
    DateTimeOffset? RemovedAt,
    ScopeBackfillState Backfill,
    long BackfillCursor,
    int DocsCopied,
    DateTimeOffset BackfillUpdatedAt);
