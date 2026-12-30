namespace Nachos.Core.Dreaming;

/// <summary>
/// The card entries one dream run has staged for removal, for its two caps. An <c>omni</c> dream's specialists share one,
/// so both caps are per run.
/// </summary>
internal sealed class CardRemovalTally
{
    /// <summary>The removed entries each conclusion was listed as justifying.</summary>
    public Dictionary<string, HashSet<string>> ByConclusion { get; } = new(StringComparer.Ordinal);

    /// <summary>Every removed or changed entry, by its text.</summary>
    public HashSet<string> Entries { get; } = new(StringComparer.Ordinal);
}
