using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Nachos.Abstractions.Contracts;
using Shouldly;

namespace Nachos.Client.Tests;

/// <summary>
/// The client's SSE reader (§9.1, D6): frames split anywhere on the wire parse the same, any line end (LF, CRLF, CR) is
/// accepted, data lines join with LF, comments and unknown fields are ignored, each frame is yielded as soon as it
/// arrives, and a stream that ends before its terminal frame is an error.
/// </summary>
public sealed class ChatStreamTests
{
    private static readonly NachosClientOptions Options = new() { BaseAddress = new Uri("https://nachos.test/"), ApiKey = "nk-test" };

    /// <summary>Multi-byte UTF-8 in the deltas, a comment, unknown fields and an evidence-bearing terminal frame.</summary>
    private const string Body =
        ": keep-alive\n" +
        "data: {\"delta\":{\"content\":\"caf\u00e9 \"},\"done\":false}\n\n" +
        "event: message\nid: 7\nretry: 1000\n" +
        "data: {\"delta\":{\"content\":\"\ud83c\udf75 tea\"},\"done\":false}\n\n" +
        "data:{\"delta\":{\"content\":\"!\"},\"done\":false}\n\n" +
        "data: {\"done\":true,\"evidence\":{\"conclusions\":[],\"messages\":[],\"tool_calls\":[{\"tool_name\":\"search_conclusions\",\"tool_input\":{\"query\":\"tea\"}}],\"reasoning_trace_id\":null}}\n\n";

    private static readonly string[] Expected = ["café |False|", "🍵 tea|False|", "!|False|", "|True|search_conclusions"];

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(4242)]
    public async Task ArbitraryChunkBoundaries_ParseIdentically(int seed)
    {
        var bytes = Encoding.UTF8.GetBytes(Body);
        (await Parse([bytes.Length])).ShouldBe(Expected);
        for (var offset = 1; offset < bytes.Length; offset++)
        {
            (await Parse([offset, bytes.Length - offset])).ShouldBe(Expected, ignoreOrder: false, customMessage: $"split at byte {offset}");
        }

        var random = new Random(seed);
        for (var run = 0; run < 50; run++)
        {
            var sizes = new List<int>();
            for (var remaining = bytes.Length; remaining > 0;)
            {
                var size = Math.Min(remaining, random.Next(1, 12));
                sizes.Add(size);
                remaining -= size;
            }

            (await Parse(sizes)).ShouldBe(Expected, ignoreOrder: false, customMessage: $"seed {seed}, run {run}: {string.Join(",", sizes)}");
        }

        (await Parse(Enumerable.Repeat(1, bytes.Length).ToList())).ShouldBe(Expected, ignoreOrder: false, customMessage: "one byte at a time");
    }

    [Fact]
    public async Task CrLf_Accepted()
    {
        var crlf = Body.Replace("\n", "\r\n", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(crlf);

        (await Parse([bytes.Length], crlf)).ShouldBe(Expected);
        for (var offset = 1; offset < bytes.Length; offset++)
        {
            (await Parse([offset, bytes.Length - offset], crlf)).ShouldBe(Expected, ignoreOrder: false, customMessage: $"split at byte {offset}");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("data: {\"delta\":{\"content\":\"a\"},\"done\":false}\n\n")]
    [InlineData("data: {\"delta\":{\"content\":\"a\"},\"done\":false}\n\ndata: {\"done\":true}")]
    [InlineData("data: {\"delta\":{\"content\":\"a\"},\"done\":false}\n\ndata: {\"done\":true}\n")]
    public async Task EofBeforeDone_Throws(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);

        var error = await Should.ThrowAsync<IOException>(() => Parse([bytes.Length], body));

        error.Message.ShouldBe("The chat stream ended before its terminal frame.");
    }

    [Fact]
    public async Task BodyReadIOException_AfterCallerCancels_ThrowsWithCallerToken()
    {
        using var caller = new CancellationTokenSource();
        var stub = new StubHandler((_, _) => EventStream(new StreamContent(new BrokenStream(caller.Cancel))));
        using var http = new HttpClient(new RetryHandler { InnerHandler = stub });
        var client = new NachosHttpClient(http, Options);
        await using var frames = client.StreamChatAsync("w1", "alice", new DialecticOptions("q"), caller.Token)
            .GetAsyncEnumerator();

        var error = await Should.ThrowAsync<OperationCanceledException>(() => frames.MoveNextAsync().AsTask());

        error.CancellationToken.ShouldBe(caller.Token);
    }

    [Fact]
    public async Task KestrelAbortMidFrame_ThrowsTruncationWithoutTransportDetails()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapPost("/v3/workspaces/w1/peers/alice/chat", async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {\"delta\":{\"content\":\"first\"},\"done\":false}\n\n" +
                "data: {\"done\":", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await abort.Task.WaitAsync(context.RequestAborted);
            context.Abort();
        });
        await app.StartAsync(deadline.Token);
        using var http = new HttpClient(new RetryHandler { InnerHandler = new SocketsHttpHandler() });
        var client = new NachosHttpClient(http, new NachosClientOptions
        {
            BaseAddress = new Uri(app.Urls.Single()),
            ApiKey = "nk-test",
        });
        await using var frames = client.StreamChatAsync("w1", "alice", new DialecticOptions("q"), deadline.Token)
            .GetAsyncEnumerator();
        try
        {
            (await frames.MoveNextAsync()).ShouldBeTrue();
            frames.Current.Done.ShouldBeFalse();
            frames.Current.Delta.ShouldNotBeNull().Content.ShouldBe("first");

            abort.SetResult();
            var error = await Should.ThrowAsync<IOException>(async () => { await frames.MoveNextAsync(); });
            error.ShouldBeOfType<IOException>();
            error.Message.ShouldBe("The chat stream ended before its terminal frame.");
            error.InnerException.ShouldBeNull();
        }
        finally
        {
            abort.TrySetResult();
        }
    }

    [Fact]
    public async Task FramesAfterTerminal_AreNotRead()
    {
        const string body = "data: {\"done\":true}\n\ndata: not json\n\n";

        (await Parse([Encoding.UTF8.GetByteCount(body)], body)).ShouldBe(["|True|"]);
    }

    [Fact]
    public async Task StreamChatAsync_YieldsFirstFrameBeforeBodyCompletes()
    {
        // The server sends one event, then holds the rest of the body. The first frame must reach the caller through the
        // whole client pipeline (RetryHandler included) while the body is still open.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new GatedStream(
            Encoding.UTF8.GetBytes("data: {\"delta\":{\"content\":\"first\"},\"done\":false}\n\n"),
            Encoding.UTF8.GetBytes("data: {\"done\":true}\n\n"),
            release.Task);
        var stub = new StubHandler((_, _) => EventStream(new StreamContent(stream)));
        using var http = new HttpClient(new RetryHandler { InnerHandler = stub });
        var client = new NachosHttpClient(http, Options);

        var frames = client.StreamChatAsync("w1", "alice", new DialecticOptions("q")).GetAsyncEnumerator();
        var next = frames.MoveNextAsync().AsTask();
        try
        {
            (await next.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
            release.Task.IsCompleted.ShouldBeFalse();
            stream.Ended.ShouldBeFalse();
            frames.Current.Delta.ShouldNotBeNull().Content.ShouldBe("first");
            frames.Current.Done.ShouldBeFalse();

            release.SetResult();
            next = frames.MoveNextAsync().AsTask();
            (await next.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
            frames.Current.Done.ShouldBeTrue();
            next = frames.MoveNextAsync().AsTask();
            (await next.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeFalse();
        }
        finally
        {
            // Never leave the gate shut or a read pending: release it, let any in-flight MoveNext finish, then dispose.
            release.TrySetResult();
            await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(10)));
            await frames.DisposeAsync();
        }

        stream.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task StreamedBody_IsNotBoundByHttpClientTimeout()
    {
        // HttpClient.Timeout ends at the response headers for a streamed response; only the caller's token bounds the body.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new GatedStream(
            Encoding.UTF8.GetBytes("data: {\"delta\":{\"content\":\"first\"},\"done\":false}\n\n"),
            Encoding.UTF8.GetBytes("data: {\"done\":true}\n\n"),
            release.Task);
        var stub = new StubHandler((_, _) => EventStream(new StreamContent(stream)));
        using var http = new HttpClient(new RetryHandler { InnerHandler = stub }) { Timeout = TimeSpan.FromMilliseconds(100) };
        var client = new NachosHttpClient(http, Options);

        var frames = new List<bool>();
        var call = Task.Run(async () =>
        {
            await foreach (var frame in client.StreamChatAsync("w1", "alice", new DialecticOptions("q")))
            {
                frames.Add(frame.Done);
            }
        });
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400));
            call.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        await call.WaitAsync(TimeSpan.FromSeconds(10));
        frames.ShouldBe([false, true]);
    }

    [Fact]
    public async Task MultilineData_IsJoinedWithLf()
    {
        // Lines split between JSON tokens join into one valid frame.
        const string body =
            "data: {\"delta\":\n" +
            "data: {\"content\":\"a\"},\n" +
            "data: \"done\":false}\n\n" +
            "data: {\"done\":true}\n\n";

        (await Parse([Encoding.UTF8.GetByteCount(body)], body)).ShouldBe(["a|False|", "|True|"]);

        // Split inside a JSON string, the joining LF is a raw control character in that string, so the frame is not
        // valid JSON. Joining with nothing ("ab") or a space ("a b") would parse.
        const string inString =
            "data: {\"delta\":{\"content\":\"a\n" +
            "data: b\"},\"done\":false}\n\n" +
            "data: {\"done\":true}\n\n";

        await Should.ThrowAsync<JsonException>(() => Parse([Encoding.UTF8.GetByteCount(inString)], inString));
    }

    [Theory]
    [InlineData("data:")]
    [InlineData("data")]
    public async Task EmptyDataLine_AddsAnEmptyLineToTheEvent(string empty)
    {
        // Inside an event it contributes an empty line and does not dispatch the event early.
        var body =
            "data: {\"delta\":{\"content\":\"a\"},\n" +
            empty + "\n" +
            "data: \"done\":false}\n\n" +
            "data: {\"done\":true}\n\n";

        (await Parse([Encoding.UTF8.GetByteCount(body)], body)).ShouldBe(["a|False|", "|True|"]);

        // On its own it is an event whose data is empty: dispatched, and not a chat frame.
        var alone = empty + "\n\ndata: {\"done\":true}\n\n";

        await Should.ThrowAsync<JsonException>(() => Parse([Encoding.UTF8.GetByteCount(alone)], alone));
    }

    [Fact]
    public async Task LoneCr_Accepted()
    {
        var cr = Body.Replace("\n", "\r", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(cr);

        (await Parse([bytes.Length], cr)).ShouldBe(Expected);
        for (var offset = 1; offset < bytes.Length; offset++)
        {
            (await Parse([offset, bytes.Length - offset], cr)).ShouldBe(Expected, ignoreOrder: false, customMessage: $"split at byte {offset}");
        }
    }

    private static HttpResponseMessage EventStream(HttpContent content)
    {
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static async Task<List<string>> Parse(IReadOnlyList<int> chunkSizes, string body = Body)
    {
        var stub = new StubHandler((_, _) =>
        {
            var content = new StreamContent(new ChunkedStream(Encoding.UTF8.GetBytes(body), chunkSizes));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var client = new NachosHttpClient(new HttpClient(stub), Options);
        var frames = new List<string>();
        await foreach (var frame in client.StreamChatAsync("w1", "alice", new DialecticOptions("q")))
        {
            frames.Add($"{frame.Delta?.Content}|{frame.Done}|{string.Join(",", frame.Evidence?.ToolCalls.Select(call => call.ToolName) ?? [])}");
        }

        return frames;
    }

    /// <summary>
    /// Returns <c>first</c>, then waits for <c>gate</c> (or the read's cancellation) before returning <c>rest</c> and
    /// the end of the stream: a body whose first event arrived and whose remainder the server still holds.
    /// </summary>
    private sealed class GatedStream(byte[] first, byte[] rest, Task gate) : Stream
    {
        private int _position;

        public bool Ended { get; private set; }

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async reads only");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == first.Length)
            {
                await gate.WaitAsync(cancellationToken);
            }

            var total = first.Length + rest.Length;
            if (_position == total)
            {
                Ended = true;
                return 0;
            }

            var source = _position < first.Length ? first.AsMemory(_position) : rest.AsMemory(_position - first.Length);
            var size = Math.Min(source.Length, buffer.Length);
            source[..size].CopyTo(buffer);
            _position += size;
            return size;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Returns its bytes in reads of exactly the given sizes, as a network might deliver them.</summary>
    private sealed class ChunkedStream(byte[] bytes, IReadOnlyList<int> sizes) : Stream
    {
        private int _position;
        private int _chunk;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position == bytes.Length)
            {
                return 0;
            }

            var size = Math.Min(Math.Min(sizes[_chunk], buffer.Length), bytes.Length - _position);
            bytes.AsSpan(_position, size).CopyTo(buffer);
            _position += size;
            if (size == sizes[_chunk])
            {
                _chunk++;
            }
            else
            {
                // A short buffer took part of the chunk; the rest is the next read.
                sizes = [.. sizes.Take(_chunk), sizes[_chunk] - size, .. sizes.Skip(_chunk + 1)];
            }

            return size;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
