using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>The built <c>nachos mcp</c> as a child process, spoken to in the lines an MCP client writes and reads.</summary>
internal sealed class StdioServer : IAsyncDisposable
{
    /// <summary>For what must happen. Long, because it is only waited out by a test that fails.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    private readonly Process _process;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _calls = new();
    private readonly StringBuilder _output = new(), _error = new();
    private readonly Task _reading;
    /// <summary>The process has ended and all it wrote was read.</summary>
    private readonly Task _ended;
    private readonly CancellationTokenSource _outputUnread = new();
    /// <summary>Held while standard input is written or closed. Its writer takes one operation at a time.</summary>
    private readonly SemaphoreSlim _input = new(1);
    private int _lastId;

    private StdioServer(Process process, bool readError)
    {
        _process = process;
        _reading = Task.WhenAll(ReadOutput(), readError ? ReadError() : Task.CompletedTask);
        _ended = Task.WhenAll(process.WaitForExitAsync(), _reading);
    }

    /// <summary>All that was written to standard output so far.</summary>
    internal string Output { get { lock (_output) return _output.ToString(); } }
    internal string Error { get { lock (_error) return _error.ToString(); } }
    internal int Id => _process.Id;

    /// <param name="url">The value of <c>--server</c>.</param>
    /// <param name="key">The key in the environment, or null for none.</param>
    /// <param name="level">The log level, or null for the default.</param>
    /// <param name="arguments">Further arguments.</param>
    internal static StdioServer Start(string url, string? key, string? level = null, params string[] arguments) =>
        StartIn(url, key, new Dictionary<string, string?> { ["Logging__LogLevel__Default"] = level }, arguments);

    /// <param name="url">The value of <c>--server</c>.</param>
    /// <param name="key">The key in the environment, or null for none.</param>
    /// <param name="environment">Further variables.</param>
    /// <param name="arguments">Further arguments.</param>
    /// <param name="readError">Whether standard error is read. Its pipe fills up if not.</param>
    internal static StdioServer StartIn(string url, string? key, IReadOnlyDictionary<string, string?> environment, string[]? arguments = null, bool readError = true)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
        };
        // Neither this machine's settings nor a proxy take part. The time zone is one that a time without an offset shows.
        foreach (var name in new[] { "NACHOS_API_KEY", "Logging__LogLevel__Default", "HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy" })
        {
            start.Environment.Remove(name);
        }

        start.Environment["TZ"] = "Asia/Tokyo";
        if (key is not null) start.Environment["NACHOS_API_KEY"] = key;
        foreach (var (name, value) in environment.Where(variable => variable.Value is not null))
        {
            start.Environment[name] = value;
        }

        foreach (var argument in (string[])[Cli(), "mcp", "--server", url, .. arguments ?? []])
        {
            start.ArgumentList.Add(argument);
        }

        return new(Process.Start(start)!, readError);
    }

    // .../test/Nachos.Api.Tests/bin/<configuration>/<framework>/ has its counterpart under src/Nachos.Cli.
    private static string Cli()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(root, "src", "Nachos.Cli", "bin", output.Parent.Name, output.Name, "Nachos.Cli.dll");
    }

    /// <summary>The handshake, whose result it returns.</summary>
    internal async Task<JsonElement> Initialize()
    {
        var answer = await Request("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
        });
        await Line("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        return answer.GetProperty("result");
    }

    /// <summary>The whole answer to a request.</summary>
    internal async Task<JsonElement> Request(string method, JsonObject? parameters = null)
    {
        var id = Interlocked.Increment(ref _lastId);
        var call = _calls[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Line(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters?.DeepClone() ?? new JsonObject() }.ToJsonString());
            await Task.WhenAny(call.Task, _ended).WaitAsync(Limit);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"No answer to {method}. Standard error: {Error}");
        }
        catch (IOException)
        {
            // The process does not read any more, so it has ended or is about to.
            await _ended.WaitAsync(Limit);
        }

        return call.Task.IsCompleted
            ? await call.Task
            : throw new InvalidOperationException($"No answer to {method}: the process ended with exit code {_process.ExitCode}. Standard error: {Error}");
    }

    /// <summary>The result of a tool call.</summary>
    internal async Task<JsonElement> Call(string tool, JsonObject arguments) =>
        (await Request("tools/call", new() { ["name"] = tool, ["arguments"] = arguments.DeepClone() })).GetProperty("result");

    /// <summary>Writes one line as it is, after those that are being written.</summary>
    internal Task Line(string line) => UseInput(async input =>
    {
        await input.WriteAsync(line + "\n");
        await input.FlushAsync();
    });

    /// <summary>From here on standard output is not read. The process that writes it is not told.</summary>
    internal async Task StopReadingOutput()
    {
        await _outputUnread.CancelAsync();
        await _reading;
    }

    /// <summary>Closes this end of standard output.</summary>
    internal async Task CloseOutput()
    {
        await StopReadingOutput();
        _process.StandardOutput.Close();
    }

    /// <summary>Closes standard input, after the lines that are being written.</summary>
    internal Task CloseInput() => UseInput(input =>
    {
        input.Close();
        return Task.CompletedTask;
    });

    private async Task UseInput(Func<StreamWriter, Task> use)
    {
        if (!await _input.WaitAsync(Limit)) throw new TimeoutException($"A line could not be written. Standard error: {Error}");
        try
        {
            await use(_process.StandardInput);
        }
        finally
        {
            _input.Release();
        }
    }

    /// <summary>Sends a signal to the process (Unix only).</summary>
    internal async Task Signal(string name)
    {
        using var kill = Process.Start("/bin/kill", ["-s", name, _process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        await kill.WaitForExitAsync();
        kill.ExitCode.ShouldBe(0);
    }

    /// <summary>Waits for the process to end by itself and for all its output.</summary>
    internal async Task<int> Exit(TimeSpan? limit = null)
    {
        try
        {
            await _ended.WaitAsync(limit ?? Limit);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The process did not end. Standard error: {Error}");
        }

        return _process.ExitCode;
    }

    private async Task ReadOutput()
    {
        while (await NextLine() is { } line)
        {
            lock (_output) _output.AppendLine(line);
            JsonElement message;
            try
            {
                message = JsonElement.Parse(line);
            }
            catch (JsonException)
            {
                // The tests look at the whole output themselves.
                continue;
            }

            if (message.TryGetProperty("id", out var id) && id.TryGetInt32(out var number) && _calls.TryRemove(number, out var call))
            {
                call.SetResult(message);
            }
        }
    }

    private async Task<string?> NextLine()
    {
        try
        {
            return await _process.StandardOutput.ReadLineAsync(_outputUnread.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task ReadError()
    {
        while (await _process.StandardError.ReadLineAsync() is { } line)
        {
            lock (_error) _error.AppendLine(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _reading.WaitAsync(Limit);
        _process.Dispose();
    }
}
