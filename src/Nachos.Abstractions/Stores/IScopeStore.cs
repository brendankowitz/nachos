using System.Text.Json.Nodes;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;

namespace Nachos.Abstractions.Stores;

/// <summary>
/// Scopes and their member sessions. A membership has a generation, one more each time a removed session joins again,
/// so that work queued for an earlier membership can be told apart. Every method throws
/// <see cref="NotFoundException"/> for a workspace that does not exist.
/// </summary>
public interface IScopeStore
{
    /// <summary>
    /// Returns the scope, creating it and its observer peer when missing. <paramref name="metadata"/> replaces an
    /// existing scope's metadata only when given.
    /// </summary>
    /// <exception cref="ConflictException">The workspace is being deleted, or the observer's name belongs to a peer that
    /// is not internal.</exception>
    /// <exception cref="NachosValidationException">The name is longer than <see cref="ScopeRecord.MaxNameLength"/>.</exception>
    Task<(ScopeRecord Scope, bool Created)> GetOrCreateAsync(
        string workspaceName, string name, JsonObject? metadata, CancellationToken ct);

    Task<ScopeRecord?> GetAsync(string workspaceName, string name, CancellationToken ct);

    /// <summary>
    /// The number of the scope's last removal when no removed session's copies are still in it, else null. Two equal
    /// numbers around a read say that no removal was outstanding during it.
    /// </summary>
    /// <exception cref="NotFoundException">The scope does not exist.</exception>
    Task<long?> GetSettledRemovalAsync(string workspaceName, string name, CancellationToken ct);

    /// <summary>The workspace's scopes in creation order. The filter's fields are those of a peer.</summary>
    Task<Page<ScopeRecord>> ListAsync(string workspaceName, FilterNode? filter, PageRequest page, CancellationToken ct);

    /// <summary>
    /// Makes the sessions members, all or none, and in the same transaction queues one backfill for each that was not
    /// one. A current member is left as it is.
    /// </summary>
    /// <exception cref="NotFoundException">The scope or a session does not exist.</exception>
    /// <exception cref="ConflictException">The workspace or a session is being deleted.</exception>
    Task AddSessionsAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, CancellationToken ct);

    /// <summary>
    /// Ends the memberships, and in the same transaction queues one removal for each session that was a member. A session
    /// that is not a member is ignored.
    /// </summary>
    /// <exception cref="NotFoundException">The scope or a session does not exist.</exception>
    /// <exception cref="ConflictException">The workspace or a session is being deleted.</exception>
    Task RemoveSessionsAsync(
        string workspaceName, string name, IReadOnlyCollection<string> sessionNames, CancellationToken ct);

    /// <summary>
    /// The current member sessions, without sessions being deleted: the longest-standing member first, by when it last
    /// joined, or the newest first when reversed.
    /// </summary>
    /// <exception cref="NotFoundException">The scope does not exist.</exception>
    Task<Page<SessionRecord>> ListSessionsAsync(
        string workspaceName, string name, PageRequest page, CancellationToken ct);

    /// <summary>
    /// The workspace's sessions that are members of <paramref name="memberOf"/>, or of no scope when it is null, in the
    /// session list's order and with its filters.
    /// </summary>
    /// <exception cref="NotFoundException">The named scope does not exist.</exception>
    Task<Page<SessionRecord>> FilterSessionsAsync(
        string workspaceName, string? memberOf, FilterNode? filter, PageRequest page, CancellationToken ct);

    /// <summary>
    /// The scopes each named session is a current member of, ordinally. A session in none, or unknown, has no entry.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ListScopeNamesAsync(
        string workspaceName, IReadOnlyCollection<string> sessionNames, CancellationToken ct);

    /// <summary>
    /// One step of the backfill <paramref name="lease"/> holds, in one transaction: copies up to
    /// <paramref name="batchSize"/> of the live explicit conclusions that observed peers hold about themselves from the
    /// session into the scope's collections, once each. It waits while a message sent before the session joined is still
    /// to be derived, and does nothing for a membership that has ended or been replaced by a later one.
    /// </summary>
    /// <exception cref="LeaseLostException">The lease is no longer held; nothing was written.</exception>
    Task<ScopeStep> BackfillAsync(WorkLease lease, int batchSize, CancellationToken ct);

    /// <summary>
    /// One step of the removal <paramref name="lease"/> holds, in one transaction: tombstones up to
    /// <paramref name="batchSize"/> of the scope's conclusions from the session, and every conclusion of the scope derived
    /// from one of them. No card refresh is queued for a scope. It does nothing for a session that has joined again.
    /// </summary>
    /// <exception cref="LeaseLostException">The lease is no longer held; nothing was written.</exception>
    Task<ScopeStep> PurgeRemovedAsync(WorkLease lease, int batchSize, CancellationToken ct);

    /// <summary>
    /// The backfill of each current member, without sessions being deleted, by session name, ordinally. At most
    /// <see cref="ScopeRecord.MaxBackfillsListed"/>: past that, members not yet completed are kept before completed ones.
    /// </summary>
    /// <exception cref="NotFoundException">The scope does not exist.</exception>
    Task<IReadOnlyList<ScopeBackfillStatus>> ListBackfillsAsync(string workspaceName, string name, CancellationToken ct);
}
