namespace Nachos.Abstractions.Domain;

/// <summary>The error of a clone that would copy more messages than it may, the same from every provider.</summary>
public static class SessionCloneLimit
{
    /// <summary>The deployment option a host takes the limit from.</summary>
    public const string OptionName = "Nachos:Clone:MaxMessages";

    public static NachosValidationException Exceeded(int maxMessages) =>
        new($"The clone would copy more than {maxMessages} messages, the limit {OptionName} sets. Name an earlier message.");
}
