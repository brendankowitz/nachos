namespace Nachos.Abstractions.Domain;

/// <summary>
/// A dream run and the conclusions it marked that are still stored, live or tombstoned, in creation order. Ids only: a
/// tombstoned conclusion's text stays hidden here as everywhere.
/// </summary>
public sealed record DreamRunDetail(
    DreamRunRecord Run, IReadOnlyList<DreamRunCreation> Created, IReadOnlyList<DreamRunDeletion> Deleted);

/// <summary>A conclusion the run created.</summary>
public sealed record DreamRunCreation(string ConclusionId, string ObserverName, string ObservedName);

/// <summary>
/// A conclusion the run deleted. One the support cascade took can belong to another pair than the run's.
/// </summary>
/// <param name="ConclusionId">The conclusion deleted.</param>
/// <param name="ObserverName">The conclusion's own observer.</param>
/// <param name="ObservedName">The conclusion's own observed peer.</param>
/// <param name="ReplacedById">The conclusion that replaced it; null for a cascaded one, or when that one is no longer stored.</param>
/// <param name="Cause">Why it was deleted; null when the dream gave no reason.</param>
public sealed record DreamRunDeletion(
    string ConclusionId, string ObserverName, string ObservedName, string? ReplacedById, DreamDeleteCause? Cause);
