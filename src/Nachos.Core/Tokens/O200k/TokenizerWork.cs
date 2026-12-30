namespace Nachos.Core.Tokens.O200k;

/// <summary>
/// The steps one count has taken: scalars looked at, byte pairs compared and merge candidates handled. Every loop over the
/// input takes steps here, so cancellation is observed after a bounded amount of work, and tests can bound the work
/// without timing it. One per call.
/// </summary>
internal sealed class TokenizerWork(CancellationToken cancellationToken = default)
{
    private const int Stride = 1024;
    private int _untilCheck = Stride;

    public long Steps { get; private set; }

    /// <summary>Runs before each cancellation check, so a test can cancel part way through a count.</summary>
    internal Action? Checkpoint { get; init; }

    public void Step()
    {
        Steps++;
        if (--_untilCheck == 0)
        {
            _untilCheck = Stride;
            ThrowIfCancelled();
        }
    }

    public void ThrowIfCancelled()
    {
        Checkpoint?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
    }
}
