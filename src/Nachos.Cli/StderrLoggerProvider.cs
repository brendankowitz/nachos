using System.Text;
using Microsoft.Extensions.Logging;

namespace Nachos.Cli;

/// <summary>
/// Writes log entries as text to the error stream, for a command whose standard output is not its own. Of an exception it writes
/// the types and where they were thrown, but not the messages, because those can quote what a request carried.
/// </summary>
internal sealed class StderrLoggerProvider(TextWriter error) : ILoggerProvider
{
    private readonly TextWriter _error = TextWriter.Synchronized(error);

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _error);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, TextWriter error) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new StringBuilder($"{logLevel}: {category}: {formatter(state, null)}");
            for (var level = exception; level is not null; level = level.InnerException)
            {
                text.AppendLine().Append(level.GetType().FullName).AppendLine().Append(level.StackTrace);
            }

            error.WriteLine(text.ToString());
        }
    }
}
