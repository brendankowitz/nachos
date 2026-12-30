namespace Nachos.Core.Dialectic;

/// <summary>How much reasoning a chat request may spend: its wire name selects the model profile, round cap and tools.</summary>
public enum ReasoningLevel
{
    Minimal,
    Low,
    Medium,
    High,
    Max,
}

public static class ReasoningLevels
{
    /// <summary>The level named <paramref name="name"/> exactly, or null when it is not one of the five wire names.</summary>
    public static ReasoningLevel? Parse(string? name) => name switch
    {
        "minimal" => ReasoningLevel.Minimal,
        "low" => ReasoningLevel.Low,
        "medium" => ReasoningLevel.Medium,
        "high" => ReasoningLevel.High,
        "max" => ReasoningLevel.Max,
        _ => null,
    };

    /// <summary>The wire name of <paramref name="level"/>.</summary>
    public static string Name(ReasoningLevel level) => level switch
    {
        ReasoningLevel.Minimal => "minimal",
        ReasoningLevel.Low => "low",
        ReasoningLevel.Medium => "medium",
        ReasoningLevel.High => "high",
        ReasoningLevel.Max => "max",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Not a reasoning level."),
    };
}
