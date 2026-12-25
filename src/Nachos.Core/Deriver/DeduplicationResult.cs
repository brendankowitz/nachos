using Nachos.Abstractions.Domain;

namespace Nachos.Core.Deriver;

/// <summary>
/// What one batch of facts does to one collection. A conclusion id appears at most once across
/// <see cref="Corroborations"/> and <see cref="Replacements"/>, so one batch counts as one re-derivation of it.
/// </summary>
public sealed record DeduplicationResult(
    IReadOnlyList<DerivedFact> Inserts,
    IReadOnlyList<Corroboration> Corroborations,
    IReadOnlyList<ConclusionReplacement> Replacements);

/// <summary>
/// An existing conclusion the batch derived again, and the source message ids of every fact that matched it: in the
/// order of those facts, each fact's ids in message order, ordinally de-duplicated.
/// </summary>
public sealed record Corroboration(string ConclusionId, IReadOnlyList<string> SourceMessageIds);
