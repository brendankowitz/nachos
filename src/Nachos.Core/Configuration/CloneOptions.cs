namespace Nachos.Core.Configuration;

/// <summary>Session cloning, bound from <c>Nachos:Clone</c>.</summary>
public sealed class CloneOptions
{
    /// <summary>
    /// The most messages one clone may copy. The clone is one transaction, and appends and membership changes on the
    /// source session wait for it, so a higher limit makes that wait longer.
    /// </summary>
    public int MaxMessages { get; set; } = 10_000;

    /// <summary>The highest <see cref="MaxMessages"/> that is accepted.</summary>
    public const int MaxMessagesCeiling = 1_000_000;
}
