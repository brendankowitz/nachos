using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Nachos.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What <c>nachos mcp</c> makes of answers that the API itself does not give, or not on demand.</summary>
public sealed class McpStdioAnswerTests
{
    /// <summary>In every answer that is not Nachos's, and never in a result or a log.</summary>
    private const string Foreign = "text-of-a-gateway";

    private static async Task<(WebApplication Server, string Url)> Answering(RequestDelegate answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var server = builder.Build();
        server.Run(answer);
        await server.StartAsync();
        return (server, server.Urls.Single());
    }

    [Theory]
    [InlineData("redirect", "unavailable", "Nachos could not be reached, or its answer was lost.")]
    [InlineData("lost", "unavailable", "Nachos could not be reached, or its answer was lost.")]
    [InlineData("lost refusal", "unavailable", "Nachos could not be reached, or its answer was lost.")]
    [InlineData("busy", "unavailable", "There are too many requests.")]
    [InlineData("502", "unavailable", "Nachos, or a service behind it, gave no usable answer.")]
    [InlineData("504", "unavailable", "The answer did not come in time.")]
    [InlineData("401", "unauthorized", "")]
    [InlineData("404", "not_found", "")]
    [InlineData("page", "internal", "")]
    [InlineData("large", "too_large", "")]
    public async Task AnAnswerThatNachosDidNotGive_HasACodeOfItsOwn(string answer, string code, string detail)
    {
        var (gateway, url) = await Answering(async context =>
        {
            var response = context.Response;
            switch (answer)
            {
                case "redirect":
                    response.Redirect($"/{Foreign}");
                    return;
                case "lost" or "lost refusal":
                    if (answer == "lost refusal") response.StatusCode = StatusCodes.Status404NotFound;
                    response.ContentLength = 100;
                    await response.WriteAsync("[");
                    await response.Body.FlushAsync();
                    context.Abort();
                    return;
                case "busy":
                    response.StatusCode = StatusCodes.Status429TooManyRequests;
                    // Longer than the client waits.
                    response.Headers.RetryAfter = "3600";
                    break;
                case "large":
                    await response.Body.WriteAsync(new byte[ToolClient.MaxResponseBytes + 1]);
                    return;
                case not "page":
                    response.StatusCode = int.Parse(answer, System.Globalization.CultureInfo.InvariantCulture);
                    break;
            }

            response.ContentType = "text/html";
            await response.WriteAsync($"<html>{Foreign}</html>");
        });
        await using var _ = gateway;
        await using var server = StdioServer.Start(url, "a-good-key", "Trace");
        await server.Initialize();

        var error = (await server.Call("peer_list", new() { ["workspace_id"] = "A" })).GetProperty("structuredContent");

        error.GetProperty("code").GetString().ShouldBe(code, error.ToString());
        error.GetProperty("detail").GetString()!.ShouldStartWith(detail);
        foreach (var text in new[] { Foreign, new Uri(url).Authority, "a-good-key" })
        {
            (server.Output + server.Error).ShouldNotContain(text);
        }
    }

    // The reader of an answer names the place of a mistake in it, and there a session id is a name.
    [Fact]
    public async Task AnAnswerThatCannotBeRead_IsLogged_WithoutTheTextInIt()
    {
        var (nachos, url) = await Answering(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync($$"""{"sessions":{"{{Foreign}}":{"total_work_units":"x"} } }""");
        });
        await using var _ = nachos;
        await using var server = StdioServer.Start(url, "a-good-key", "Trace");
        await server.Initialize();

        var error = (await server.Call("workspace_queue_status", new() { ["workspace_id"] = "A" })).GetProperty("structuredContent");
        await server.CloseInput();
        (await server.Exit()).ShouldBe(0);

        error.GetProperty("code").GetString().ShouldBe("internal");
        server.Error.ShouldContain("Error: Nachos.Mcp.ToolErrors: The MCP tool workspace_queue_status failed unexpectedly.");
        server.Error.ShouldContain("System.Text.Json.JsonException");
        (server.Output + server.Error).ShouldNotContain(Foreign);
    }

    [Fact]
    public async Task AClientThatDoesNotReadTheLog_StillGetsEveryAnswer()
    {
        var (gateway, url) = await Answering(context => context.Response.WriteAsync("not JSON"));
        await using var _ = gateway;
        await using var server = StdioServer.StartIn(url, "a-good-key", new Dictionary<string, string?>(), readError: false);
        await server.Initialize();

        // Each logs an error with its stack, together many times what a pipe holds.
        for (var i = 0; i < 20; i++)
        {
            foreach (var result in await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => server.Call("peer_list", new() { ["workspace_id"] = "A" }))))
            {
                result.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("internal");
            }
        }

        await server.CloseInput();
        (await server.Exit()).ShouldBe(0);
    }

    // The change is made by then, so its result must not become an error.
    [Fact]
    public async Task AWrite_SucceedsHoweverLargeItsAnswerIs()
    {
        var (nachos, url) = await Answering(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""[{"id":"m1","peer_id":"p1","session_id":"s1","workspace_id":"A","metadata":{},"created_at":"2026-01-01T00:00:00Z","token_count":1,"content":" """);
            await context.Response.Body.WriteAsync(Encoding.ASCII.GetBytes(new string('x', ToolClient.MaxResponseBytes + 1)));
            await context.Response.WriteAsync("\"}]");
        });
        await using var _ = nachos;
        await using var server = StdioServer.Start(url, "a-good-key");
        await server.Initialize();

        var result = await server.Call("message_add", new()
        {
            ["workspace_id"] = "A", ["session_id"] = "s1",
            ["messages"] = new JsonArray(new JsonObject { ["peer_id"] = "p1", ["content"] = "x" }),
        });

        result.GetProperty("isError").GetBoolean().ShouldBeFalse(result.ToString());
        result.GetProperty("structuredContent").GetProperty("messages")[0].GetProperty("id").GetString().ShouldBe("m1");
    }

    // Its answer has nowhere to go by then, but the server must not be left with half a request.
    [Fact]
    public async Task ARequestThatRunsWhenTheInputCloses_HasTimeToFinishOnTheServer()
    {
        var arrived = new TaskCompletionSource();
        var closed = new TaskCompletionSource();
        var finished = new TaskCompletionSource<bool>();
        var (nachos, url) = await Answering(async context =>
        {
            arrived.SetResult();
            await closed.Task;
            await Task.Delay(TimeSpan.FromSeconds(0.7));
            finished.SetResult(!context.RequestAborted.IsCancellationRequested);
        });
        await using var _ = nachos;
        await using var server = StdioServer.Start(url, "a-good-key");
        await server.Initialize();
        await server.Line("""{"jsonrpc":"2.0","id":900,"method":"tools/call","params":{"name":"peer_create","arguments":{"workspace_id":"A","peer_id":"p1"}}}""");
        await arrived.Task.WaitAsync(TimeSpan.FromMinutes(1));

        await server.CloseInput();
        closed.SetResult();

        (await finished.Task.WaitAsync(TimeSpan.FromMinutes(1))).ShouldBeTrue();
        (await server.Exit()).ShouldBe(0);
    }

    [Fact]
    public async Task NoMoreThanFourCalls_RunAtTheSameTime_AndTheOthersWaitTheirTurn()
    {
        const int Limit = 4, Calls = 7;
        using var arrived = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        var (running, most) = (0, 0);
        var gate = new Lock();
        var (nachos, url) = await Answering(async context =>
        {
            lock (gate) most = Math.Max(most, ++running);
            arrived.Release();
            await release.WaitAsync(context.RequestAborted);
            lock (gate) running--;
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
        await using var _ = nachos;
        await using var server = StdioServer.Start(url, "a-good-key");
        await server.Initialize();

        var calls = Enumerable.Range(0, Calls).Select(_ => server.Call("peer_list", new() { ["workspace_id"] = "A" })).ToArray();
        for (var i = 0; i < Limit; i++) (await arrived.WaitAsync(TimeSpan.FromMinutes(1))).ShouldBeTrue();
        // Time for a fifth to arrive, if there were one. Requests that are not tool calls are answered meanwhile.
        (await server.Request("ping")).TryGetProperty("result", out var _).ShouldBeTrue();
        (await arrived.WaitAsync(TimeSpan.FromSeconds(1))).ShouldBeFalse();
        release.Release(Calls);

        foreach (var result in await Task.WhenAll(calls))
        {
            result.GetProperty("structuredContent").GetProperty("code").GetString().ShouldBe("not_found");
        }

        most.ShouldBe(Limit);
    }
}
