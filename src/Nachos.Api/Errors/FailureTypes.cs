using Nachos.Core.Llm;

namespace Nachos.Api.Errors;

/// <summary>
/// What a log says about a failed model call: never a message or the exception itself, which can echo what the model was
/// sent.
/// </summary>
internal static class FailureTypes
{
    /// <summary>The exception's type and those of its inner exceptions, outermost first.</summary>
    public static string Of(Exception exception) =>
        exception.InnerException is { } inner ? $"{exception.GetType().FullName} <- {Of(inner)}" : exception.GetType().FullName!;

    /// <summary>The model provider's HTTP status, or "none".</summary>
    public static string StatusOf(Exception exception) =>
        ProviderFailure.StatusOf(exception)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";
}
