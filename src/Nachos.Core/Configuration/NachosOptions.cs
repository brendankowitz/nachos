using Microsoft.Extensions.Options;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;

namespace Nachos.Core.Configuration;

/// <summary>
/// Deployment defaults for M1 resource configuration. Unspecified nullable flags and strings stay null;
/// the public contract does not define an enabled/disabled default for them.
/// </summary>
public sealed class NachosOptions
{
    public ReasoningConfiguration Reasoning { get; set; } = new();

    public PeerCardConfiguration PeerCard { get; set; } = new();

    public SummaryOptions Summary { get; set; } = new();

    public DreamConfiguration Dream { get; set; } = new();

    public DialecticSettings Dialectic { get; set; } = new();

    public string? CustomInstructions { get; set; }

    public DeriverOptions Deriver { get; set; } = new();

    public SearchOptions Search { get; set; } = new();

    public CloneOptions Clone { get; set; } = new();

    /// <exception cref="OptionsValidationException">A value is out of range; the message lists every one.</exception>
    internal void Validate()
    {
        if (ValidationErrors() is { Count: > 0 } errors)
        {
            throw new OptionsValidationException(Microsoft.Extensions.Options.Options.DefaultName,
                typeof(NachosOptions), errors);
        }
    }

    /// <summary>Every out-of-range value, as a message naming its setting; empty when the options are valid.</summary>
    internal IReadOnlyList<string> ValidationErrors()
    {
        List<string> errors = [];
        if (Summary is null)
        {
            errors.Add("Summary is required.");
        }
        else
        {
            if (Summary.MessagesPerShort < 10)
            {
                errors.Add("Summary.MessagesPerShort must be at least 10.");
            }

            if (Summary.MessagesPerLong < 20)
            {
                errors.Add("Summary.MessagesPerLong must be at least 20.");
            }

            if (Summary.MaxTokensShort < 1 || Summary.MaxTokensLong < 1)
            {
                errors.Add("Summary token budgets must be positive.");
            }

            if (Summary.MaxInputTokens < 1)
            {
                errors.Add("Summary.MaxInputTokens must be positive.");
            }
        }

        if (Search is null)
        {
            errors.Add("Search is required.");
        }
        else if (Search.MaxVectorCandidates < 1)
        {
            errors.Add("Search.MaxVectorCandidates must be at least 1, or empty to compare every chunk.");
        }

        if (Clone is null || Clone.MaxMessages < 1 || Clone.MaxMessages > CloneOptions.MaxMessagesCeiling)
        {
            errors.Add($"Clone.MaxMessages must be from 1 to {CloneOptions.MaxMessagesCeiling}.");
        }

        if (Deriver is null)
        {
            errors.Add("Deriver is required.");
        }
        else
        {
            if (Deriver.MaxCustomInstructionsTokens < 1)
            {
                errors.Add("Deriver.MaxCustomInstructionsTokens must be positive.");
            }

            if (Deriver.EligibilityTokens < 0 || Deriver.BatchTokenTarget < 0 || Deriver.MaxAge < TimeSpan.Zero)
            {
                errors.Add("Deriver.EligibilityTokens, Deriver.BatchTokenTarget and Deriver.MaxAge must not be negative.");
            }

            if (Deriver.MaxInputTokens < 1)
            {
                errors.Add("Deriver.MaxInputTokens must be positive.");
            }

            if (Deriver.DedupMaxDistance is < 0 or > 2 || double.IsNaN(Deriver.DedupMaxDistance))
            {
                errors.Add("Deriver.DedupMaxDistance must be a cosine distance between 0 and 2.");
            }

            if (Deriver.MaxAttempts < 1)
            {
                errors.Add("Deriver.MaxAttempts must be positive.");
            }

            if (Deriver.LeaseDuration <= TimeSpan.Zero)
            {
                errors.Add("Deriver.LeaseDuration must be positive.");
            }
        }

        AddDialecticErrors(errors);
        return errors;
    }

    private void AddDialecticErrors(List<string> errors)
    {
        if (Dialectic is null)
        {
            errors.Add("Dialectic and Dialectic.Levels are required.");
            return;
        }

        if (Dialectic.SessionHistoryTokens is < 1 or > 100_000)
        {
            errors.Add("Dialectic.SessionHistoryTokens must be between 1 and 100,000.");
        }

        if (Dialectic.MaxInputTokens is < 10_000 or > 1_000_000)
        {
            errors.Add("Dialectic.MaxInputTokens must be between 10,000 and 1,000,000.");
        }

        if (Dialectic.MaxToolCallsPerRound is < 1 or > 128)
        {
            errors.Add("Dialectic.MaxToolCallsPerRound must be between 1 and 128.");
        }

        if (Dialectic.Levels is null)
        {
            errors.Add("Dialectic and Dialectic.Levels are required.");
            return;
        }

        foreach (var level in Enum.GetValues<ReasoningLevel>())
        {
            var path = $"Dialectic.Levels.{level}";
            if (Dialectic.Levels.For(level) is not { } options)
            {
                errors.Add($"{path} is required.");
                continue;
            }

            if (options.Profile is not null && string.IsNullOrWhiteSpace(options.Profile))
            {
                errors.Add($"{path}.Profile must not be blank.");
            }

            if (options.MaxToolIterations < 1)
            {
                errors.Add($"{path}.MaxToolIterations must be at least 1.");
            }

            if (options.MaxOutputTokens < 1)
            {
                errors.Add($"{path}.MaxOutputTokens must be at least 1, or empty for the profile's limit.");
            }

            if (options.Tools is null)
            {
                continue;
            }

            var allowed = level == ReasoningLevel.Minimal ? DialecticToolNames.Minimal : DialecticToolNames.All;
            if (options.Tools.Any(tool => tool is null || !allowed.Contains(tool)))
            {
                errors.Add($"{path}.Tools may name only {string.Join(", ", allowed)}.");
            }

            if (options.Tools.Distinct(StringComparer.Ordinal).Count() != options.Tools.Length)
            {
                errors.Add($"{path}.Tools must not name a tool twice.");
            }
        }
    }

    internal WorkspaceConfiguration ToResourceConfiguration() =>
        new(Reasoning, PeerCard,
            new SummaryConfiguration(Summary.Enabled, Summary.MessagesPerShort, Summary.MessagesPerLong,
                Summary.CustomInstructions),
            Dream, new DialecticConfiguration(Dialectic.CustomInstructions), CustomInstructions);
}
