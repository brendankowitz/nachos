namespace Nachos.Core.Dreaming;

/// <summary>
/// What one specialist run's mutation tools staged: validated changes held in memory until the run's one fenced commit. A
/// model's call reaches storage only through it.
/// </summary>
/// <remarks>Not thread-safe: the agent loop invokes one tool at a time.</remarks>
public sealed class DreamStagedChanges
{
    /// <summary>The whole card the run proposes, or null when no tool changed it.</summary>
    public IReadOnlyList<string>? CardEntries { get; private set; }

    /// <summary>Replaces the staged card with <paramref name="entries"/>; a later call replaces it again.</summary>
    /// <exception cref="ArgumentException"><paramref name="entries"/> breaks <see cref="PeerCardPolicy"/>.</exception>
    public void SetCard(IReadOnlyList<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (PeerCardPolicy.Validate(entries) is { } reason)
        {
            throw new ArgumentException($"The card breaks the peer card policy: {reason}", nameof(entries));
        }

        CardEntries = [.. entries];
    }
}
