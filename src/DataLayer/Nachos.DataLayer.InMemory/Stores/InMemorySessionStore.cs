using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory.Stores;

internal sealed class InMemorySessionStore(InMemoryState state) : ISessionStore
{
    public Task<SessionRecord> GetOrCreateAsync(
        string workspaceName,
        string name,
        JsonObject? metadata,
        JsonObject? configuration,
        IReadOnlyDictionary<string, SessionPeerConfig>? peers,
        CancellationToken ct) =>
        state.Run(
            () =>
            {
                var ownedMetadata = JsonCopy.Own(metadata, "metadata");
                var ownedConfiguration = JsonCopy.Own(configuration, "configuration");
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    workspace.RequireNotDeleting();
                    var now = state.Clock.GetUtcNow();
                    if (!workspace.Sessions.TryGetValue(name, out var session))
                    {
                        var record = new SessionRecord(
                            workspaceName, name, LifecycleState.Active, ownedMetadata, ownedConfiguration, now);
                        session = new SessionEntry(record, state.NextOrder());
                        workspace.Sessions.Add(name, session);
                    }

                    session.RequireNotDeleting();

                    if (peers is not null)
                    {
                        ActivatePeers(workspace, session, peers, now);
                    }

                    return JsonCopy.Out(session.Record);
                }
            },
            ct);

    public Task<SessionRecord> CloneAsync(string workspaceName, SessionClone clone, CancellationToken ct) =>
        state.Run(
            () =>
            {
                ArgumentNullException.ThrowIfNull(clone);
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var source = workspace.RequireWritableSession(clone.SourceName);
                    var now = state.Clock.GetUtcNow();
                    var idempotency = clone.Idempotency;
                    if (idempotency?.SessionCreatedAt is { } incarnation && incarnation != source.Record.CreatedAt)
                    {
                        throw new NotFoundException($"Session '{clone.SourceName}' not found in workspace '{workspaceName}'.");
                    }

                    if (idempotency is not null
                        && workspace.Idempotency.TryGetValue(idempotency.Key, out var existing)
                        && existing.ExpiresAt > now)
                    {
                        throw new IdempotencyDuplicateException(idempotency.Key);
                    }

                    var through = clone.ThroughMessageId is not { } messageId
                        ? source.LastSeq
                        : source.FindMessage(messageId)?.Seq ?? throw new NotFoundException(
                            $"Message '{messageId}' not found in session '{clone.SourceName}' of workspace '{workspaceName}'.");
                    if (through > clone.MaxMessages)
                    {
                        throw SessionCloneLimit.Exceeded(clone.MaxMessages);
                    }

                    if (workspace.Sessions.ContainsKey(clone.CloneName))
                    {
                        throw new ConflictException($"Session '{clone.CloneName}' already exists in workspace '{workspaceName}'.");
                    }

                    var copy = Copy(source, clone.CloneName, through, now);
                    var record = JsonCopy.Out(copy.Record);
                    var stored = idempotency is null
                        ? null
                        : new IdempotencyRecord(
                            idempotency.Key,
                            idempotency.RequestHash,
                            idempotency.ResponseStatus,
                            state.SerializeResponseGuard.Invoke(idempotency.SerializeResponse, JsonCopy.Out(copy.Record)),
                            now + idempotency.Ttl);

                    workspace.Sessions.Add(clone.CloneName, copy);
                    if (stored is not null)
                    {
                        workspace.Idempotency[stored.Key] = stored;
                    }

                    return record;
                }
            },
            ct);

    /// <summary>A new session holding the source's messages through <paramref name="through"/>, chunks and memberships.</summary>
    private SessionEntry Copy(SessionEntry source, string name, long through, DateTimeOffset now)
    {
        var record = JsonCopy.Out(source.Record) with { Name = name, State = LifecycleState.Active, CreatedAt = now };
        var copy = new SessionEntry(record, state.NextOrder());
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in source.Messages.Take((int)through))
        {
            var id = PublicId.New();
            ids.Add(message.PublicId, id);
            copy.AppendMessage(JsonCopy.Out(message) with { PublicId = id, SessionName = name }, state.NextOrder());
        }

        foreach (var chunk in source.Chunks.Values.OrderBy(chunk => chunk.Order))
        {
            if (ids.TryGetValue(chunk.MessageId, out var id))
            {
                // One that still waits for its vector queues behind what was waiting before the clone.
                copy.Chunks[(id, chunk.ChunkIndex)] = chunk with
                {
                    MessageId = id,
                    CreatedAt = chunk.State == EmbeddingState.Synced ? chunk.CreatedAt : now,
                    Order = state.NextOrder(),
                };
            }
        }

        foreach (var (peerName, member) in source.Members)
        {
            copy.Members[peerName] = member.CutAt(through + 1);
        }

        return copy;
    }

    public Task<SessionRecord?> GetAsync(string workspaceName, string name, CancellationToken ct) =>
        state.Run(
            () =>
            {
                if (state.FindWorkspace(workspaceName) is not { } workspace)
                {
                    return null;
                }

                lock (workspace.Gate)
                {
                    return workspace.Sessions.TryGetValue(name, out var session) ? JsonCopy.Out(session.Record) : null;
                }
            },
            ct);

    public Task<SessionRecord> UpdateAsync(
        string workspaceName, string name, JsonObject? metadata, JsonObject? configuration, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var newMetadata = JsonCopy.OwnOptional(metadata, "metadata");
                var newConfiguration = JsonCopy.OwnOptional(configuration, "configuration");
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var session = workspace.RequireWritableSession(name);
                    session.Record = session.Record with
                    {
                        Metadata = newMetadata ?? session.Record.Metadata,
                        Configuration = newConfiguration ?? session.Record.Configuration,
                    };
                    return JsonCopy.Out(session.Record);
                }
            },
            ct);

    public Task<Page<SessionRecord>> ListAsync(
        string workspaceName, FilterNode? filter, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                var prepared = InMemoryFilterEvaluator.Prepare(filter);
                lock (workspace.Gate)
                {
                    var rows = workspace.Sessions.Values
                        .Where(session => session.Matches(prepared))
                        .OrderBy(session => session.Record.CreatedAt)
                        .ThenBy(session => session.Order);
                    return Paging.ToPage(rows, page, session => JsonCopy.Out(session.Record));
                }
            },
            ct);

    public Task AddPeersAsync(
        string workspaceName,
        string sessionName,
        IReadOnlyDictionary<string, SessionPeerConfig> peers,
        CancellationToken ct) =>
        state.Run(
            () => WithSession(workspaceName, sessionName, (workspace, session, now) =>
                ActivatePeers(workspace, session, peers, now)),
            ct);

    public Task SetPeersAsync(
        string workspaceName,
        string sessionName,
        IReadOnlyDictionary<string, SessionPeerConfig> peers,
        CancellationToken ct) =>
        state.Run(
            () => WithSession(workspaceName, sessionName, (workspace, session, now) =>
            {
                // Ordinal, whatever comparer the caller's dictionary uses.
                var listed = peers.Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var unlisted in session.ActiveMemberNames.Where(name => !listed.Contains(name)).ToList())
                {
                    session.Leave(unlisted);
                }

                ActivatePeers(workspace, session, peers, now);
            }),
            ct);

    public Task RemovePeersAsync(
        string workspaceName, string sessionName, IReadOnlyList<string> peerNames, CancellationToken ct) =>
        state.Run(
            () => WithSession(workspaceName, sessionName, (_, session, _) =>
            {
                foreach (var peerName in peerNames)
                {
                    session.Leave(peerName);
                }
            }),
            ct);

    public Task<Page<PeerRecord>> ListPeersAsync(
        string workspaceName, string sessionName, PageRequest page, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    var rows = workspace.RequireSession(sessionName).ActiveMemberNames
                        .Select(name => workspace.Peers[name])
                        .OrderBy(peer => peer.Record.CreatedAt)
                        .ThenBy(peer => peer.Order);
                    return Paging.ToPage(rows, page, peer => JsonCopy.Out(peer.Record));
                }
            },
            ct);

    public Task<SessionPeerConfig> GetPeerConfigAsync(
        string workspaceName, string sessionName, string peerName, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    return RequireActiveMember(workspace.RequireSession(sessionName), peerName).Config;
                }
            },
            ct);

    public Task SetPeerConfigAsync(
        string workspaceName, string sessionName, string peerName, SessionPeerConfig config, CancellationToken ct) =>
        state.Run(
            () => WithSession(workspaceName, sessionName, (_, session, _) =>
                session.Members[peerName] = RequireActiveMember(session, peerName) with { Config = config }),
            ct);

    public Task<bool> IsActiveMemberAsync(
        string workspaceName, string sessionName, string peerName, CancellationToken ct) =>
        state.Run(
            () =>
            {
                var workspace = state.RequireWorkspace(workspaceName);
                lock (workspace.Gate)
                {
                    return workspace.RequireSession(sessionName).IsActiveMember(peerName);
                }
            },
            ct);

    /// <summary>Runs a mutation on an existing session, admitted by the write barrier, under its workspace's gate.</summary>
    private void WithSession(
        string workspaceName, string sessionName, Action<WorkspaceEntry, SessionEntry, DateTimeOffset> mutate)
    {
        var workspace = state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            mutate(workspace, workspace.RequireWritableSession(sessionName), state.Clock.GetUtcNow());
        }
    }

    /// <summary>Creates missing peers and makes each listed peer an active member with its given config.</summary>
    private void ActivatePeers(
        WorkspaceEntry workspace,
        SessionEntry session,
        IReadOnlyDictionary<string, SessionPeerConfig> peers,
        DateTimeOffset now)
    {
        foreach (var (peerName, config) in peers)
        {
            workspace.GetOrAddPeer(peerName, now, state.NextOrder);
            session.Activate(peerName, config);
        }
    }

    private static Membership RequireActiveMember(SessionEntry session, string peerName) =>
        session.Members.GetValueOrDefault(peerName) is { IsActive: true } membership
            ? membership
            : throw new NotFoundException($"Peer '{peerName}' is not an active member of session '{session.Record.Name}'.");
}
