using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Validation;

namespace Nachos.Core;

public sealed partial class NachosService
{
    private const int MaxScopeSessions = 100;

    public async Task<ScopeCreation> GetOrCreateScopeAsync(
        string workspaceId, string id, JsonObject? metadata = null, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ValidateScopeId(id, nameof(id));
        var (scope, created) = await store.Scopes.GetOrCreateAsync(workspaceId, id, Canonical(metadata), ct).ConfigureAwait(false);
        return new ScopeCreation(Map(scope) with { SessionCount = null }, created);
    }

    public async Task<Scope> GetScopeAsync(string workspaceId, string id, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ValidateScopeId(id, "scope_id");
        var scope = await store.Scopes.GetAsync(workspaceId, id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Scope '{id}' not found in workspace '{workspaceId}'.");
        return Map(scope) with { SessionCount = null };
    }

    public async Task<Page<Scope>> ListScopesAsync(
        string workspaceId, JsonObject? filters, bool includeSessionCount, PageRequest page, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ArgumentNullException.ThrowIfNull(page);

        // A scope has a peer's filterable fields: id, metadata and creation time.
        var filter = FilterParser.Parse(filters, ResourceKind.Peer);
        var scopes = await store.Scopes.ListAsync(workspaceId, filter, page, ct).ConfigureAwait(false);
        return MapPage(scopes, scope => includeSessionCount ? Map(scope) : Map(scope) with { SessionCount = null });
    }

    public Task AddScopeSessionsAsync(
        string workspaceId, string scopeId, IReadOnlyList<string> sessionIds, CancellationToken ct = default)
    {
        var sessions = ValidateMembership(workspaceId, scopeId, sessionIds, ct);
        return store.Scopes.AddSessionsAsync(workspaceId, scopeId, sessions, ct);
    }

    public Task RemoveScopeSessionsAsync(
        string workspaceId, string scopeId, IReadOnlyList<string> sessionIds, CancellationToken ct = default)
    {
        var sessions = ValidateMembership(workspaceId, scopeId, sessionIds, ct);
        return store.Scopes.RemoveSessionsAsync(workspaceId, scopeId, sessions, ct);
    }

    public Task RemoveScopeSessionAsync(string workspaceId, string scopeId, string sessionId, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"), (sessionId, "session_id"));
        ValidateScopeId(scopeId, "scope_id");
        return store.Scopes.RemoveSessionsAsync(workspaceId, scopeId, [sessionId], ct);
    }

    public async Task<Page<Session>> ListScopeSessionsAsync(
        string workspaceId, string scopeId, PageRequest page, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ValidateScopeId(scopeId, "scope_id");
        ArgumentNullException.ThrowIfNull(page);
        return MapPage(await store.Scopes.ListSessionsAsync(workspaceId, scopeId, page, ct).ConfigureAwait(false), Map);
    }

    public async Task<ScopeStatus> GetScopeStatusAsync(string workspaceId, string scopeId, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ValidateScopeId(scopeId, "scope_id");
        var backfills = await store.Scopes.ListBackfillsAsync(workspaceId, scopeId, ct).ConfigureAwait(false);
        return new ScopeStatus(backfills.ToDictionary(
            backfill => backfill.SessionName,
            backfill => new ScopeBackfill(
                backfill.State switch
                {
                    ScopeBackfillState.Completed => "completed",
                    ScopeBackfillState.Failed => "failed",
                    _ => "pending",
                },
                backfill.UpdatedAt,
                backfill.State == ScopeBackfillState.Completed ? backfill.DocsCopied : null),
            StringComparer.Ordinal));
    }

    public async Task<Page<Session>> ListSessionsByScopeAsync(
        string workspaceId, JsonObject? filters, SessionScopeOptions options, PageRequest page, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(page);
        if (options is { Scope: not null, InNoScope: true })
        {
            throw Invalid(["body", "in_no_scope"], "scope cannot be combined with in_no_scope", "value_error");
        }

        if (options.Scope is { } named)
        {
            ValidateScopeId(named, "scope");
        }

        var filter = FilterParser.Parse(filters, ResourceKind.Session);
        var rows = options.Scope is null && !options.InNoScope
            ? await store.Sessions.ListAsync(workspaceId, filter, page, ct).ConfigureAwait(false)
            : await store.Scopes.FilterSessionsAsync(workspaceId, options.Scope, filter, page, ct).ConfigureAwait(false);
        var sessions = MapPage(rows, Map);
        if (!options.IncludeScopes)
        {
            return sessions;
        }

        var scopes = await store.Scopes
            .ListScopeNamesAsync(workspaceId, rows.Items.Select(session => session.Name).ToArray(), ct)
            .ConfigureAwait(false);
        return sessions with
        {
            Items = sessions.Items.Select(session => session with { Scopes = scopes.GetValueOrDefault(session.Id) ?? [] }).ToArray(),
        };
    }

    // The scopes a new or existing session is to join: created first, so a scope that cannot be made rejects the call
    // before the session changes. The cap is checked before that, so a call that would pass it changes nothing; the
    // store counts again at each join, under the session's lock.
    private async Task<IReadOnlyList<string>> EnsureScopesAsync(
        string workspaceId, string sessionId, IReadOnlyList<string>? scopes, CancellationToken ct)
    {
        if (scopes is null || scopes.Count == 0)
        {
            return [];
        }

        if (scopes.Count > MaxScopeSessions)
        {
            throw Invalid(["body", "scopes"], "At most 100 scopes are allowed.", "too_long");
        }

        var names = scopes.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var name in names)
        {
            ValidateScopeId(name, nameof(scopes));
        }

        var held = await store.Scopes.ListScopeNamesAsync(workspaceId, [sessionId], ct).ConfigureAwait(false);
        if (held.TryGetValue(sessionId, out var current)
            && current.Union(names, StringComparer.Ordinal).Count() > ScopeRecord.MaxScopesPerSession)
        {
            throw new NachosValidationException($"A session is in at most {ScopeRecord.MaxScopesPerSession} scopes.");
        }

        foreach (var name in names)
        {
            await store.Scopes.GetOrCreateAsync(workspaceId, name, null, ct).ConfigureAwait(false);
        }

        return names;
    }

    private static string[] ValidateMembership(
        string workspaceId, string scopeId, IReadOnlyList<string> sessionIds, CancellationToken ct)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ValidateScopeId(scopeId, "scope_id");
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (sessionIds.Count is < 1 or > MaxScopeSessions)
        {
            throw Invalid(["body", "session_ids"], "Between 1 and 100 sessions are allowed.", "value_error");
        }

        var sessions = sessionIds.ToArray();
        foreach (var session in sessions)
        {
            IdValidator.Validate(session, "session_ids");
        }

        return sessions;
    }

    private static void ValidateScopeId(string id, string paramName)
    {
        IdValidator.Validate(id, paramName);
        if (id.Length > ScopeRecord.MaxNameLength)
        {
            throw new NachosValidationException($"{paramName} must have at most {ScopeRecord.MaxNameLength} characters.");
        }
    }

    private static Scope Map(ScopeRecord row) => new(row.Name, row.CreatedAt, row.Metadata, row.SessionCount);
}
