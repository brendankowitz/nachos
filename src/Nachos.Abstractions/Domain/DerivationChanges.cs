namespace Nachos.Abstractions.Domain;

/// <summary>
/// Every write of one derivation, applied atomically by <see cref="Stores.IConclusionStore.CommitDerivationAsync"/>.
/// The collections' dream counters are derived from these writes by the store.
/// </summary>
/// <param name="WorkspaceName">
/// The workspace written to; every item of the committing lease, a dream's included (dreams are enqueued work items), must
/// belong to it.
/// </param>
/// <param name="Inserts">New conclusions, in any collection of the workspace.</param>
/// <param name="Corroborations">
/// Public ids of conclusions that were derived again; each occurrence adds one to <c>TimesDerived</c>.
/// </param>
/// <param name="Replacements">Content replacements.</param>
/// <param name="CorroborationSources">
/// Optional message ids that re-derived a corroborated conclusion, by its public id. The store merges them into the
/// conclusion's <c>internal_metadata.source_message_ids</c> as an ordered, de-duplicated union (the ids already there
/// first), in the same commit that bumps <c>TimesDerived</c>. An id that is not also in <see cref="Corroborations"/>, or
/// names a missing or tombstoned conclusion, is ignored.
/// </param>
public sealed record DerivationChanges(
    string WorkspaceName,
    IReadOnlyList<NewConclusion> Inserts,
    IReadOnlyList<string> Corroborations,
    IReadOnlyList<ConclusionReplacement> Replacements,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? CorroborationSources = null);
