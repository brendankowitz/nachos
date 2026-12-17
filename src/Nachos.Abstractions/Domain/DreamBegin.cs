namespace Nachos.Abstractions.Domain;

/// <summary>
/// The start of a dream run. Exactly one of <paramref name="Snapshot"/> and <paramref name="Ended"/> is set:
/// <paramref name="Ended"/> means the store completed the item itself (cancelled or deleted) and nothing is to run.
/// </summary>
public sealed record DreamBegin(DreamRequest Request, DreamSnapshot? Snapshot, DreamOutcome? Ended);
