using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary><c>POST P/chat</c> with <c>stream: true</c> (§9.1, D6): frames, headers, the first-frame rule and truncation.</summary>
public sealed class ChatSseTests : ChatApiTest
{
    private const string Minimal = """{"query":"what does alice drink?","reasoning_level":"minimal","stream":true}""";

    private const string ExpectedFrames =
        "data: {\"delta\":{\"content\":\"Al\"},\"done\":false}\n\n" +
        "data: {\"delta\":{\"content\":\"ice\"},\"done\":false}\n\n" +
        "data: {\"delta\":{\"content\":\" likes tea.\"},\"done\":false}\n\n" +
        "data: {\"done\":true}\n\n";

    [Fact]
    public async Task FramesExact()
    {
        Model = StreamingModel();
        await SeedPeers();
        await Conclude("Alice likes tea");

        var response = await ChatRaw(Minimal);

        response.Status.ShouldBe(HttpStatusCode.OK, response.Text);
        response.ContentType.ShouldBe("text/event-stream");
        response.CacheControl.ShouldBe("no-cache");
        response.Text.ShouldBe(ExpectedFrames);
    }

    [Fact]
    public async Task TerminalFrameCarriesEvidence()
    {
        Model = StreamingModel();
        await SeedPeers();
        await Conclude("Alice likes tea");

        var response = await ChatRaw(Minimal.Replace("}", ""","include_evidence":true}""", StringComparison.Ordinal));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Text);
        var frames = Frames(response.Text);
        frames[..^1].ShouldAllBe(frame => frame.ContainsKey("delta") && !frame.ContainsKey("evidence"));
        var terminal = frames[^1];
        terminal["done"]!.GetValue<bool>().ShouldBeTrue();
        terminal.ContainsKey("delta").ShouldBeFalse();
        var evidence = terminal["evidence"].ShouldBeOfType<JsonObject>();
        evidence["conclusions"]!.AsArray().Select(c => c!["content"]!.GetValue<string>()).ShouldContain("Alice likes tea");
        evidence["tool_calls"]!.AsArray().Select(c => c!["tool_name"]!.GetValue<string>()).ShouldContain("search_conclusions");
    }

    [Theory]
    [InlineData("""{"query":"anything?","stream":true}""")]
    [InlineData("""{"query":"anything?","stream":true,"response_format":{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}}""")]
    public async Task NothingRead_OnlyTerminalFrame(string body)
    {
        await SeedPeers();

        var response = await ChatRaw(body);

        response.Status.ShouldBe(HttpStatusCode.OK, response.Text);
        response.ContentType.ShouldBe("text/event-stream");
        response.Text.ShouldBe("data: {\"done\":true}\n\n");
    }

    [Fact]
    public async Task ClientDisconnect_CancelsModelCall()
    {
        Model = new ScriptedChatClient().EnqueueBlockUntilCancelled();
        await SeedPeers();
        using var cancel = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent("""{"query":"q","stream":true}""", Encoding.UTF8, "application/json"),
        };

        var sending = Client.SendAsync(request, cancel.Token);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Model.Requests.Count == 0)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "the model was never called");
            await Task.Delay(10);
        }

        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => sending);
        await Model.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("structured")]
    [InlineData("session")]
    [InlineData("model")]
    public async Task ErrorBeforeFirstFrame_IsNormalJsonError(string failure)
    {
        var body = """{"query":"what does alice drink?","stream":true}""";
        HttpStatusCode expected;
        switch (failure)
        {
            case "structured":
                Model = new ScriptedChatClient()
                    .EnqueueToolCall("search_conclusions", new JsonObject { ["query"] = "tea" })
                    .EnqueueText("not json")
                    .EnqueueText("still not json");
                body = """{"query":"what does alice drink?","stream":true,"reasoning_level":"minimal","response_format":{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}}""";
                expected = HttpStatusCode.UnprocessableEntity;
                break;
            case "session":
                Model = new ScriptedChatClient();
                body = """{"query":"what does alice drink?","stream":true,"session_id":"missing"}""";
                expected = HttpStatusCode.NotFound;
                break;
            default:
                NoModel = true;
                expected = HttpStatusCode.ServiceUnavailable;
                break;
        }

        await SeedPeers();
        await Conclude("Alice likes tea");

        var response = await ChatRaw(body);

        response.Status.ShouldBe(expected, response.Text);
        response.ContentType.ShouldBe("application/json");
        response.Text.ShouldNotContain("data:");
        JsonDocument.Parse(response.Text).RootElement.GetProperty("status").GetInt32().ShouldBe((int)expected);
    }

    [Fact]
    public async Task FailureAfterFirstFrame_AbortsWithoutTerminalFrame()
    {
        var model = new BreaksMidStream(new ScriptedChatClient()
            .EnqueueToolCall("search_conclusions", new JsonObject { ["query"] = "tea" }));
        Services = services => UseChatClient(services, model);
        await SeedPeers();
        await Conclude("Alice likes tea");
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(Minimal, Encoding.UTF8, "application/json"),
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("text/event-stream");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        const string expectedFirstFrame = "data: {\"delta\":{\"content\":\"partial\"},\"done\":false}\n\n";
        var firstFrame = new byte[Encoding.UTF8.GetByteCount(expectedFirstFrame)];
        await stream.ReadExactlyAsync(firstFrame, deadline.Token);
        Encoding.UTF8.GetString(firstFrame).ShouldBe(expectedFirstFrame);

        // TestServer can discard flushed but unread bytes when the endpoint aborts.
        model.BreakStream();
        using var received = new MemoryStream();
        var failure = await Record.ExceptionAsync(() => stream.CopyToAsync(received, deadline.Token));

        failure.ShouldNotBeNull("the aborted stream ended as if it were complete");
        deadline.IsCancellationRequested.ShouldBeFalse("reading timed out instead of observing the abort");
        Encoding.UTF8.GetString(received.ToArray()).ShouldNotContain("\"done\":true");
    }

    [Fact]
    public async Task ArbitraryWireFragmentation_RawHttp()
    {
        Model = StreamingModel();
        var factory = CreateFactory();
        try
        {
            factory.UseKestrel(0);
            factory.StartServer();
            var address = new Uri(factory.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>().ShouldNotBeNull().Addresses.First());
            using (var seed = new HttpClient { BaseAddress = address })
            {
                await Seed(seed, "/v3/workspaces", """{"id":"w"}""");
                await Seed(seed, W + "/sessions", """{"id":"s"}""");
                await Seed(seed, W + "/peers", """{"id":"alice"}""");
                await Seed(seed, C, """{"conclusions":[{"content":"Alice likes tea","observer_id":"alice","observed_id":"alice"}]}""");
            }

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, address.Port);
            await using var stream = tcp.GetStream();
            var payload = Encoding.UTF8.GetBytes(Minimal);
            var head = $"POST {Chat} HTTP/1.1\r\nHost: localhost:{address.Port}\r\nContent-Type: application/json\r\n" +
                $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(payload);

            var raw = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one) == 1)
            {
                raw.Add(one[0]);
            }

            var (headers, body) = SplitHttp([.. raw]);
            headers.ShouldStartWith("HTTP/1.1 200");
            headers.ShouldContain("Content-Type: text/event-stream", Case.Insensitive);
            headers.ShouldContain("Cache-Control: no-cache", Case.Insensitive);
            body.ShouldBe(ExpectedFrames);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    private static ScriptedChatClient StreamingModel() => new ScriptedChatClient()
        .EnqueueToolCall("search_conclusions", new JsonObject { ["query"] = "tea" })
        .EnqueueStream("Al", "ice", " likes tea.");

    private static async Task Seed(HttpClient client, string path, string body)
    {
        using var response = await client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync());
    }

    /// <summary>The header block and the de-chunked body of a raw HTTP/1.1 response.</summary>
    private static (string Headers, string Body) SplitHttp(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        split.ShouldBeGreaterThan(0);
        var headers = text[..split];
        var rest = text[(split + 4)..];
        if (!headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
        {
            return (headers, rest);
        }

        var body = new StringBuilder();
        var position = 0;
        while (true)
        {
            var lineEnd = rest.IndexOf("\r\n", position, StringComparison.Ordinal);
            var size = Convert.ToInt32(rest[position..lineEnd].Split(';')[0], 16);
            position = lineEnd + 2;
            if (size == 0)
            {
                return (headers, body.ToString());
            }

            // The frames are ASCII, so a chunk's byte size is its character count.
            body.Append(rest, position, size);
            position += size + 2;
        }
    }

    /// <summary>Delegates to a script, then yields one streamed update and waits for <see cref="BreakStream"/>.</summary>
    private sealed class BreaksMidStream(ScriptedChatClient script) : IChatClient
    {
        private readonly TaskCompletionSource _break = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BreakStream() => _break.SetResult();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => script.GetResponseAsync(messages, options, cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            await _break.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("The model stream broke.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
