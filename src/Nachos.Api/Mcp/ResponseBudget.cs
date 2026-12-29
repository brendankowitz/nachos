namespace Nachos.Api.Mcp;

/// <summary>
/// The bytes of inner responses that all tool calls of this process may hold together. A call that finds it used up fails at
/// once instead of waiting, because a waiting call would keep what it already holds.
/// </summary>
internal sealed class ResponseBudget
{
    /// <summary>
    /// The least that always lets a single response of the largest size through. It is no more than that, because reading a
    /// response takes more memory than the bytes counted here, and a replica has 1 GiB.
    /// </summary>
    internal const int TotalBytes = InProcessHandler.MaxResponseBytes;

    /// <summary>What each response may have without counting, so that small calls work however many large ones run.</summary>
    internal const int FreeBytes = 256 * 1024;

    private long _held;

    public long Held => Interlocked.Read(ref _held);

    public bool TryTake(long bytes)
    {
        var held = Held;
        while (held + bytes <= TotalBytes)
        {
            var seen = Interlocked.CompareExchange(ref _held, held + bytes, held);
            if (seen == held)
            {
                return true;
            }

            held = seen;
        }

        return false;
    }

    public void Return(long bytes) => Interlocked.Add(ref _held, -bytes);
}

/// <summary>
/// What one tool call holds of the <see cref="ResponseBudget"/>. Scoped to the <c>/mcp</c> request. <see cref="McpEndpoint"/>
/// releases it when the tool call ends, not when the response has been read: the client's string and objects come after that.
/// </summary>
internal sealed class ResponseCharge(ResponseBudget budget) : IDisposable
{
    private long _taken;

    public bool TryTake(long bytes)
    {
        if (!budget.TryTake(bytes))
        {
            return false;
        }

        Interlocked.Add(ref _taken, bytes);
        return true;
    }

    public void Return(long bytes)
    {
        Interlocked.Add(ref _taken, -bytes);
        budget.Return(bytes);
    }

    public void Release() => budget.Return(Interlocked.Exchange(ref _taken, 0));

    public void Dispose() => Release();
}
