namespace Nachos.Abstractions.Domain;

/// <summary>The outcome of a dream item (D30), derived from its stored status and error by <see cref="DreamOutcomes.Classify"/>.</summary>
public enum DreamOutcome
{
    Succeeded,
    PartiallySucceeded,
    Cancelled,
    Deleted,
    Failed,

    /// <summary>A completed item whose error is not one of the canonical texts.</summary>
    Unknown,
}
