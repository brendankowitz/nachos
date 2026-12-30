using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace Nachos.Mcp;

/// <summary>
/// Keeps what a request carries out of the MCP SDK's log entries. The SDK logs tool and method names, ids and reasons exactly
/// as the caller sent them, and whole messages, memory text included, at Trace. This wraps the factory the SDK creates its
/// loggers from, not a log filter, so no configured level or provider can bring that text back. It covers the SDK's own
/// entries only: other loggers pass through, and ASP.NET's routing, for one, names the paths of inner requests at Debug, ids
/// included, as it does over REST.
/// </summary>
internal sealed class SdkLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    /// <summary>Wraps the registered factory, so logging must be registered first; every .NET host builder does that.</summary>
    public static void Wrap(IServiceCollection services)
    {
        var registered = services.LastOrDefault(service => service.ServiceType == typeof(ILoggerFactory) && !service.IsKeyedService)
            ?? throw new InvalidOperationException("No ILoggerFactory is registered. Call AddLogging before AddNachosMcp.");
        services.Remove(registered);
        if (registered.ImplementationType is { } type)
        {
            services.AddSingleton(type);
        }

        services.AddSingleton<ILoggerFactory>(provider => new SdkLoggerFactory((ILoggerFactory)(
            registered.ImplementationInstance
            ?? registered.ImplementationFactory?.Invoke(provider)
            ?? provider.GetRequiredService(registered.ImplementationType!))));
        services.AddHostedService<Check>();
    }

    public ILogger CreateLogger(string categoryName)
    {
        var logger = inner.CreateLogger(categoryName);
        return categoryName.StartsWith("ModelContextProtocol", StringComparison.Ordinal) ? new SdkLogger(logger) : logger;
    }

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose() => inner.Dispose();

    /// <summary>Stops a host in which a factory registered later has replaced this one.</summary>
    private sealed class Check(ILoggerFactory factory) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => factory is SdkLoggerFactory
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                "An ILoggerFactory was registered after AddNachosMcp. Register it before, so that AddNachosMcp can keep request text out of the MCP SDK's log entries.");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SdkLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // The SDK writes whole messages at Trace only.
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.Trace && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Such as an unknown tool or method, which the caller has already been told about, or a call that was withdrawn.
            if ((IsCallersMistake(exception) || exception is OperationCanceledException) && logLevel > LogLevel.Information)
            {
                logLevel = LogLevel.Information;
            }

            if (IsEnabled(logLevel))
            {
                var message = Template(state) + Describe(exception);
                inner.Log(logLevel, eventId, message, null, static (text, _) => text);
            }
        }

        // With InternalError the fault can be the server's.
        private static bool IsCallersMistake(Exception? exception) =>
            exception is McpProtocolException { ErrorCode: not McpErrorCode.InternalError };

        /// <summary>The message as the SDK's source has it, with the names of its values and not the values.</summary>
        private static string Template<TState>(TState state) =>
            (state as IEnumerable<KeyValuePair<string, object?>>)?.FirstOrDefault(pair => pair.Key == "{OriginalFormat}").Value as string
            ?? "The MCP SDK logged an event.";

        /// <summary>What failed and where. Exception messages are left out, because they quote the request too.</summary>
        private static string Describe(Exception? exception)
        {
            var text = "";
            for (; exception is not null; exception = exception.InnerException)
            {
                text += " " + exception.GetType().FullName;
                if (IsCallersMistake(exception) || exception is JsonException or OperationCanceledException)
                {
                    // A request that could not be read or served, or was withdrawn: where it was found out does not matter.
                    break;
                }

                text += Environment.NewLine + exception.StackTrace;
            }

            return text;
        }
    }
}
