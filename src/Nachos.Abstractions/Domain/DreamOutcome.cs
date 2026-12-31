namespace Nachos.Abstractions.Domain;

/// <summary>The outcome of a dream item (D30), derived from its stored status and error by <see cref="DreamOutcomes.Classify"/>. The values are stored with a dream run.</summary>
public enum DreamOutcome
{
    Succeeded = 0,
    PartiallySucceeded = 1,
    Cancelled = 2,
    Deleted = 3,
    Failed = 4,

    /// <summary>A completed item whose error is not one of the canonical texts.</summary>
    Unknown = 5,
}
