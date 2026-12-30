using Microsoft.Extensions.Logging;

namespace Nachos.Evals;

internal static class StderrLogger
{
    /// <summary>The exception's type and those of its inner exceptions, outermost first.</summary>
    public static string Types(Exception exception) =>
        exception.InnerException is { } inner ? $"{exception.GetType().FullName} <- {Types(inner)}" : exception.GetType().FullName!;
}

/// <summary>
/// Writes warnings and errors to standard error. The console app has no logging package of its own (none is pinned), and the
/// worker's failures must still be visible in a run's output. A live run's output is public and an exception's message can
/// echo what a model was sent, so an exception is written as its types only.
/// </summary>
internal sealed class StderrLogger<TCategory> : ILogger<TCategory>
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and not LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var text = $"{logLevel}: {typeof(TCategory).Name}: {formatter(state, exception)}";
        Console.Error.WriteLine(exception is null ? text : $"{text}{Environment.NewLine}{StderrLogger.Types(exception)}");
    }
}
