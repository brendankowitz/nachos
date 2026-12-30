using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-5: the bytes of inner responses that all tool calls may hold together.</summary>
public sealed class McpResponseBudgetTests
{
    private const int Total = ResponseBudget.TotalBytes;
    private const int Free = ResponseBudget.FreeBytes;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // Stands in for the endpoint of s1: whitespace, which leaves the JSON the endpoint then writes readable.
    private static Task Write(HttpContext context, int bytes)
    {
        var body = new byte[bytes];
        Array.Fill(body, (byte)' ');
        return context.Response.Body.WriteAsync(body).AsTask();
    }

    private static bool IsS1(HttpContext context) => context.Request.Path.Value!.EndsWith("/s1/context", StringComparison.Ordinal);

    [Fact]
    public void Take_StopsAtTheTotal_AndTakesNothingWhenItRefuses()
    {
        var budget = new ResponseBudget();

        budget.TryTake(Total - 1).ShouldBeTrue();
        budget.TryTake(2).ShouldBeFalse();
        budget.Held.ShouldBe(Total - 1);
        budget.TryTake(1).ShouldBeTrue();
        budget.TryTake(1).ShouldBeFalse();
        budget.Return(Total);
        budget.Held.ShouldBe(0);
        // Otherwise a response of the largest size could never be read.
        Total.ShouldBeGreaterThanOrEqualTo(ToolClient.MaxResponseBytes - Free);
    }

    [Fact]
    public async Task ManyTakers_GetExactlyTheTotal()
    {
        const int Takers = 8, Part = 64;
        for (var round = 0; round < 50; round++)
        {
            var budget = new ResponseBudget();
            using var start = new Barrier(Takers);
            var taken = await Task.WhenAll(Enumerable.Range(0, Takers).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                var got = 0L;
                while (budget.TryTake(Total / Part)) got += Total / Part;
                return got;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
            taken.Sum().ShouldBe(Total);
            budget.Held.ShouldBe(Total);
        }
    }

    [Fact]
    public async Task ManyTakers_AreNotRefusedWhileThereIsRoom()
    {
        const int Takers = 8, Each = 20_000;
        for (var round = 0; round < 10; round++)
        {
            var budget = new ResponseBudget();
            using var start = new Barrier(Takers);
            var refusals = await Task.WhenAll(Enumerable.Range(0, Takers).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                return Enumerable.Range(0, Each).Count(_ => !budget.TryTake(1));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
            refusals.ShouldAllBe(count => count == 0);
            budget.Held.ShouldBe(Takers * Each);
        }
    }

    [Fact]
    public async Task ParallelLargeCalls_StayWithinTheTotal_AndSmallOnesStillWork()
    {
        const int Large = 6, Each = Total / 3;
        var logs = new LogCapture();
        ResponseBudget budget = null!;
        long most = 0;
        int arrived = 0, refused = 0;
        var everyone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var smallDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = McpHost.Create(async context =>
        {
            if (!IsS1(context)) return;
            try
            {
                await Write(context, Each);
            }
            catch (OperationCanceledException)
            {
                context.RequestAborted.IsCancellationRequested.ShouldBeTrue();
                context.Response.Body.Length.ShouldBe(0);
                Interlocked.Increment(ref refused);
                throw;
            }
            finally
            {
                lock (logs) most = Math.Max(most, budget.Held);
                if (Interlocked.Increment(ref arrived) == Large) everyone.SetResult();
                // The large calls keep what they hold until the small ones are done.
                await smallDone.Task.WaitAsync(Patience);
            }
        }, logs: logs);
        await host.SeedAll();
        budget = host.Services.GetRequiredService<ResponseBudget>();
        logs.Entries.Clear();

        var large = Enumerable.Range(0, Large).Select(_ => host.Post(AuthHost.Key("admin"), McpHost.CallContext())).ToArray();
        await everyone.Task.WaitAsync(Patience);
        budget.TryTake(Total - budget.Held).ShouldBeTrue();
        var small = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => host.Post(AuthHost.Key("admin"), McpHost.CallContext("s2"))));
        smallDone.SetResult();
        var answers = await Task.WhenAll(large);

        small.ShouldAllBe(answer => answer.Body.Contains("hello from p2", StringComparison.Ordinal));
        most.ShouldBeInRange(Each, Total);
        // Three fit, because the first bytes of each are free. The endpoint's own answer after them may find the budget full.
        refused.ShouldBe(Large - 3);
        answers.Count(answer => answer.Body.Contains("\"code\":\"unavailable\"", StringComparison.Ordinal) &&
            answer.Body.Contains("busy with other large requests", StringComparison.Ordinal)).ShouldBeGreaterThanOrEqualTo(Large - 3);
        arrived.ShouldBe(Large);
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Warning);
    }

    // A refused call returns its part at once, so the others can use it.
    [Fact]
    public async Task ARefusedCall_GivesItsPartToTheOthersAtOnce()
    {
        const int Most = Total / 5 * 3;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        using var host = McpHost.Create(async context =>
        {
            if (!IsS1(context)) return;
            if (Interlocked.Increment(ref arrived) == 1)
            {
                await Write(context, Most);
                first.SetResult();
                await refused.Task.WaitAsync(Patience);
                await Write(context, Total - Most - 100_000);
                return;
            }

            await first.Task.WaitAsync(Patience);
            await Write(context, Total / 5);
            try
            {
                await Write(context, Most);
            }
            finally
            {
                context.Response.Body.ShouldBeAssignableTo<MemoryStream>()!.Capacity.ShouldBe(0);
                refused.SetResult();
                await done.Task.WaitAsync(Patience);
            }
        });
        await host.SeedAll();

        var calls = Enumerable.Range(0, 2).Select(_ => host.Post(AuthHost.Key("admin"), McpHost.CallContext())).ToArray();
        var winner = await (await Task.WhenAny(calls));
        done.SetResult();

        winner.Body.ShouldContain("hello from p1");
        (await Task.WhenAll(calls)).Count(answer => answer.Body.Contains("busy with", StringComparison.Ordinal)).ShouldBe(1);
        host.Services.GetRequiredService<ResponseBudget>().Held.ShouldBe(0);
    }

    [Theory]
    [InlineData("success", "hello from p1")]
    [InlineData("tool error", "\"code\":\"unavailable\"")]
    [InlineData("too large", "\"code\":\"too_large\"")]
    [InlineData("busy", "busy with other large requests")]
    [InlineData("exception", "\"code\":\"internal\"")]
    [InlineData("unreadable", "\"code\":\"internal\"")]
    public async Task ACall_HoldsItsChargeUntilItEnds_AndThenNothing(string outcome, string answer)
    {
        const int Size = 1024 * 1024;
        ResponseBudget budget = null!;
        long during = 0, before = 0;
        var others = 0;
        using var host = McpHost.Create(async context =>
        {
            if (!IsS1(context)) return;
            await Write(context, Size);
            during = budget.Held - others;
            switch (outcome)
            {
                case "tool error": throw new Abstractions.ServiceUnavailableException("x");
                case "exception": throw new InvalidOperationException("x");
                case "too large":
                    await Write(context, ToolClient.MaxResponseBytes);
                    break;
                case "busy":
                    others = (int)(Total - budget.Held);
                    budget.TryTake(others).ShouldBeTrue();
                    await Write(context, 1);
                    break;
                case "unreadable":
                    await context.Response.WriteAsync("not JSON");
                    break;
            }
        });
        var after = Observe(host, () => budget.Held, (inner, outer) => (before, _) = (inner, outer));
        await host.SeedAll();
        budget = host.Services.GetRequiredService<ResponseBudget>();

        var (_, _, body) = await host.Post(AuthHost.Key("admin"), McpHost.CallContext());

        body.ShouldContain(answer);
        during.ShouldBe(Size - Free);
        // Still held when the client has read the response and the tool is done with it, unless there is nothing to read.
        if (outcome == "busy") before.ShouldBe(others);
        else (before - others).ShouldBeGreaterThanOrEqualTo(Size - Free);
        // Released with the call, not later with the request.
        after().ShouldBe(others);
        budget.Held.ShouldBe(others);
    }

    [Fact]
    public async Task ACancelledCall_HoldsNothingAfterwards()
    {
        using var caller = new CancellationTokenSource();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ResponseBudget budget = null!;
        long during = 0;
        using var host = McpHost.Create(async context =>
        {
            if (!IsS1(context)) return;
            await Write(context, Free + 1_000);
            during = budget.Held;
            await caller.CancelAsync();
            await Task.Delay(Patience, context.RequestAborted);
        });
        _ = Observe(host, () => budget.Held, (_, _) => ended.TrySetResult());
        await host.SeedAll();
        budget = host.Services.GetRequiredService<ResponseBudget>();

        await Should.ThrowAsync<OperationCanceledException>(host.Post(AuthHost.Key("admin"), McpHost.CallContext(), ct: caller.Token));
        await ended.Task.WaitAsync(Patience);

        during.ShouldBe(1_000);
        budget.Held.ShouldBe(0);
    }

    // The handler can be used outside a tool call too.
    [Fact]
    public async Task AScope_ReleasesWhatItStillHolds()
    {
        using var host = McpHost.Create(context => Write(context, Free + 1_000));
        var budget = host.Services.GetRequiredService<ResponseBudget>();
        using (var inner = host.Inner(AuthHost.Key("admin")))
        {
            using var response = await inner.Http.GetAsync(new Uri("http://localhost/v3/workspaces/A/queue/status"));
            budget.Held.ShouldBeGreaterThanOrEqualTo(1_000);
        }

        budget.Held.ShouldBe(0);
    }

    /// <summary>Reads what is held inside the tool call, once the tool has finished, and outside it, once the call has.</summary>
    private static Func<long> Observe(AuthHost host, Func<long> held, Action<long, long> seen)
    {
        long inner = 0, outer = -1;
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            collection.PostConfigure<McpServerOptions>(options =>
            {
                var filters = options.Filters.Request.CallToolFilters;
                filters.Insert(0, next => async (request, ct) =>
                {
                    try
                    {
                        return await next(request, ct);
                    }
                    finally
                    {
                        outer = held();
                        seen(inner, outer);
                    }
                });
                filters.Add(next => async (request, ct) =>
                {
                    try
                    {
                        return await next(request, ct);
                    }
                    finally
                    {
                        inner = held();
                    }
                });
            });
        };
        return () => outer;
    }
}
