namespace Nachos.Abstractions.Domain;

/// <summary>A page of candidates; <paramref name="NextAfter"/> is the cursor of the next page, null on the last.</summary>
public sealed record DreamCandidatePage(IReadOnlyList<DreamCandidate> Items, long? NextAfter);
