namespace Nachos.Abstractions.Domain;

/// <summary>
/// How a cancelled dream ended: <see cref="DreamOutcome.Cancelled"/>, or <see cref="DreamOutcome.Deleted"/> when its resource
/// is being deleted. <paramref name="CardCleared"/> is true when it was a card refresh that covered a deletion, so the
/// card's entries that had lost evidence were removed and one fresh refresh queued.
/// </summary>
public sealed record DreamCancelResult(DreamOutcome Outcome, bool CardCleared);
