using Nachos.Abstractions;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// A dream specialist failed in a way that retrying the same input soon will not fix, such as running past
/// <see cref="DreamOptions.MaxToolRounds"/>. A transient provider failure is never wrapped in it: that propagates unchanged
/// so the queue releases the item without charging an attempt (§10.4).
/// </summary>
public sealed class DreamSpecialistException : NachosException
{
    /// <summary>
    /// The code that starts the message when the provider marked the final answer as cut short (finish reason
    /// <c>length</c> or <c>content_filter</c>). It is not a <see cref="DreamPartialReason"/>: the failure adds no partial
    /// reason beyond the failed phase, so callers match it on the message. Logs name its <see cref="Llm.FailureReasons"/> code.
    /// </summary>
    public const string FinalAnswerIncomplete = "final_answer_incomplete";

    public DreamSpecialistException(string message, DreamPartialReason? reason)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>
    /// The partial reason the failure adds (for example <see cref="DreamPartialReason.ToolRoundCap"/>), or null when it adds
    /// none beyond the failed phase.
    /// </summary>
    public DreamPartialReason? Reason { get; }
}
