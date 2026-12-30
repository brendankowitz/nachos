using Microsoft.AspNetCore.Http.Features;

namespace Nachos.Api.Mcp;

/// <summary>
/// The body of an in-process request, with the limit that the server puts on that of any other request. As there, routing puts
/// an endpoint's own limit in its place, and what is refused is the read, so the caller has been authenticated by then. It
/// counts what is read, whether or not the length was known.
/// </summary>
/// <param name="body">What the client sends.</param>
/// <param name="limit">The server's limit, or null for none.</param>
internal sealed class LimitedRequestBody(Stream body, long? limit) : Stream, IHttpMaxRequestBodySizeFeature
{
    private long _read;

    public bool IsReadOnly => _read > 0;
    public long? MaxRequestBodySize { get; set; } = limit;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await body.ReadAsync(buffer, cancellationToken);
        _read += read;
        if (_read > MaxRequestBodySize)
        {
            // The server's own words.
            throw new BadHttpRequestException($"Request body too large. The max request body size is {MaxRequestBodySize} bytes.",
                StatusCodes.Status413PayloadTooLarge);
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
