using Nachos.Abstractions.Contracts;

namespace Nachos.Core.Dialectic;

/// <summary>A dialectic answer and what it was built from.</summary>
/// <param name="Content">The answer; null when nothing was read (D7). With a schema, the validated JSON text.</param>
/// <param name="Evidence">What was supplied to the model and run, always collected; the caller decides whether to send it.</param>
public sealed record DialecticAnswer(string? Content, Evidence Evidence);
