using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Nachos.Api.Tests.Mcp;

/// <summary>Everything a log exporter could read: the formatted message, the structured values and the exception.</summary>
[ProviderAlias("Capture")]
internal sealed class LogCapture : ILoggerProvider
{
    internal sealed record Entry(string Category, LogLevel Level, string Text);

    internal ConcurrentQueue<Entry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join('|', pairs.Select(pair => pair.Value)) : "";
            owner.Entries.Enqueue(new(category, logLevel, string.Join('|', formatter(state, exception), values, exception)));
        }
    }
}
