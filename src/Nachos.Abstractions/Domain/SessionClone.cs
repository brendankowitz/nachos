namespace Nachos.Abstractions.Domain;

/// <summary>A request to clone a session, as <see cref="Stores.ISessionStore.CloneAsync"/> takes it.</summary>
/// <param name="SourceName">The session to copy.</param>
/// <param name="CloneName">The new session's name; it must not be in use.</param>
/// <param name="ThroughMessageId">The last message to copy, or null for every message.</param>
/// <param name="MaxMessages">The most messages one clone may copy.</param>
public sealed record SessionClone(string SourceName, string CloneName, string? ThroughMessageId, int MaxMessages)
{
    /// <summary>The idempotency record to store in the clone's transaction, or null for none.</summary>
    public SessionIdempotencyWrite? Idempotency { get; init; }
}

/// <summary>The idempotency record a clone stores with the session it creates.</summary>
/// <param name="RequestHash">Exactly 64 lowercase hex characters (a SHA-256 digest of the request).</param>
/// <param name="SerializeResponse">
/// Builds the response body from the new session. The store calls it inside the transaction, before commit. It must be
/// pure and must not re-enter any store.
/// </param>
/// <param name="Ttl">Added to the store's clock to produce <see cref="IdempotencyRecord.ExpiresAt"/>.</param>
public sealed record SessionIdempotencyWrite(
    string Key,
    string RequestHash,
    int ResponseStatus,
    Func<SessionRecord, string> SerializeResponse,
    TimeSpan Ttl)
{
    /// <summary>
    /// The <c>CreatedAt</c> of the source incarnation <see cref="RequestHash"/> is bound to, or null when it is not bound
    /// to one. When set, the clone checks it inside its transaction and throws <see cref="NotFoundException"/> if the
    /// source was deleted and recreated since.
    /// </summary>
    public DateTimeOffset? SessionCreatedAt { get; init; }
}
