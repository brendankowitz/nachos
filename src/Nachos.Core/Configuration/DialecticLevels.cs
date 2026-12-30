using Nachos.Core.Dialectic;

namespace Nachos.Core.Configuration;

/// <summary>
/// The options of the five dialectic reasoning levels. A class with one property per level rather than a dictionary,
/// because the options reference cannot render a dictionary.
/// </summary>
public sealed class DialecticLevels
{
    /// <summary>The <c>minimal</c> level: one tool round and the two search tools.</summary>
    public DialecticLevelOptions Minimal { get; set; } = new() { MaxToolIterations = 1 };

    /// <summary>The <c>low</c> level, which a request uses when it names no level.</summary>
    public DialecticLevelOptions Low { get; set; } = new() { MaxToolIterations = 5 };

    /// <summary>The <c>medium</c> level.</summary>
    public DialecticLevelOptions Medium { get; set; } = new() { MaxToolIterations = 2 };

    /// <summary>The <c>high</c> level.</summary>
    public DialecticLevelOptions High { get; set; } = new() { MaxToolIterations = 4 };

    /// <summary>The <c>max</c> level.</summary>
    public DialecticLevelOptions Max { get; set; } = new() { MaxToolIterations = 10 };

    /// <summary>The options of <paramref name="level"/>.</summary>
    public DialecticLevelOptions For(ReasoningLevel level) => level switch
    {
        ReasoningLevel.Minimal => Minimal,
        ReasoningLevel.Low => Low,
        ReasoningLevel.Medium => Medium,
        ReasoningLevel.High => High,
        ReasoningLevel.Max => Max,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Not a reasoning level."),
    };
}
