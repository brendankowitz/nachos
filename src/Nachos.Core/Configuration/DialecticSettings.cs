namespace Nachos.Core.Configuration;

/// <summary>
/// Deployment settings of the dialectic chat (<c>Nachos:Dialectic</c>): its custom instructions, the reasoning levels and
/// the bounds on what one model call sends.
/// </summary>
public sealed class DialecticSettings
{
    /// <summary>
    /// Deployment-wide custom instructions for the dialectic agent; workspace and session configuration override them.
    /// Null leaves them unspecified.
    /// </summary>
    public string? CustomInstructions { get; set; }

    /// <summary>
    /// The most tokens of a session's recent messages a request that names a session adds to the model's input; 1 to
    /// 100,000.
    /// </summary>
    public int SessionHistoryTokens { get; set; } = 4_000;

    /// <summary>
    /// The most input tokens one model call may send, 10,000 to 1,000,000. It bounds Nachos's own measure
    /// (the token counter over the canonical rendering of everything sent), not the provider's tokenization or the
    /// framing a provider adds. Startup also requires it to reach the computed floor: the largest fixed request across
    /// every level and both session shapes (with and without a named session), plus twice
    /// <c>Nachos:Deriver:MaxCustomInstructionsTokens</c> and a 1,000-token reserve for the request's own text.
    /// </summary>
    public int MaxInputTokens { get; set; } = 32_000;

    /// <summary>
    /// The most tool calls of one model reply that run, 1 to 128. Further calls of that reply are answered with an error.
    /// </summary>
    public int MaxToolCallsPerRound { get; set; } = 16;

    /// <summary>The options of each reasoning level.</summary>
    public DialecticLevels Levels { get; set; } = new();
}
