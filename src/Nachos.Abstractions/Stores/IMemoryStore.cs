namespace Nachos.Abstractions.Stores;

/// <summary>
/// The storage boundary. Every provider must honour these rules, which <c>StoreContractTests</c> pins.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>
/// <b>Clock:</b> providers take a <see cref="TimeProvider"/> and compute every time-based value
/// (<c>CreatedAt</c>, <c>JoinedAt</c>, <c>LeftAt</c>, idempotency expiry) from it, never from a database clock.
/// </description></item>
/// <item><description>
/// <b>Case sensitivity:</b> workspace, peer and session names and message public ids compare case-sensitively
/// and ordinally.
/// </description></item>
/// <item><description>
/// <b>Thread safety:</b> one instance, and each of its sub-stores, must be safe for concurrent use by many callers.
/// An implementation therefore cannot share one non-thread-safe <c>DbContext</c> across calls; it uses a context
/// factory or a connection per operation.
/// </description></item>
/// <item><description>
/// <b>JSON isolation:</b> caller-supplied <see cref="System.Text.Json.Nodes.JsonObject"/> arguments pass through
/// <see cref="Nachos.Abstractions.Json.StrictJsonData.ToCanonical"/> on input, so a value outside the strict JSON-data
/// contract is rejected with <see cref="NachosValidationException"/> and nothing is stored; only the detached canonical
/// copy is kept. Every returned <see cref="System.Text.Json.Nodes.JsonObject"/> is a fresh deep clone (no parent), so
/// callers and stores never share instances. Null metadata or configuration on create is stored and returned as <c>{}</c>.
/// </description></item>
/// <item><description>
/// <b>Ordering:</b> workspace, peer and session lists are ordered by creation (<c>CreatedAt</c>, with insertion
/// order as the tiebreak) and <see cref="PageRequest.Reverse"/> flips that order. Message lists are ordered by
/// <c>Seq</c>.
/// </description></item>
/// </list>
/// </remarks>
public interface IMemoryStore
{
    /// <summary>Workspace storage.</summary>
    IWorkspaceStore Workspaces { get; }

    /// <summary>Peer storage.</summary>
    IPeerStore Peers { get; }

    /// <summary>Session and membership storage.</summary>
    ISessionStore Sessions { get; }

    /// <summary>Scopes and their member sessions.</summary>
    IScopeStore Scopes { get; }

    /// <summary>Message storage, including atomic idempotency-record writes.</summary>
    IMessageStore Messages { get; }

    /// <summary>Role grants that scope an object's access to workspaces.</summary>
    IGrantStore Grants { get; }

    /// <summary>Read access to stored idempotency records.</summary>
    IIdempotencyStore Idempotency { get; }

    /// <summary>Conclusion collections, including the fenced derivation commit.</summary>
    IConclusionStore Conclusions { get; }

    IPeerCardStore PeerCards { get; }

    IWorkQueue WorkQueue { get; }

    IEmbeddingStore Embeddings { get; }

    /// <summary>Session summaries, saved under a fenced lease.</summary>
    ISummaryStore Summaries { get; }

    /// <summary>Vector and lexical candidate retrieval over messages.</summary>
    IMessageSearch Search { get; }

    /// <summary>Deletion acceptance, the write barrier's lifecycle, and the deletion job's purge.</summary>
    IDeletionStore Deletion { get; }

    /// <summary>Dream scheduling, candidates, and the dream run's fenced transitions.</summary>
    IDreamStore Dreams { get; }

    /// <summary>
    /// True when <paramref name="exception"/>, thrown by an operation of this store, is a failure that retrying later
    /// can fix: a deadlock, a timeout, a dropped connection, or a database that is briefly unavailable or throttling.
    /// The background workers retry such a failure without charging it to the work.
    /// </summary>
    bool IsTransientFailure(Exception exception);

    /// <summary>
    /// True when <paramref name="exception"/> means the store could not be reached or answered for now: a transient failure
    /// (<see cref="IsTransientFailure"/>) or a failure to connect. Startup checks wait for such a failure to pass instead of
    /// failing the host; anything else (a missing table, a refused schema, a denied permission) is a configuration error.
    /// </summary>
    bool IsUnavailableFailure(Exception exception);
}