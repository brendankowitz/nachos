using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;

namespace Nachos.Core.Memory;

/// <summary>
/// What one request may read of stored memory (spec §11.8). Every memory read takes one: there is no read path
/// without it. Restricted policies are built per request; <see cref="Unrestricted"/> is shared.
/// </summary>
/// <remarks>
/// <para>
/// With a session allowlist, only explicit conclusions stated in an allowlisted session and messages of an allowlisted
/// session are visible, and peer cards are not: a card aggregates every session, so it cannot be attributed to the
/// allowed ones. An empty allowlist fails closed and shows nothing.
/// </para>
/// <para>
/// A request naming one scope reads that scope's view (<see cref="ForScope"/>), which the store decides as it reads each
/// row; its messages are those of the scope's member sessions, whoever is asked. A request naming a list of scopes is an
/// allowlist of their member sessions.
/// </para>
/// </remarks>
public sealed class VisibilityPolicy
{
    private readonly FrozenSet<string>? _sessions;

    private VisibilityPolicy(FrozenSet<string>? sessions, string? scope = null)
    {
        _sessions = sessions;
        ScopeName = scope;
    }

    /// <summary>The scope whose view this is, or null.</summary>
    public string? ScopeName { get; }

    /// <summary>No restriction: everything the request's target holds is visible.</summary>
    public static VisibilityPolicy Unrestricted { get; } = new(null);

    /// <summary>
    /// The sessions whose explicit conclusions are visible, or null when visibility is not restricted by session.
    /// </summary>
    public IReadOnlySet<string>? SessionAllowlist => _sessions;

    /// <summary>Whether peer cards are visible: only when nothing restricts the request.</summary>
    public bool IncludesPeerCard => _sessions is null;

    /// <param name="sessionAllowlist">The sessions to restrict to, or null for no restriction. Empty shows nothing.</param>
    public static VisibilityPolicy Create(IReadOnlyCollection<string>? sessionAllowlist) =>
        sessionAllowlist is null ? Unrestricted : new(sessionAllowlist.ToFrozenSet(StringComparer.Ordinal));

    /// <summary>The view of one scope (<see cref="FilterNode.ScopeView"/>), read with the scope's observer.</summary>
    public static VisibilityPolicy ForScope(string scopeName)
    {
        ArgumentNullException.ThrowIfNull(scopeName);
        return new(null, scopeName);
    }

    /// <summary>
    /// The messages a reader of <paramref name="observerName"/> searches under this policy: the peer's perspective, or in
    /// a scope's view every message, which <see cref="RestrictMessages"/> narrows to the member sessions.
    /// </summary>
    public MessageSearchScope MessageScope(string observerName) => ScopeName is null
        ? new MessageSearchScope.PeerPerspective(observerName)
        : new MessageSearchScope.Workspace();

    /// <summary>
    /// This policy further restricted to <paramref name="sessions"/>: what both show. Null leaves it unchanged. A
    /// request's own narrowing is applied this way, so it can never widen what the caller's access allows.
    /// </summary>
    public VisibilityPolicy Narrow(IReadOnlyCollection<string>? sessions)
    {
        if (sessions is null)
        {
            return this;
        }

        var allowed = _sessions is null ? sessions : sessions.Where(_sessions.Contains);
        return new(allowed.ToFrozenSet(StringComparer.Ordinal), ScopeName);
    }

    /// <summary>
    /// <paramref name="filter"/> narrowed in the store to what this policy shows, so totals and page sizes count only
    /// visible conclusions. Callers still pass every returned conclusion through <see cref="Allows(ConclusionRecord)"/> as a second check.
    /// </summary>
    public FilterNode? Restrict(FilterNode? filter)
    {
        filter = InScope(filter);
        if (_sessions is null)
        {
            return filter;
        }

        if (_sessions.Count == 0)
        {
            return new FilterNode.MatchNone();
        }

        var allowlisted = InAllowlistedSession(_sessions);
        FilterNode explicitOnly = new FilterNode.Field(FilterColumns.Level, FilterOp.Eq, JsonValue.Create(ConclusionLevelNames.Explicit));
        return new FilterNode.And(filter is null ? [allowlisted, explicitOnly] : [filter, allowlisted, explicitOnly]);
    }

    /// <summary>
    /// A message filter, <paramref name="filter"/> narrowed in the store to the messages this policy shows. Callers still
    /// pass every returned message through <see cref="Allows(MessageRecord)"/> as a second check.
    /// </summary>
    public FilterNode? RestrictMessages(FilterNode? filter)
    {
        filter = InScope(filter);
        if (_sessions is null)
        {
            return filter;
        }

        if (_sessions.Count == 0)
        {
            return new FilterNode.MatchNone();
        }

        var allowlisted = InAllowlistedSession(_sessions);
        return filter is null ? allowlisted : new FilterNode.And([filter, allowlisted]);
    }

    /// <summary>
    /// Whether <paramref name="message"/> is visible under this policy. Membership of a scope is the store's to decide
    /// (<see cref="RestrictMessages"/>): this check adds nothing to it.
    /// </summary>
    public bool Allows(MessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return _sessions is null || _sessions.Contains(message.SessionName);
    }

    /// <summary>
    /// Whether what is attributed to <paramref name="sessionName"/> as a whole, its messages and summaries, is visible.
    /// </summary>
    public bool AllowsSession(string sessionName)
    {
        ArgumentNullException.ThrowIfNull(sessionName);
        // A scope's view does not say what it holds of a session as a whole, so it shows none that way.
        return ScopeName is null && (_sessions is null || _sessions.Contains(sessionName));
    }

    /// <summary>
    /// Whether <paramref name="conclusion"/> is visible under this policy. In a scope's view this checks only whose it is:
    /// the rest is the store's to decide (<see cref="Restrict"/>), so a row read by id is read again through that filter.
    /// </summary>
    public bool Allows(ConclusionRecord conclusion)
    {
        ArgumentNullException.ThrowIfNull(conclusion);
        if (ScopeName is not null && !string.Equals(conclusion.ObserverName, ScopeRecord.ObserverName(ScopeName), StringComparison.Ordinal))
        {
            return false;
        }

        return _sessions is null
            || (conclusion.Level == ConclusionLevel.Explicit
                && conclusion.SessionName is not null
                && _sessions.Contains(conclusion.SessionName));
    }

    private FilterNode? InScope(FilterNode? filter)
    {
        if (ScopeName is null)
        {
            return filter;
        }

        var view = new FilterNode.ScopeView(ScopeName);
        return filter is null ? view : new FilterNode.And([filter, view]);
    }

    private static FilterNode.Field InAllowlistedSession(FrozenSet<string> sessions) =>
        new(FilterColumns.SessionId, FilterOp.In,
            new JsonArray([.. sessions.Order(StringComparer.Ordinal).Select(s => JsonValue.Create(s))]));
}
