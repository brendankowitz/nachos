namespace Nachos.Api.Mcp;

/// <summary>
/// Holds one inner response up to a size. The write that would pass it stores nothing, cancels the inner request and fails as
/// that cancellation, which the pipeline ends quietly: no error body, no error entry. The response's PipeWriter and text
/// helpers write here too, when they flush.
/// </summary>
internal sealed class LimitedResponseBody(int limit, CancellationTokenSource request) : MemoryStream
{
    /// <summary>Whether a write was refused; it tells this stop from the caller's own cancellation.</summary>
    public bool Exceeded { get; private set; }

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
        if (Exceeded || count > limit - Length)
        {
            Exceeded = true;
            request.Cancel();
            throw new OperationCanceledException("The response reached its size limit.", request.Token);
        }
    }
}
