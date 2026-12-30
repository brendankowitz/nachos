namespace Nachos.Core.Dialectic.StructuredOutput;

/// <summary>The verdict on one model output checked against a <see cref="ResponseFormatSchema"/>.</summary>
public abstract record StructuredOutputResult
{
    private StructuredOutputResult()
    {
    }

    /// <summary>The output satisfies the schema; <paramref name="Content"/> is the exact normalized JSON that was validated.</summary>
    public sealed record Valid(string Content) : StructuredOutputResult;

    /// <summary>The output does not satisfy the schema; <paramref name="Reason"/> is short and names the JSON path.</summary>
    public sealed record Invalid(string Reason) : StructuredOutputResult;
}
