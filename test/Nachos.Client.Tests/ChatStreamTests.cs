using System.Net;
using System.Text;
using Nachos.Abstractions.Contracts;
using Shouldly;

namespace Nachos.Client.Tests;

/// <summary>
/// The client's SSE reader (§9.1, D6): frames split anywhere on the wire parse the same, either line end is accepted,
/// comments and unknown fields are ignored, and a stream that ends before its terminal frame is an error.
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
    public async Task FramesAfterTerminal_AreNotRead()
    {
        const string body = "data: {\"done\":true}\n\ndata: not json\n\n";

        (await Parse([Encoding.UTF8.GetByteCount(body)], body)).ShouldBe(["|True|"]);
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
