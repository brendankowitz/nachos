using System.Text.Json.Nodes;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.DataLayer.InMemory.Storage;

namespace Nachos.DataLayer.InMemory;

/// <summary>
/// Test-only seeding: stores rows exactly as given, including the values the public store interfaces always derive
/// (<c>CreatedAt</c>, an inactive lifecycle, message public ids, former memberships). Reached via InternalsVisibleTo.
/// </summary>
/// <remarks>
/// Each call inserts one new row and throws if it already exists or its parent is missing. Membership and message
/// calls must name peers that were seeded first; messages of one session are appended in call order, which fixes
/// their <c>Seq</c>. Join and leave times come from the store's clock. Like every entry point, each call rejects a
/// call from inside a <see cref="IdempotencyWrite.SerializeResponse"/> callback.
/// </remarks>
public sealed partial class InMemoryMemoryStore
{
    internal void SeedWorkspace(string name, DateTimeOffset createdAt, JsonObject metadata)
    {
        RejectSerializeResponseReentry();
        lock (_state.Gate)
        {
            var record = new WorkspaceRecord(name, JsonCopy.Own(metadata, "metadata"), new JsonObject(), LifecycleState.Active, createdAt);
            _state.Workspaces.Add(name, new WorkspaceEntry(record, _state.NextOrder()));
        }
    }

    internal void SeedPeer(string workspaceName, string name, DateTimeOffset createdAt, JsonObject metadata)
    {
        RejectSerializeResponseReentry();
        var workspace = _state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            var record = new PeerRecord(workspaceName, name, JsonCopy.Own(metadata, "metadata"), new JsonObject(), IsInternal: false, createdAt);
            workspace.Peers.Add(name, new PeerEntry(record, _state.NextOrder()));
        }
    }

    internal void SeedSession(string workspaceName, string name, DateTimeOffset createdAt, bool isActive, JsonObject metadata)
    {
        RejectSerializeResponseReentry();
        var workspace = _state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            var state = isActive ? LifecycleState.Active : LifecycleState.Inactive;
            var record = new SessionRecord(workspaceName, name, state, JsonCopy.Own(metadata, "metadata"), new JsonObject(), createdAt);
            workspace.Sessions.Add(name, new SessionEntry(record, _state.NextOrder()));
        }
    }

    /// <param name="active">False seeds a former member: it joined and has since left.</param>
    internal void SeedMember(string workspaceName, string sessionName, string peerName, bool active)
    {
        RejectSerializeResponseReentry();
        var workspace = _state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            var session = workspace.RequireSession(sessionName);
            workspace.RequirePeer(peerName);
            session.Members.Add(
                peerName,
                active ? Membership.From(new SessionPeerConfig(), session.LastSeq + 1) : Membership.Former(new SessionPeerConfig()));
        }
    }

    internal void SeedMessage(
        string workspaceName,
        string sessionName,
        string publicId,
        string peerName,
        string content,
        int tokenCount,
        DateTimeOffset createdAt,
        JsonObject metadata)
    {
        RejectSerializeResponseReentry();
        var workspace = _state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            var session = workspace.RequireSession(sessionName);
            workspace.RequirePeer(peerName);
            session.AppendMessage(new MessageRecord(
                publicId,
                workspaceName,
                sessionName,
                peerName,
                session.LastSeq + 1,
                content,
                tokenCount,
                JsonCopy.Own(metadata, "metadata"),
                createdAt),
                _state.NextOrder());
        }
    }

    /// <summary>Seeds a pending explicit conclusion, creating its collection; the peers and session must be seeded first.</summary>
    internal void SeedConclusion(
        string workspaceName,
        string publicId,
        string observerName,
        string observedName,
        string? sessionName,
        string content,
        DateTimeOffset createdAt)
    {
        RejectSerializeResponseReentry();
        var workspace = _state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            workspace.RequirePeer(observerName);
            workspace.RequirePeer(observedName);
            workspace.RequireSessionExists(sessionName);
            workspace.GetOrAddCollection(observerName, observedName, createdAt);
            var record = new ConclusionRecord(
                publicId, workspaceName, observerName, observedName, sessionName, ConclusionLevel.Explicit, content, 1, [], new JsonObject(), createdAt);
            workspace.Conclusions.Add(publicId, new StoredConclusion(record, null, EmbeddingState.Pending, null, _state.NextOrder()));
        }
    }

    /// <summary>
    /// Appends <paramref name="sourceId"/> to the sources of conclusion <paramref name="derivedId"/>, as stored: no public
    /// operation can cite a conclusion created later, so this is how a test stores a source cycle. Both must exist.
    /// </summary>
    internal void SeedConclusionSource(string workspaceName, string derivedId, string sourceId)
    {
        RejectSerializeResponseReentry();
        var workspace = _state.RequireWorkspace(workspaceName);
        lock (workspace.Gate)
        {
            if (!workspace.Conclusions.ContainsKey(sourceId))
            {
                throw new KeyNotFoundException($"No conclusion '{sourceId}' in workspace '{workspaceName}'.");
            }

            var derived = workspace.Conclusions[derivedId];
            workspace.Conclusions[derivedId] = derived with { Record = derived.Record with { SourceIds = [.. derived.Record.SourceIds, sourceId] } };
        }
    }

    /// <summary>
    /// Every dream item of every workspace, in id order, as stored: for tests that inspect the persisted payload (D23, E4).
    /// <see cref="DreamItemRow.Status"/> is the stored code (0 pending, 1 waiting for a retry, 2 succeeded, 3 dead-lettered).
    /// </summary>
    internal IReadOnlyList<DreamItemRow> ReadDreamItems()
    {
        RejectSerializeResponseReentry();
        lock (_state.Queue.Gate)
        {
            return
            [
                .. _state.Queue.DreamItems().Select(item => new DreamItemRow(
                    item.WorkUnitKey, item.Payload.ToJsonString(), (int)item.Status, item.Error, item.AvailableAt, item.SessionName)),
            ];
        }
    }

    /// <summary>
    /// Makes every open dream item name <paramref name="observerName"/> in its payload, for tests of an item that no
    /// producer queues.
    /// </summary>
    internal void RetargetOpenDreamItems(string observerName)
    {
        RejectSerializeResponseReentry();
        lock (_state.Queue.Gate)
        {
            foreach (var item in _state.Queue.DreamItems().Where(item => item.IsOpen))
            {
                item.Payload["observer"] = observerName;
            }
        }
    }

    /// <summary>A stored dream item: its unit, payload JSON text, status code, error, availability and session.</summary>
    internal sealed record DreamItemRow(
        string WorkUnitKey, string Payload, int Status, string? Error, DateTimeOffset AvailableAt, string? SessionName);

    /// <summary>Every conclusion the workspace stores, tombstones included, with what no public read shows: for tests.</summary>
    internal IReadOnlyList<StoredConclusionRow> ReadStoredConclusions(string workspaceName)
    {
        RejectSerializeResponseReentry();
        if (_state.FindWorkspace(workspaceName) is not { } workspace)
        {
            return [];
        }

        lock (workspace.Gate)
        {
            return
            [
                .. workspace.Conclusions.Values.OrderBy(c => c.Order).Select(c => new StoredConclusionRow(
                    c.Record.PublicId, c.DeletedAt, c.RestorableUntil, c.Embedding is not null,
                    c.DreamCreatedRunId is not null || c.DreamDeletion is not null)),
            ];
        }
    }

    /// <summary>A stored conclusion: whether it is a tombstone, until when restorable, and whether it has a vector or a dream's mark.</summary>
    internal sealed record StoredConclusionRow(
        string Id, DateTimeOffset? DeletedAt, DateTimeOffset? RestorableUntil, bool HasEmbedding, bool Marked);

    private void RejectSerializeResponseReentry()
    {
        if (_state.SerializeResponseGuard.Reject() is { } rejection)
        {
            throw rejection;
        }
    }
}
