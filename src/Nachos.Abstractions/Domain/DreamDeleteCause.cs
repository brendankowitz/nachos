namespace Nachos.Abstractions.Domain;

/// <summary>Why a dream run deleted a conclusion. The values are stored.</summary>
public enum DreamDeleteCause
{
    /// <summary>A newer conclusion replaces it.</summary>
    Outdated = 0,

    /// <summary>A newer conclusion says the same, better.</summary>
    Superseded = 1,

    /// <summary>The support cascade of the run's deletions left it without a live source.</summary>
    Unsupported = 2,
}
