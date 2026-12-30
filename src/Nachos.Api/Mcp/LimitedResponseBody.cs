using System.Net;

namespace Nachos.Api.Mcp;

/// <summary>
/// Holds one inner response up to a size and within what the <see cref="ResponseBudget"/> has left. The write that would pass
/// either stores nothing, cancels the inner request and fails as that cancellation, which the pipeline ends quietly: no error
/// body, no error entry. The response's PipeWriter and text helpers write here too, when they flush.
/// </summary>
internal sealed class LimitedResponseBody(int limit, ResponseCharge charge, CancellationTokenSource request) : MemoryStream
{
    private long _charged;

    /// <summary>Why a write was refused, or null; it tells this stop from the caller's own cancellation.</summary>
    public HttpRequestException? Refusal { get; private set; }

    // MemoryStream sends the other writes of a derived class, asynchronous ones included, through this one.
    public override void Write(byte[] buffer, int offset, int count)
    {
        Admit(count);
        base.Write(buffer, offset, count);
    }

    public override void WriteByte(byte value)
    {
        Admit(1);
        base.WriteByte(value);
    }

    private void Admit(int count)
    {
        Refusal ??= Refuse(Length + count);
        if (Refusal is not null)
        {
            request.Cancel();
            throw new OperationCanceledException("The response was stopped.", request.Token);
        }
    }

    // HttpClient reports its own response limit with the same error, so the client passes it on as such. The status tells the
    // tools that another try can work.
    private HttpRequestException? Refuse(long length)
    {
        if (length > limit)
        {
            return new(HttpRequestError.ConfigurationLimitExceeded, "The response is too large.");
        }

        var more = Math.Max(0, length - ResponseBudget.FreeBytes) - _charged;
        if (more > 0 && !charge.TryTake(more))
        {
            // This response will not be read, so its part goes back now: of several large ones, the last is then
            // likely to finish, though nothing guarantees it.
            SetLength(0);
            Capacity = 0;
            charge.Return(_charged);
            return new(HttpRequestError.ConfigurationLimitExceeded, "Other responses use up the bytes that large ones share.",
                statusCode: HttpStatusCode.ServiceUnavailable);
        }

        _charged += more;
        return null;
    }
}
