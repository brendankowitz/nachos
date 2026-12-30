using System.CommandLine;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Client;
using Nachos.Mcp;

namespace Nachos.Cli;

/// <summary>
/// <c>nachos mcp</c>: the MCP server on the user's machine, over standard input and output. It reaches Nachos only through the
/// REST API with the caller's own key, so that API authorizes every call.
/// </summary>
internal static class McpCommands
{
    /// <summary>The only place a key is taken from: an argument could be read by every user of the machine.</summary>
    private const string KeyVariable = "NACHOS_API_KEY";

    /// <summary>The name that the other Nachos hosts read this setting from.</summary>
    private const string LogLevelVariable = "Logging__LogLevel__Default";

    /// <summary>
    /// The most tool calls that run at the same time; the others wait. With <see cref="ToolClient.MaxResponseBytes"/> it bounds
    /// what these calls receive to 64 MiB together. That is no bound on the memory of the process, which holds an answer as
    /// bytes, as text and as objects.
    /// </summary>
    private const int MaxCalls = 4;

    /// <summary>
    /// Bounds a call as a whole, however many requests it makes. Long, because a chat runs a model; the client can cancel a call
    /// sooner.
    /// </summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(10);

    /// <summary>For making a connection, which each attempt does again.</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the calls that run when the input closes have to end: an answer that is being written gets out whole, and a
    /// request that Nachos is working on can finish there. An answer that is ready only after the input has closed is not sent.
    /// </summary>
    private static readonly TimeSpan ClosingTime = TimeSpan.FromSeconds(2);

    /// <summary>How long cancelled calls and the server have to end. Shorter than what a signal leaves the process, two seconds.</summary>
    private static readonly TimeSpan StoppingTime = TimeSpan.FromSeconds(1);

    public static Command Create()
    {
        var server = new Option<string>("--server") { Description = "The URL of the Nachos server.", HelpName = "url", Required = true };
        var deletes = new Option<bool>("--enable-deletes") { Description = "Offer the tools that delete a session or a conclusion for good." };
        var dreams = new Option<bool>("--enable-dreams") { Description = "Offer the tool that schedules a dream, which runs a model on the server." };
        var command = new Command("mcp",
            $"Run an MCP server over standard input and output, for an MCP client to start. It calls the Nachos server with the key in the environment variable {KeyVariable}. Logs go to standard error; {LogLevelVariable} sets their level (Warning if unset).")
        {
            server, deletes, dreams,
        };
        command.Validators.Add(result =>
        {
            if (UsageErrors.SingleValue(result, server) is { } url && ServerAddress(url) is null)
            {
                UsageErrors.Add(result, UsageError.ServerInvalid);
            }
        });
        command.SetAction((parse, ct) =>
        {
            var error = parse.InvocationConfiguration.Error;
            return CommandFailure.GuardAsync(error, () => RunAsync(ServerAddress(parse.GetValue(server)!)!,
                options => (options.EnableDeletes, options.EnableDreams) = (parse.GetValue(deletes), parse.GetValue(dreams)), error, ct));
        });
        return command;
    }

    private static Uri? ServerAddress(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" &&
        address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0
            ? address
            : null;

    /// <summary>
    /// Whether requests to the address stay on this machine: its host is <c>localhost</c>, which is also what .NET makes of the
    /// host <c>loopback</c>, or a loopback address, of which Uri.IsLoopback does not know every IPv4 one written as IPv6.
    /// </summary>
    private static bool IsThisMachine(Uri address) =>
        address.Host == "localhost" ||
        (IPAddress.TryParse(address.Host, out var ip) && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip));

    private static async Task<int> RunAsync(Uri address, Action<NachosMcpOptions> switches, TextWriter error, CancellationToken ct)
    {
        var level = LogLevel.Warning;
        if (Environment.GetEnvironmentVariable(LogLevelVariable) is { Length: > 0 } name &&
            !(Enum.TryParse(name, ignoreCase: true, out level) && Enum.IsDefined(level)))
        {
            await error.WriteLineAsync($"error: {LogLevelVariable} must be one of: {string.Join(", ", Enum.GetNames<LogLevel>())}.");
            return ExitCodes.Error;
        }

        var key = Environment.GetEnvironmentVariable(KeyVariable) is { Length: > 0 } value ? value : null;
        await using var logs = new StderrLoggerProvider(StderrLoggerProvider.Independent(error));
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(level).AddProvider(logs));
        AddServer(services, address, key, switches, CallTimeout).WithStdioServerTransport();
        // Disposed by ServeAsync, which does not wait for it without limit.
        var provider = services.BuildServiceProvider();
        try
        {
            _ = provider.GetRequiredService<NachosHttpClient>();
        }
        catch (OptionsValidationException invalid)
        {
            // The address has been checked, and these texts never hold a value.
            await error.WriteLineAsync($"error: The key in {KeyVariable} cannot be used. {string.Join(" ", invalid.Failures)}");
            return ExitCodes.Error;
        }

        if (key is null)
        {
            await error.WriteLineAsync($"warning: {KeyVariable} is not set, so requests carry no key. Only a server without authentication accepts them.");
        }

        if (address.Scheme == Uri.UriSchemeHttp && !IsThisMachine(address))
        {
            await error.WriteLineAsync("warning: --server is an http URL of another machine, so the key and all data travel unencrypted. Use https.");
        }

        // Standard output is the protocol's, and the transport opens it by itself: whatever else is written there goes to stderr.
        Console.SetOut(error);
        return await ServeAsync(provider, logs, ct);
    }

    /// <summary>The server but for its transport.</summary>
    /// <param name="services">Holds the logging already.</param>
    /// <param name="address">The Nachos server.</param>
    /// <param name="key">The key that every request carries, or null for none.</param>
    /// <param name="switches">Turns on the tools that are off by default.</param>
    /// <param name="callTimeout">What bounds a call from the moment it has its place among those that run.</param>
    internal static IMcpServerBuilder AddServer(IServiceCollection services, Uri address, string? key, Action<NachosMcpOptions> switches, TimeSpan callTimeout)
    {
        var places = new SemaphoreSlim(MaxCalls);
        services.AddNachosClient(options => (options.BaseAddress, options.ApiKey, options.AttemptTimeout) = (address, key, Timeout.InfiniteTimeSpan))
            // The limit of the call, below, is the only one: a slow request is waited for, not made again.
            .ConfigureHttpClient(http => http.Timeout = Timeout.InfiniteTimeSpan)
            .UseSocketsHttpHandler((handler, _) =>
            {
                // A proxy that the environment names is for other machines.
                handler.UseProxy = !IsThisMachine(address);
                // A slow answer is waited for, a server that cannot be reached is not.
                handler.ConnectTimeout = ConnectTimeout;
                // Each request has a connection of its own, which is closed after the answer. One that is kept can die unnoticed, as
                // when the machine sleeps, and the next request on it would wait for its whole limit.
                handler.PooledConnectionLifetime = TimeSpan.Zero;
                // Far more than the calls need. Without any limit .NET would keep no pool here, and so never close a connection
                // that is ready only after its call was cancelled.
                handler.MaxConnectionsPerServer = 100;
            })
            .AddHttpMessageHandler(provider => new BoundedAnswerHandler(provider.GetRequiredService<IOptions<McpServerOptions>>()));
        services.AddScoped(provider => new ToolClient(provider.GetRequiredService<NachosHttpClient>()));
        return services.AddNachosMcp(switches).WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, cancellationToken) =>
        {
            await places.WaitAsync(cancellationToken);
            try
            {
                using var limit = new CancellationTokenSource(callTimeout, request.Services!.GetRequiredService<TimeProvider>());
                using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
                try
                {
                    return await next(request, either.Token);
                }
                catch (OperationCanceledException ended) when (limit.IsCancellationRequested)
                {
                    // As HttpClient reports a limit of its own. If the client has cancelled the call too, that is what counts
                    // further out, where its token is looked at first.
                    throw new OperationCanceledException("The call took too long.", new TimeoutException(null, ended));
                }
            }
            finally
            {
                places.Release();
            }
        }));
    }

    /// <summary>
    /// Serves until a standard stream closes or the process is told to stop. Then it ends within a few seconds, whatever still
    /// runs: an answer that the client does not read can never be written to its end. That is success too, because the client
    /// has ended the session.
    /// </summary>
    private static async Task<int> ServeAsync(ServiceProvider provider, StderrLoggerProvider logs, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var transport = provider.GetRequiredService<ITransport>();
        var serving = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);
        var outputClosed = OutputPipe.Closed();
        var told = Task.Delay(Timeout.InfiniteTimeSpan, ct);
        // When the input ends, the server would wait for all calls that still run, although no new answer can be sent.
        await Task.WhenAny(serving, transport.MessageReader.Completion, outputClosed, told);
        await Task.WhenAny(serving, outputClosed, told, Task.Delay(ClosingTime, CancellationToken.None));
        await stop.CancelAsync();
        var ended = EndAsync();
        await Task.WhenAny(ended, Task.Delay(StoppingTime, CancellationToken.None));
        return ended.IsCompleted ? await ended : ExitCodes.Success;

        async Task<int> EndAsync()
        {
            try
            {
                await serving;
                await provider.DisposeAsync();
                return ExitCodes.Success;
            }
            catch (OperationCanceledException)
            {
                return ExitCodes.Success;
            }
            catch (Exception failure)
            {
                // Not its message, which can quote what the client sent.
                logs.Write($"error: The connection to the MCP client failed ({failure.GetType().Name}).");
                return ExitCodes.Error;
            }
        }
    }
}
