using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Configuration;
using Nachos.Core.Tokens;

namespace Nachos.Core.Validation;

/// <summary>Validates caller-owned requests before any store mutation.</summary>
public sealed class RequestValidator
{
    private readonly int _maxCustomInstructionsTokens;
    private readonly ITokenCounter _tokenCounter;

    public RequestValidator(IOptions<NachosOptions> options, ITokenCounter tokenCounter)
    {
        options.Value.Validate();
        _maxCustomInstructionsTokens = options.Value.Deriver.MaxCustomInstructionsTokens;
        _tokenCounter = tokenCounter;
    }

    public void ValidateMessages(IReadOnlyList<MessageCreate> messages, int maxMessages = 100)
    {
        if (messages is null)
        {
            throw Invalid(["body", "messages"], "Messages must be an array.", "list_type");
        }

        if (messages.Count < 1 || messages.Count > maxMessages)
        {
            throw Invalid(["body", "messages"], $"A batch must contain 1–{maxMessages} messages.",
                messages.Count < 1 ? "too_short" : "too_long");
        }

        var instructions = new List<string?>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message is null)
            {
                throw Invalid(["body", "messages", index], "A message must be an object.", "model_type");
            }

            if (message.Content is null)
            {
                throw Invalid(["body", "messages", index, "content"], "Content must be a string.", "string_type");
            }

            var characters = 0;
            foreach (var rune in message.Content.EnumerateRunes())
            {
                // OpenAPI string lengths count Unicode characters, not UTF-16 code units.
                if (++characters > 25000)
                {
                    throw Invalid(["body", "messages", index, "content"],
                        "Content must have at most 25000 characters.", "string_too_long");
                }
            }

            IdValidator.Validate(message.PeerId, "peer_id");
            instructions.Add(message.Configuration?.Reasoning?.CustomInstructions);
        }

        // Together, so a text the batch repeats is counted once.
        ValidateInstructions(instructions);
    }

    public void ValidateWorkspaceConfiguration(WorkspaceConfiguration? configuration)
    {
        if (configuration is null)
        {
            return;
        }

        var schemaErrors = GetSummaryMinimumViolations(configuration.Summary)
            .Select(violation => new ValidationError(["body", "configuration", "summary", violation.Field],
                $"Input should be greater than or equal to {violation.Minimum}.", "greater_than_equal"))
            .ToArray();
        if (schemaErrors.Length > 0)
        {
            throw new RequestValidationException(schemaErrors);
        }

        ValidateInstructions(Instructions(configuration).Select(instruction => instruction.Value));
    }

    public void ValidateSessionConfiguration(SessionConfiguration? configuration) =>
        ValidateWorkspaceConfiguration(configuration is null ? null :
            new WorkspaceConfiguration(configuration.Reasoning, configuration.PeerCard, configuration.Summary,
                configuration.Dream, configuration.Dialectic, configuration.CustomInstructions));

    public void ValidateMessageConfiguration(MessageConfiguration? configuration) =>
        ValidateInstructions([configuration?.Reasoning?.CustomInstructions]);

    internal static IEnumerable<(string Field, int Minimum)> GetSummaryMinimumViolations(SummaryConfiguration? summary)
    {
        if (summary?.MessagesPerShortSummary is < 10)
        {
            yield return ("messages_per_short_summary", 10);
        }

        if (summary?.MessagesPerLongSummary is < 20)
        {
            yield return ("messages_per_long_summary", 20);
        }
    }

    /// <summary>The errors of deployment instructions, which are no request and so have no per-request limit.</summary>
    internal IEnumerable<string> GetInstructionBudgetErrors(WorkspaceConfiguration configuration)
    {
        foreach (var (property, value) in Instructions(configuration))
        {
            if (value is null)
            {
                continue;
            }

            if (ExceedsCharacterLimit(value))
            {
                yield return $"{property} exceeds the limit of {MaxInstructionCharacters} characters.";
            }
            else if (_tokenCounter.Count(value) > _maxCustomInstructionsTokens)
            {
                yield return $"{property} exceeds the configured limit of {_maxCustomInstructionsTokens} tokens.";
            }
        }
    }

    private static (string Property, string? Value)[] Instructions(WorkspaceConfiguration configuration) =>
    [
        (nameof(configuration.CustomInstructions), configuration.CustomInstructions),
        ($"{nameof(configuration.Reasoning)}.{nameof(ReasoningConfiguration.CustomInstructions)}",
            configuration.Reasoning?.CustomInstructions),
        ($"{nameof(configuration.PeerCard)}.{nameof(PeerCardConfiguration.CustomInstructions)}",
            configuration.PeerCard?.CustomInstructions),
        ($"{nameof(configuration.Summary)}.{nameof(SummaryConfiguration.CustomInstructions)}",
            configuration.Summary?.CustomInstructions),
        ($"{nameof(configuration.Dream)}.{nameof(DreamConfiguration.CustomInstructions)}",
            configuration.Dream?.CustomInstructions),
        ($"{nameof(configuration.Dialectic)}.{nameof(DialecticConfiguration.CustomInstructions)}",
            configuration.Dialectic?.CustomInstructions),
    ];

    private long MaxInstructionCharacters =>
        (long)_maxCustomInstructionsTokens * InputLimits.MaxInstructionCharactersPerToken;

    private bool ExceedsCharacterLimit(string instructions) =>
        InputLimits.Exceeds(instructions, (int)Math.Min(MaxInstructionCharacters, int.MaxValue));

    /// <summary>Checks one request's instructions: every character limit first, then each distinct text's tokens.</summary>
    private void ValidateInstructions(IEnumerable<string?> instructions)
    {
        var distinct = instructions.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Any(ExceedsCharacterLimit))
        {
            throw new NachosValidationException(
                $"Custom instructions exceed the limit of {MaxInstructionCharacters} characters.");
        }

        if (distinct.Sum(text => (long)InputLimits.Length(text)) > InputLimits.MaxInstructionCharactersPerRequest)
        {
            throw new NachosValidationException("Custom instructions in one request exceed the limit of " +
                $"{InputLimits.MaxInstructionCharactersPerRequest} characters.");
        }

        if (distinct.Any(text => _tokenCounter.Count(text) > _maxCustomInstructionsTokens))
        {
            throw new NachosValidationException("Custom instructions exceed the configured token limit.");
        }
    }

    private static RequestValidationException Invalid(IReadOnlyList<object> location, string message, string type) =>
        new([new ValidationError(location, message, type)]);
}
