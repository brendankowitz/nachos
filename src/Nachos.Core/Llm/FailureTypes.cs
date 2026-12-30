using System.Diagnostics;
using System.Text;

namespace Nachos.Core.Llm;

/// <summary>
/// What a log says about a failed model call: never a message or the exception itself, which can echo what the model was
/// sent.
/// </summary>
internal static class FailureTypes
{
    /// <summary>The exception's type and those of its inner exceptions, outermost first.</summary>
    public static string Of(Exception exception) =>
        exception.InnerException is { } inner ? $"{exception.GetType().FullName} <- {Of(inner)}" : exception.GetType().FullName!;

    /// <summary>
    /// The type and stack frames of the exception and of each of its inner exceptions, outermost first: where it was
    /// thrown, with nothing that was thrown (no message, no data).
    /// </summary>
    public static string FramesOf(Exception exception)
    {
        var frames = new StringBuilder();
        Append(exception);
        return frames.ToString();

        void Append(Exception current)
        {
            frames.AppendLine(current.GetType().FullName).AppendLine(new StackTrace(current, fNeedFileInfo: true).ToString().TrimEnd());
            IEnumerable<Exception> inner = current is AggregateException aggregate ? aggregate.InnerExceptions
                : current.InnerException is { } single ? [single]
                : [];
            foreach (var next in inner)
            {
                Append(next);
            }
        }
    }

    /// <summary>The model provider's HTTP status, or "none".</summary>
    public static string StatusOf(Exception exception) =>
        ProviderFailure.StatusOf(exception)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";
}
