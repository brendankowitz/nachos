using System.Runtime.ExceptionServices;

namespace Nachos.Core.Llm;

/// <summary>
/// Stands in for a model call's exception while it passes through an OpenTelemetry client, which writes an exception's
/// message into its span: a provider's message can echo what was sent. The client below that telemetry throws this and the
/// client above it throws the original again, so callers and fallback see no difference.
/// </summary>
internal sealed class HiddenModelError(Exception error)
    : Exception($"The model call failed ({error.GetType().Name}).", error)
{
    /// <summary>The span tag that keeps the original exception's type.</summary>
    public const string TypeTag = "nachos.llm.error_type";

    /// <summary>Whether <paramref name="exception"/> has a message to hide; a cancellation's says only that.</summary>
    public static bool Hides(Exception exception) => exception is not OperationCanceledException;

    /// <summary>Throws the original exception, as it was.</summary>
    public void Rethrow() => ExceptionDispatchInfo.Capture(InnerException!).Throw();
}
