using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;

namespace Nachos.Abstractions.Stores;

/// <summary>
/// Conclusion storage. See <see cref="IMemoryStore"/> for the rules shared by all stores. A collection is the set of
/// conclusions one observer peer holds about one observed peer; it is created by its first write.
/// </summary>
/// <remarks>
/// <para>
/// <b>Tombstones.</b> <see cref="TombstoneAsync"/> hides a conclusion from every read and every dedup lookup at once,
/// together with every conclusion it leaves without a live source; <see cref="PurgeTombstonesAsync"/> removes them later.
/// </para>
/// <para>
/// <b>Vectors</b> are exactly <see cref="VectorSpace.Dimensions"/> long (any other length throws
/// <see cref="ArgumentException"/>) and compared by cosine distance, exactly (no approximate index). Conclusions
/// still waiting for their embedding are invisible to vector reads.
/// </para>
/// <para>
/// Every operation throws <see cref="NotFoundException"/> when the workspace does not exist, except
/// <see cref="PurgeTombstonesAsync"/>, which spans workspaces.
/// </para>
/// </remarks>
public interface IConclusionStore
{
    /// <summary>Returns the collection with its dream counters, or null if nothing was ever written to it.</summary>
    Task<CollectionRecord?> GetCollectionAsync(
        string workspaceName, string observerName, string observedName, CancellationToken ct);

    /// <summary>
    /// Dedup lookup: the oldest conclusion in the collection with this <paramref name="level"/> and exactly (ordinally)
    /// this <paramref name="content"/>, or null. Callers normalize content before inserting and before looking up.
    /// </summary>
    /// <param name="restrictToSession">When non-null, only conclusions of that session are considered.</param>
    Task<ConclusionRecord?> FindExactAsync(
        string workspaceName,
        string observerName,
        string observedName,
        ConclusionLevel level,
        string content,
        string? restrictToSession,
        CancellationToken ct);

    /// <summary>
    /// Dedup lookup: the conclusion in the collection with this <paramref name="level"/> nearest to
    /// <paramref name="vector"/>, if its distance is at most <paramref name="maxDistance"/>; ties go to the oldest. Null
    /// when there is none.
    /// </summary>
    /// <param name="level">Only conclusions of this level are candidates; the filter applies before the nearest is chosen.</param>
    /// <param name="restrictToSession">When non-null, only conclusions of that session are considered.</param>
    Task<ConclusionMatch?> FindNearestAsync(
        string workspaceName,
        string observerName,
        string observedName,
        ConclusionLevel level,
        ReadOnlyMemory<float> vector,
        double maxDistance,
        string? restrictToSession,
        CancellationToken ct);

    /// <summary>
    /// Lists the workspace's conclusions matching <paramref name="filter"/> (fields of
    /// <see cref="ResourceKind.Conclusion"/>) in <paramref name="order"/>.
    /// </summary>
    Task<Page<ConclusionRecord>> ListAsync(
        string workspaceName, FilterNode? filter, ConclusionOrder order, PageRequest page, CancellationToken ct);

    /// <summary>
    /// The <paramref name="topK"/> conclusions matching <paramref name="filter"/> nearest to <paramref name="vector"/>,
    /// nearest first (ties oldest first), leaving out any farther than <paramref name="maxDistance"/> when it is set.
    /// </summary>
    Task<IReadOnlyList<ConclusionMatch>> QueryAsync(
        string workspaceName,
        ReadOnlyMemory<float> vector,
        int topK,
        double? maxDistance,
        FilterNode? filter,
        CancellationToken ct);

    /// <summary>Looks the conclusion up by its case-sensitive public id; null when it is missing or tombstoned.</summary>
    Task<ConclusionRecord?> GetAsync(string workspaceName, string publicId, CancellationToken ct);

    /// <summary>
    /// Applies one derivation and completes its lease, in one transaction: checks that <paramref name="lease"/> is
    /// still held, inserts <see cref="DerivationChanges.Inserts"/>, adds the corroborations, applies the replacements
    /// (see <see cref="ConclusionReplacement"/> for how they count), updates the dream counters (<c>NewExplicitCount</c>
    /// += explicit inserts; <c>LastActivityAt</c> = now on every collection an insert, corroboration or replacement
    /// changed), marks the lease's items succeeded and releases the unit.
    /// </summary>
    /// <remarks>
    /// A corroboration naming a conclusion that is missing or tombstoned is skipped, so a concurrent delete wins: it adds
    /// no text. A replacement of one fails the whole commit instead, because it carries new text that skipping it would
    /// lose; the queue's retry derives the batch again over what is live. Any exception leaves everything unchanged,
    /// including the lease and its items.
    /// </remarks>
    /// <exception cref="ArgumentException">An item of the lease belongs to another workspace than the changes.</exception>
    /// <exception cref="LeaseLostException">
    /// The lease is no longer held, or an item it claimed has been cancelled since.
    /// </exception>
    /// <exception cref="NotFoundException">An insert names a peer or session that does not exist.</exception>
    /// <exception cref="ConflictException">A replaced conclusion is missing or tombstoned.</exception>
    Task CommitDerivationAsync(WorkLease lease, DerivationChanges changes, CancellationToken ct);

    /// <summary>
    /// Inserts conclusions created through the API, all or nothing and without deduplication. Each starts with
    /// <c>TimesDerived = 1</c> and a new public id; one without an embedding is pending.
    /// </summary>
    /// <exception cref="NotFoundException">A conclusion names a peer or session that does not exist.</exception>
    /// <exception cref="ConflictException">The workspace, or a session a conclusion names, is being deleted.</exception>
    Task<IReadOnlyList<ConclusionRecord>> InsertAsync(
        string workspaceName, IReadOnlyList<NewConclusion> conclusions, CancellationToken ct);

    /// <summary>
    /// Deletes the conclusion at the user's request: tombstones it, and makes it, everything a dream deleted in its pair with
    /// exactly its text, and everything derived from any of these impossible to restore. A missing conclusion is a no-op that
    /// enqueues nothing, and so is a tombstoned one that is not restorable, whose text no restorable one of the pair has, and
    /// that no entry of the pair's card or of a copy a dream run keeps cites.
    /// </summary>
    /// <remarks>
    /// One transaction, admitted as a write to the workspace: the conclusion is tombstoned, then every live conclusion left
    /// without a live source is tombstoned too, transitively (the support cascade), and one delayed
    /// (<see cref="DreamDefaults.DeletionRefreshDelay"/>) <c>card_refresh</c> with <see cref="DreamTrigger.Deletion"/> is
    /// enqueued for the conclusion's collection and each collection the cascade reached, deduplicated against pending
    /// dreams of the same unit. In the same transaction, every tombstone a dream left restorable that lists the conclusion as
    /// a source, transitively and in any collection, stops being restorable. So does every restorable one of its collection
    /// whose content is ordinally equal, at any level, with what derives from it; a live one with that content is left alone.
    /// The runs of every collection touched lose their copies of the card. A conclusion already deleted is treated the same
    /// way unless the call is a no-op; its deletion time does not change.
    /// </remarks>
    /// <exception cref="ConflictException">The workspace is being deleted.</exception>
    Task TombstoneAsync(string workspaceName, string publicId, CancellationToken ct);

    /// <summary>
    /// The reverse of <see cref="ConclusionRecord.SourceIds"/>: the live conclusions of the collection that cite any of
    /// <paramref name="sourcePublicIds"/>, ordered by insertion, at most <paramref name="limit"/>. Empty when no id is
    /// given or the collection was never written. Like every store read it applies no visibility; callers filter.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
        string workspaceName,
        string observerName,
        string observedName,
        IReadOnlyList<string> sourcePublicIds,
        int limit,
        CancellationToken ct);

    /// <summary>
    /// Deletes conclusions tombstoned at least <paramref name="retention"/> ago, in every workspace, except those a dream left
    /// restorable until later. A tombstone that lists one purged at the end of its restore window, transitively, stops being
    /// restorable.
    /// </summary>
    /// <returns>How many conclusions were deleted.</returns>
    Task<int> PurgeTombstonesAsync(TimeSpan retention, CancellationToken ct);
}
