using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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

        private static TimeSpan Fast(TimeSpan time) => time == Timeout.InfiniteTimeSpan ? time : time / 100;
    }

    /// <summary>The server and a client that is connected to it.</summary>
    private sealed class Session(ServiceProvider provider, Task serving, CancellationTokenSource stop, McpClient client) : IAsyncDisposable
    {
        internal static async Task<Session> Open(Api api, TimeSpan callTimeout, TimeProvider? clock = null)
        {
            Pipe toServer = new(), toClient = new();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(clock ?? TimeProvider.System);
            McpCommands.AddServer(services, new Uri("http://127.0.0.1:9"), "a-good-key", _ => { }, callTimeout)
                .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());
            services.AddHttpClient("Nachos.Client").ConfigurePrimaryHttpMessageHandler(() => api);
            var provider = services.BuildServiceProvider();
            var stop = new CancellationTokenSource();
            var serving = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())).WaitAsync(Limit);
            return new(provider, serving, stop, client);
        }

        internal async Task<JsonElement> ListPeers(string workspace, CancellationToken ct = default)
        {
            var result = await client.CallToolAsync("peer_list", new Dictionary<string, object?> { ["workspace_id"] = workspace }, cancellationToken: ct).AsTask().WaitAsync(Limit, ct);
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

    private static HttpResponseMessage Page() => new(HttpStatusCode.OK) { Content = new StringContent(NoPeers, Encoding.UTF8, "application/json") };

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
}
