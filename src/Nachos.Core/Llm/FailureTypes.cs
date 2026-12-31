using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Nachos.Core.Llm;

/// <summary>
/// What a log says about a failed model call: never a message or the exception itself, which can echo what the model was
/// sent.
/// </summary>
/// <remarks>
/// A log entry that a model provider's exception can reach uses this, and so does every failed step of a reconciler tick. Another
/// one that only ever sees a store's exception logs that.
/// </remarks>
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
            foreach (var next in InnerOf(current))
            {
                Append(next);
            }
        }
    }

    /// <summary>The exceptions directly inside <paramref name="exception"/>: all of an aggregate's, or the one inner exception.</summary>
    public static IEnumerable<Exception> InnerOf(Exception exception) =>
        exception is AggregateException aggregate ? aggregate.InnerExceptions
            : exception.InnerException is { } single ? [single]
            : [];

    /// <summary>The model provider's HTTP status, or "none".</summary>
    public static string StatusOf(Exception exception) =>
        ProviderFailure.StatusOf(exception)?.ToString(CultureInfo.InvariantCulture) ?? "none";

    /// <summary>
    /// Everything above, the database's error number and the reason of a failed check (<see cref="FailureReasons"/>), for an
    /// entry that sees the failures of a model or a store.
    /// </summary>
    public static string Describe(Exception exception) =>
        $"{Of(exception)}; provider status: {StatusOf(exception)}; SQL error: {SqlErrorOf(exception)}; " +
        $"reason: {FailureReasons.Of(exception)}.\n{FramesOf(exception)}";

    /// <summary>The number of the first database error in the chain that has one, or "none".</summary>
    private static string SqlErrorOf(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            // DbException has no number, only SqlException does. Read by name, so Core takes no SqlClient dependency.
            if (current is DbException && current.GetType().GetProperty("Number")?.GetValue(current) is int number)
            {
                return number.ToString(CultureInfo.InvariantCulture);
            }
        }

        return "none";
    }
}
