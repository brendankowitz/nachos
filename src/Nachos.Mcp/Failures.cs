namespace Nachos.Mcp;

/// <summary>What a log entry of this library says about an exception. Never its message, which can quote what a request carried.</summary>
internal static class Failures
{
    /// <summary>The type of the exception and of each one inside it, outermost first, and where it was thrown.</summary>
    /// <param name="exception">The failure, or null for an empty text.</param>
    /// <param name="typeOnly">The exceptions of which the type says enough: neither their place nor what is inside them is given.</param>
    public static string Describe(Exception? exception, Func<Exception, bool>? typeOnly = null)
    {
        if (exception is null)
        {
            return "";
        }

        var type = " " + exception.GetType().FullName;
        if (typeOnly?.Invoke(exception) == true)
        {
            return type;
        }

        IEnumerable<Exception?> inside = exception is AggregateException all ? [.. all.InnerExceptions] : [exception.InnerException];
        return type + Environment.NewLine + exception.StackTrace + string.Concat(inside.Select(inner => Describe(inner, typeOnly)));
    }
}
