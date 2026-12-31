using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Api.Mcp;
using Nachos.Api.Tests.Auth;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>INV-5: the size limit of an inner response.</summary>
public sealed class McpResponseLimitTests
{
    private const int Limit = ToolClient.MaxResponseBytes;
    private const int Chunk = 64 * 1024;

    public static TheoryData<string> Writers => ["Body", "Body, array", "Body, synchronous", "BodyWriter", "WriteAsync"];

    // What an endpoint can write through. Every one must be counted.
    private static async Task WriteChunk(HttpResponse response, string writer, byte[] chunk)
    {
        switch (writer)
        {
            case "Body":
                await response.Body.WriteAsync(chunk.AsMemory());
                break;
            case "Body, array":
#pragma warning disable CA1835 // The older overload is the point.
                await response.Body.WriteAsync(chunk, 0, chunk.Length);
#pragma warning restore CA1835
                break;
            case "Body, synchronous":
                response.Body.Write(chunk);
                break;
            case "BodyWriter":
                response.BodyWriter.Write(chunk);
                await response.BodyWriter.FlushAsync();
                break;
            case "WriteAsync":
                await response.WriteAsync(new string('x', chunk.Length));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(writer));
        }
    }

    private static InProcessHandler Handler(RequestDelegate pipeline)
    {
        var captured = new InProcessPipeline();
        captured.Capture(pipeline);
        return new InProcessHandler(captured, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new McpCaller(), new ToolCall(), new ResponseCharge(new ResponseBudget()), Options.Create(new KestrelServerOptions()));
    }

    private static async Task<HttpResponseMessage> Send(InProcessHandler handler, CancellationToken ct = default)
    {
        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/v3/x");
        return await invoker.SendAsync(request, ct);
    }

    private static async Task ShouldBeTooLarge(Func<Task> send) =>
        (await Should.ThrowAsync<HttpRequestException>(send)).HttpRequestError.ShouldBe(HttpRequestError.ConfigurationLimitExceeded);

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task AWriterOverTheLimit_IsStoppedThere(string writer)
    {
        long offered = 0, stored = 0;
        var cancelled = false;
        var calls = 0;
        using var handler = Handler(async context =>
        {
            calls++;
            try
            {
                while (offered < 2L * Limit)
                {
                    offered += Chunk;
                    await WriteChunk(context.Response, writer, new byte[Chunk]);
                }
            }
            finally
            {
                (stored, cancelled) = (context.Response.Body.Length, context.RequestAborted.IsCancellationRequested);
            }
        });

        await ShouldBeTooLarge(() => Send(handler));

        offered.ShouldBe(Limit + Chunk);
        stored.ShouldBe(Limit);
        cancelled.ShouldBeTrue();
        calls.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task AResponseAtTheLimit_IsReturnedWhole(string writer)
    {
        using var handler = Handler(async context =>
        {
            for (var sent = 0; sent < Limit; sent += Chunk) await WriteChunk(context.Response, writer, new byte[Chunk]);
        });

        using var response = await Send(handler);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Length.ShouldBe(Limit);
    }

    // The last bytes reach the stream only when the response is completed.
    [Fact]
    public async Task BytesNeverFlushed_AreCountedToo()
    {
        using var handler = Handler(context =>
        {
            context.Response.BodyWriter.Write(new byte[Limit + 1]);
            return Task.CompletedTask;
        });
        await ShouldBeTooLarge(() => Send(handler));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task AnErrorBody_IsLimitedToo(HttpStatusCode status)
    {
        using var handler = Handler(async context =>
        {
            context.Response.StatusCode = (int)status;
            await context.Response.Body.WriteAsync(new byte[Limit + 1]);
        });
        await ShouldBeTooLarge(() => Send(handler));
    }

    [Fact]
    public async Task AWriterThatIgnoresTheStop_StillStoresNothingMore()
    {
        long stored = 0;
        using var handler = Handler(async context =>
        {
            await context.Response.Body.WriteAsync(new byte[Limit - 1]);
            await Should.ThrowAsync<OperationCanceledException>(async () => await context.Response.Body.WriteAsync(new byte[2]));
            // One byte would still fit, but the response has already lost a part.
            for (var i = 0; i < 3; i++)
            {
                await Should.ThrowAsync<OperationCanceledException>(async () => await context.Response.Body.WriteAsync(new byte[1]));
                Should.Throw<OperationCanceledException>(() => context.Response.Body.WriteByte(1));
            }

            stored = context.Response.Body.Length;
        });

        await ShouldBeTooLarge(() => Send(handler));

        stored.ShouldBe(Limit - 1);
    }

    [Fact]
    public async Task TheCallersOwnCancellation_IsStillACancellation()
    {
        using var caller = new CancellationTokenSource();
        using var handler = Handler(async context =>
        {
            await caller.CancelAsync();
            context.RequestAborted.IsCancellationRequested.ShouldBeTrue();
            await context.Response.Body.WriteAsync(new byte[Limit + 1]);
        });
        await Should.ThrowAsync<OperationCanceledException>(() => Send(handler, caller.Token));
    }

    [Fact]
    public async Task OverTheRealPipeline_TheToolSaysTooLarge_AndOthersAreUnaffected()
    {
        const int Calls = 4;
        var logs = new LogCapture();
        var stopped = new ConcurrentBag<(long Stored, bool Cancelled)>();
        // Stands in for the endpoint of s1.
        using var host = McpHost.Create(async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/s1/context", StringComparison.Ordinal)) return;
            try
            {
                for (var sent = 0; sent <= Limit; sent += Chunk) await context.Response.Body.WriteAsync(new byte[Chunk]);
            }
            finally
            {
                stopped.Add((context.Response.Body.Length, context.RequestAborted.IsCancellationRequested));
            }
        }, logs: logs);
        await host.SeedAll();
        logs.Entries.Clear();

        var others = Task.WhenAll(Enumerable.Range(0, Calls).Select(_ => host.Post(AuthHost.Key("admin"), McpHost.CallContext("s2"))));
        // One at a time: McpResponseBudgetTests has the parallel ones.
        for (var i = 0; i < Calls; i++)
        {
            var (_, _, body) = await host.Post(AuthHost.Key("admin"), McpHost.CallContext());
            body.ShouldContain("\"code\":\"too_large\"");
            body.ShouldContain("if this tool has arguments");
        }

        (await others).ShouldAllBe(answer => answer.Body.Contains("hello from p2", StringComparison.Ordinal));
        stopped.ShouldBe(Enumerable.Repeat(((long)Limit, true), Calls));
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task TheLargestOrdinaryContext_Fits()
    {
        const int Size = 12_600_000;
        using var handler = Handler(context => context.Response.Body.WriteAsync(new byte[Size]).AsTask());

        using var response = await Send(handler);

        (await response.Content.ReadAsByteArrayAsync()).Length.ShouldBe(Size);
        Limit.ShouldBe(16 * 1024 * 1024);
    }
}
