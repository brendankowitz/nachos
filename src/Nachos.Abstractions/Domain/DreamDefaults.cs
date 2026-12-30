namespace Nachos.Abstractions.Domain;

/// <summary>Fixed dream timings.</summary>
public static class DreamDefaults
{
    /// <summary>How long a card refresh enqueued by a deletion waits, so a burst of deletions coalesces into one.</summary>
    public static readonly TimeSpan DeletionRefreshDelay = TimeSpan.FromMinutes(5);

    /// <summary>The scheduler's wait after failed ticks grows from its scan interval up to this many times it (D36).</summary>
    public const int MaxTickBackoffFactor = 8;
}
