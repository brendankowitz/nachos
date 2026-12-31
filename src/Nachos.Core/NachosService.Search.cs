using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Memory;

namespace Nachos.Core;

/// <summary>
/// The M3 message search routes (<c>W/search</c>, <c>S/search</c>, <c>P/search</c>). A session or peer that does not
/// exist matches nothing; a missing workspace is a 404, except that a blank query returns no messages without reading.
/// </summary>
public sealed partial class NachosService
{
    /// <summary>Searches every session of the workspace.</summary>
    /// <exception cref="RequestValidationException"><c>query</c> is missing or <c>limit</c> is out of bounds.</exception>
    /// <exception cref="NotFoundException">The named scope does not exist.</exception>
    public async Task<IReadOnlyList<Message>> SearchWorkspaceAsync(
        string workspaceId, WorkspaceMessageSearchOptions options, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"));
        ArgumentNullException.ThrowIfNull(options);
        var policy = VisibilityPolicy.Unrestricted;
        if (options.Scope is { } named)
        {
            var selection = ScopeSelection.One(named);
            ScopeSelection.Excludes(options.Filters is not null, "body", "filters");
            policy = (await ScopeViewResolver.ResolveAsync(store, workspaceId, selection, ct).ConfigureAwait(false)).Policy;
        }

        return await SearchAsync(workspaceId, new MessageSearchScope.Workspace(), options.Query, options.Limit, options.Filters,
            policy, ct).ConfigureAwait(false);
    }

    /// <summary>Searches one session's messages.</summary>
    /// <exception cref="RequestValidationException"><c>query</c> is missing or <c>limit</c> is out of bounds.</exception>
    public async Task<IReadOnlyList<Message>> SearchSessionAsync(
        string workspaceId, string sessionId, MessageSearchOptions options, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"), (sessionId, "session_id"));
        ArgumentNullException.ThrowIfNull(options);
        return await SearchAsync(workspaceId, new MessageSearchScope.Session(sessionId), options.Query, options.Limit,
            options.Filters, VisibilityPolicy.Create([sessionId]), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches the messages the peer could have seen: those of its sessions sent while it was a member
    /// (<see cref="MessageSearchScope.PeerPerspective"/>).
    /// </summary>
    /// <exception cref="RequestValidationException"><c>query</c> is missing or <c>limit</c> is out of bounds.</exception>
    public async Task<IReadOnlyList<Message>> SearchPeerAsync(
        string workspaceId, string peerId, MessageSearchOptions options, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"), (peerId, "peer_id"));
        ArgumentNullException.ThrowIfNull(options);
        return await SearchAsync(workspaceId, new MessageSearchScope.PeerPerspective(peerId), options.Query, options.Limit,
            options.Filters, VisibilityPolicy.Unrestricted, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<Message>> SearchAsync(string workspaceId, MessageSearchScope scope, string? query,
        int limit, JsonObject? filters, VisibilityPolicy policy, CancellationToken ct)
    {
        if (query is null)
        {
            throw Invalid(["body", "query"], "Input should be a valid string", "string_type");
        }

        CheckQueryLength(query, "body", "query");
        CheckCount(limit, "body", "limit");
        var filter = FilterParser.Parse(filters, ResourceKind.Message);
        var found = await search.SearchAsync(new MessageSearchRequest(workspaceId, scope, filter), query, limit, policy, ct)
            .ConfigureAwait(false);
        return [.. found.Select(Map)];
    }
}
