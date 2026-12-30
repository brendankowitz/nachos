using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;

namespace Nachos.Cli.Tests;

/// <summary>How long the calls of <c>nachos mcp</c> may take and wait, with an API that the tests control.</summary>
public sealed class McpCallTests
{
    private const string NoPeers = """{"items":[],"page":1,"size":20,"total":0,"pages":0}""";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    /// <summary>Answers a request, given its number from 1.</summary>
    private sealed class Api(Func<int, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        private int _count;

        /// <summary>The paths, in the order of the requests.</summary>
        internal ConcurrentQueue<string> Requests { get; } = new();
        internal SemaphoreSlim Arrived { get; } = new(0);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!.AbsolutePath);
            Arrived.Release();
            return answer(Interlocked.Increment(ref _count), cancellationToken);
        }
    }

    /// <summary>A clock on which a hundredth of each time has to pass.</summary>
    private sealed class FastClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Fast(dueTime), Fast(period));

        internal static TimeSpan Fast(TimeSpan time) => time == Timeout.InfiniteTimeSpan ? time : time / 100;
    }

    /// <summary>Can be read while the server writes it.</summary>
    private sealed class LogText : StringWriter
    {
        public override void WriteLine(string? value) { lock (this) base.WriteLine(value); }
        public override string ToString() { lock (this) return base.ToString(); }
    }

    /// <summary>The server and a client that is connected to it.</summary>
    private sealed class Session(ServiceProvider provider, Task serving, CancellationTokenSource stop, McpClient client, LogText log) : IAsyncDisposable
    {
        /// <summary>The lines of the log so far.</summary>
        internal string[] Log => log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        /// <summary>Waits until the server has ended so many calls because they were cancelled.</summary>
        internal async Task Withdrawn(int calls)
        {
            const string Entry = "Information: ModelContextProtocol.Server.McpServer: {EndpointName} method '{Method}' request handler failed in {ElapsedMilliseconds}ms. System.OperationCanceledException";
            for (var i = 0; i < 100 && Log.Count(line => line == Entry) < calls; i++) await Task.Delay(100);
            Log.Count(line => line == Entry).ShouldBe(calls, log.ToString());
        }

        internal static Task<Session> Open(Api api, TimeSpan callTimeout, TimeProvider? clock = null) =>
            Open("http://127.0.0.1:9", http => http.ConfigurePrimaryHttpMessageHandler(() => api), callTimeout, clock);

        internal static async Task<Session> Open(string url, Action<IHttpClientBuilder> configure, TimeSpan callTimeout, TimeProvider? clock = null)
        {
            var log = new LogText();
            Pipe toServer = new(), toClient = new();
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(new StderrLoggerProvider(log)));
            services.AddSingleton(clock ?? TimeProvider.System);
            McpCommands.AddServer(services, new Uri(url), "a-good-key", _ => { }, callTimeout)
                .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());
            configure(services.AddHttpClient("Nachos.Client"));
            var provider = services.BuildServiceProvider();
            var stop = new CancellationTokenSource();
            var serving = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())).WaitAsync(Limit);
            return new(provider, serving, stop, client, log);
        }

        internal Task<JsonElement> ListPeers(string workspace, CancellationToken ct = default) => Call("peer_list", new() { ["workspace_id"] = workspace }, ct);

        internal async Task<JsonElement> Call(string tool, Dictionary<string, object?> arguments, CancellationToken ct = default)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct).AsTask().WaitAsync(Limit, ct);
            return result.StructuredContent!.Value;
        }

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            await stop.CancelAsync();
            await serving.WaitAsync(Limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await provider.DisposeAsync();
            stop.Dispose();
        }
    }

    private static HttpResponseMessage Page() => Json(NoPeers);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // On this clock the client's own limit for an attempt, 30 seconds, is 0.3, and that of a call is 6.
    [Fact]
    public async Task ASlowAnswer_IsWaitedFor_AndTheRequestIsNotMadeAgain()
    {
        using var api = new Api(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            return Page();
        });
        await using var session = await Session.Open(api, TimeSpan.FromMinutes(10), new FastClock());

        var answer = await session.ListPeers("A");

        answer.GetProperty("total").GetInt32().ShouldBe(0, answer.ToString());
        api.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARequestWhoseConnectionBreaks_IsMadeAgain()
    {
        using var api = new Api((number, _) => number == 1
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "broken")
            : Task.FromResult(Page()));
        await using var session = await Session.Open(api, TimeSpan.FromMinutes(10), new FastClock());

        (await session.ListPeers("A")).GetProperty("total").GetInt32().ShouldBe(0);

        api.Requests.Count.ShouldBe(2);
    }

    // The limit for a connection is a hundredth of the real one here, 0.3 seconds, and that of the call 20.
    [Fact]
    public async Task AServerThatTakesNoConnection_IsGivenUpLongBeforeTheLimitOfTheCall()
    {
        var attempts = 0;
        await using var session = await Session.Open("http://127.0.0.1:9", http => http.UseSocketsHttpHandler((handler, _) =>
        {
            handler.ConnectTimeout = FastClock.Fast(handler.ConnectTimeout);
            handler.ConnectCallback = async (_, ct) =>
            {
                Interlocked.Increment(ref attempts);
                await Task.Delay(Timeout.Infinite, ct);
                return Stream.Null;
            };
        }), TimeSpan.FromSeconds(20));

        var answer = await session.ListPeers("A");

        attempts.ShouldBe(3);
        answer.GetRawText().ShouldBe("""{"code":"unavailable","detail":"The answer did not come in time. Try again later."}""");
    }

    // As after the machine has slept: nothing tells that the other end is gone.
    [Fact]
    public async Task AConnectionThatDiedSilentlyAfterACall_IsNotUsedForTheNext()
    {
        // Every connection stays silent after its first answer.
        await using var server = new OneAnswerServer("200 OK", NoPeers);
        await using var session = await Session.Open(server.Url, _ => { }, TimeSpan.FromSeconds(5));

        for (var i = 0; i < 2; i++)
        {
            var answer = await session.ListPeers("A");
            answer.TryGetProperty("total", out _).ShouldBeTrue(answer.ToString());
        }
    }

    // A connection that is neither used again nor closed would keep one of the process's open files.
    [Theory]
    [InlineData("200 OK", NoPeers)]
    [InlineData("404 Not Found", "")]
    public async Task TheConnectionOfACall_IsClosedAfterItsAnswer(string status, string body)
    {
        await using var server = new OneAnswerServer(status, body);
        await using var session = await Session.Open(server.Url, _ => { }, Limit);

        for (var i = 0; i < 20; i++)
        {
            await session.ListPeers("A");
            (await server.ClosedByClient.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue(server.ToString());
        }

        server.Connections.ShouldBe(20);
    }

    [Fact]
    public async Task AConnectionThatIsReadyOnlyAfterItsCallWasCancelled_IsClosedToo()
    {
        await using var server = new OneAnswerServer("200 OK", NoPeers);
        using var connecting = new SemaphoreSlim(0);
        using var ready = new SemaphoreSlim(0);
        await using var session = await Session.Open(server.Url, http => http.UseSocketsHttpHandler((handler, _) =>
            handler.ConnectCallback = async (context, ct) =>
            {
                connecting.Release();
                await ready.WaitAsync(ct);
                var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
                    return client.GetStream();
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }), Limit);
        using var withdrawn = new CancellationTokenSource();
        var call = session.ListPeers("A", withdrawn.Token);
        (await connecting.WaitAsync(Limit)).ShouldBeTrue();
        await withdrawn.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => call);
        // Only then is its request gone, which else could still take the connection.
        await session.Withdrawn(1);
        ready.Release(2);
        (await server.Accepted.WaitAsync(Limit)).ShouldBeTrue();

        await session.ListPeers("A");

        // At the latest when the pool is tidied, which it is every 15 seconds.
        for (var i = 0; i < server.Connections; i++) (await server.ClosedByClient.WaitAsync(Limit)).ShouldBeTrue(server.ToString());
    }

    // A client may end a connection either way, which depends on the system and on what is still under way.
    [Theory]
    [InlineData(false, false, "connection 1: no request, closed")]
    [InlineData(false, true, "connection 1: no request, reset")]
    [InlineData(true, false, "connection 1: a request, closed")]
    [InlineData(true, true, "connection 1: a request, reset")]
    public async Task TheServerOfTheseTests_CountsAConnectionThatTheClientEnds(bool used, bool reset, string expected)
    {
        await using var server = new OneAnswerServer("200 OK", NoPeers);
        using var client = await Connected(server, used);

        if (reset) client.LingerState = new(true, 0);
        client.Close();

        (await server.ClosedByClient.WaitAsync(Limit)).ShouldBeTrue(server.ToString());
        server.ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData(false, "connection 1: no request, open")]
    [InlineData(true, "connection 1: a request, open")]
    public async Task TheServerOfTheseTests_DoesNotCountAnOpenConnection_AlsoWhenItStops(bool used, string expected)
    {
        await using var server = new OneAnswerServer("200 OK", NoPeers);
        using var client = await Connected(server, used);

        (await server.ClosedByClient.WaitAsync(TimeSpan.FromSeconds(0.5))).ShouldBeFalse();
        await server.DisposeAsync();

        server.ClosedByClient.CurrentCount.ShouldBe(0);
        server.ToString().ShouldBe(expected);
    }

    private static async Task<Socket> Connected(OneAnswerServer server, bool used)
    {
        var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(new Uri(server.Url).Host, new Uri(server.Url).Port);
        (await server.Accepted.WaitAsync(Limit)).ShouldBeTrue();
        if (!used) return client;

        await client.SendAsync("GET / HTTP/1.1\r\n\r\n"u8.ToArray());
        // The whole answer: to close a connection with something unread resets it.
        var answer = "";
        var buffer = new byte[4096];
        while (!answer.EndsWith(NoPeers, StringComparison.Ordinal))
        {
            var read = await client.ReceiveAsync(buffer);
            read.ShouldBeGreaterThan(0);
            answer += Encoding.ASCII.GetString(buffer, 0, read);
        }

        return client;
    }

    /// <summary>Answers the first request on each connection, then waits, with the connection open, until the client closes or resets it.</summary>
    private sealed class OneAnswerServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<Task> _open = new();
        private readonly ConcurrentDictionary<int, string> _states = new();
        private readonly Task _accepting;

        internal OneAnswerServer(string status, string body)
        {
            _listener.Start();
            _accepting = AcceptAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
        }

        internal string Url => $"http://{_listener.LocalEndpoint}";
        internal int Connections => _open.Count;

        /// <summary>What became of each connection so far.</summary>
        public override string ToString() => string.Join("; ", _states.OrderBy(state => state.Key).Select(state => $"connection {state.Key}: {state.Value}"));

        internal SemaphoreSlim Accepted { get; } = new(0);
        internal SemaphoreSlim ClosedByClient { get; } = new(0);

        private async Task AcceptAsync(byte[] answer)
        {
            while (true)
            {
                _open.Enqueue(ServeAsync(_open.Count + 1, await _listener.AcceptTcpClientAsync(_stop.Token), answer));
                Accepted.Release();
            }
        }

        private async Task ServeAsync(int number, TcpClient connection, byte[] answer)
        {
            using var _ = connection;
            var (stream, buffer) = (connection.GetStream(), new byte[4096]);
            var (request, end) = ("no request", "closed");
            _states[number] = $"{request}, open";
            try
            {
                if (await stream.ReadAsync(buffer, _stop.Token) > 0)
                {
                    _states[number] = $"{request = "a request"}, open";
                    await stream.WriteAsync(answer, _stop.Token);
                    while (await stream.ReadAsync(buffer, _stop.Token) > 0) { }
                }
            }
            // The last is what a write to a connection that was reset gives on Linux.
            catch (IOException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown })
            {
                end = "reset";
            }

            _states[number] = $"{request}, {end}";
            ClosedByClient.Release();
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested) return;
            await _stop.CancelAsync();
            await Task.WhenAll([_accepting, .. _open]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _listener.Dispose();
            _stop.Dispose();
        }
    }

    // The fifth call waits as long as a call may take before it has its place.
    [Fact]
    public async Task ACall_EndsAtItsLimit_WhichTheWaitForAPlaceDoesNotUseUp()
    {
        using var api = new Api(async (number, ct) =>
        {
            if (number <= 4) await Task.Delay(Timeout.Infinite, ct);
            await Task.Delay(TimeSpan.FromSeconds(0.5), ct);
            return Page();
        });
        await using var session = await Session.Open(api, TimeSpan.FromSeconds(2));

        var silent = Enumerable.Range(0, 4).Select(_ => session.ListPeers("silent")).ToArray();
        for (var i = 0; i < silent.Length; i++) (await api.Arrived.WaitAsync(Limit)).ShouldBeTrue();
        var waiting = session.ListPeers("waiting");

        foreach (var result in await Task.WhenAll(silent))
        {
            result.GetRawText().ShouldBe("""{"code":"unavailable","detail":"The answer did not come in time. Try again later."}""");
        }

        var answer = await waiting;
        answer.TryGetProperty("total", out _).ShouldBeTrue(answer.ToString());
    }

    // Each request is well within the limit, all four together are not.
    [Fact]
    public async Task TheLimitOfACall_IsForAllItsRequestsTogether()
    {
        using var api = new Api(async (number, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(0.8), ct);
            return number < 4 ? Page() : Json("""{"total_work_units":0,"completed_work_units":0,"in_progress_work_units":0,"pending_work_units":0}""");
        });
        await using var session = await Session.Open(api, TimeSpan.FromSeconds(2));

        var answer = await session.Call("workspace_inspect", new() { ["workspace_id"] = "A" });

        answer.GetRawText().ShouldBe("""{"code":"unavailable","detail":"The answer did not come in time. Try again later."}""");
        session.Log.ShouldAllBe(line => line.StartsWith("Information: ", StringComparison.Ordinal));
    }

    // The limit is 3 seconds on this clock.
    [Fact]
    public async Task ACallThatChangesSomething_AndEndsAtItsLimit_SaysThatTheChangeMayHaveBeenMade()
    {
        using var api = new Api(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Page();
        });
        await using var session = await Session.Open(api, TimeSpan.FromSeconds(300), new FastClock());

        var answer = await session.Call("message_add", new()
        {
            ["workspace_id"] = "A", ["session_id"] = "s1", ["messages"] = new[] { new { peer_id = "p1", content = "x" } },
        });

        answer.GetProperty("code").GetString().ShouldBe("unavailable");
        answer.GetProperty("detail").GetString()!.ShouldStartWith(
            "The answer did not come in time. The change may have been made all the same. message_list with reverse set to true shows the newest messages.");
        api.Requests.ShouldHaveSingleItem();
        session.Log.ShouldAllBe(line => line.StartsWith("Information: ", StringComparison.Ordinal));
    }

    // The request ends only after both, so neither can be seen first by chance.
    [Fact]
    public async Task ACallThatTheClientCancelsJustBeforeItsLimit_IsCancelled()
    {
        var limit = TimeSpan.FromSeconds(3);
        using var cancelled = new SemaphoreSlim(0);
        var end = new TaskCompletionSource();
        using var api = new Api(async (_, ct) =>
        {
            await using var told = ct.Register(() => cancelled.Release());
            await end.Task;
            ct.ThrowIfCancellationRequested();
            return Page();
        });
        await using var session = await Session.Open(api, limit);
        using var withdrawn = new CancellationTokenSource();
        var call = session.ListPeers("A", withdrawn.Token);
        (await api.Arrived.WaitAsync(Limit)).ShouldBeTrue();

        await withdrawn.CancelAsync();
        (await cancelled.WaitAsync(Limit)).ShouldBeTrue();
        await Task.Delay(limit + TimeSpan.FromSeconds(0.5));
        end.SetResult();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
        await session.Withdrawn(1);
        session.Log.ShouldAllBe(line => line.StartsWith("Information: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACallThatIsCancelledWhileItWaitsForAPlace_IsNeverSent()
    {
        var release = new TaskCompletionSource();
        using var api = new Api(async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Page();
        });
        await using var session = await Session.Open(api, Limit);
        var running = Enumerable.Range(0, 4).Select(_ => session.ListPeers("running")).ToArray();
        for (var i = 0; i < running.Length; i++) (await api.Arrived.WaitAsync(Limit)).ShouldBeTrue();
        using var withdrawn = new CancellationTokenSource();
        var waiting = session.ListPeers("withdrawn", withdrawn.Token);
        var next = session.ListPeers("next");

        await withdrawn.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        // It does not wait for a place to learn that.
        await session.Withdrawn(1);
        release.SetResult();
        await Task.WhenAll([.. running, next]);

        api.Requests.Count(path => path.Contains("running", StringComparison.Ordinal)).ShouldBe(4);
        api.Requests.Last().ShouldContain("next");
        api.Requests.Count.ShouldBe(5);
    }

    [Fact]
    public async Task ACallThatIsCancelled_GivesItsPlaceBack()
    {
        using var api = new Api(async (number, ct) =>
        {
            if (number <= 4) await Task.Delay(Timeout.Infinite, ct);
            return Page();
        });
        await using var session = await Session.Open(api, TimeSpan.FromMinutes(10));
        using var withdrawn = new CancellationTokenSource();
        var running = Enumerable.Range(0, 4).Select(_ => session.ListPeers("A", withdrawn.Token)).ToArray();
        for (var i = 0; i < running.Length; i++) (await api.Arrived.WaitAsync(Limit)).ShouldBeTrue();

        await withdrawn.CancelAsync();
        foreach (var call in running) await Should.ThrowAsync<OperationCanceledException>(() => call);

        // All four at the same time.
        var next = Enumerable.Range(0, 4).Select(_ => session.ListPeers("A")).ToArray();
        foreach (var answer in await Task.WhenAll(next)) answer.TryGetProperty("total", out _).ShouldBeTrue(answer.ToString());
    }

    // To withdraw a call is no fault: a user reading the log has nothing to look into.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallThatTheClientCancels_LeavesNoWarning(bool waits)
    {
        using var api = new Api(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Page();
        });
        await using var session = await Session.Open(api, Limit);
        using var withdrawn = new CancellationTokenSource();
        var calls = Enumerable.Range(0, waits ? 5 : 1).Select(_ => session.ListPeers("A", withdrawn.Token)).ToArray();
        for (var i = 0; i < Math.Min(calls.Length, 4); i++) (await api.Arrived.WaitAsync(Limit)).ShouldBeTrue();

        await withdrawn.CancelAsync();
        foreach (var call in calls) await Should.ThrowAsync<OperationCanceledException>(() => call);
        await session.Withdrawn(calls.Length);

        session.Log.ShouldAllBe(line => line.StartsWith("Information: ", StringComparison.Ordinal));
    }
}
