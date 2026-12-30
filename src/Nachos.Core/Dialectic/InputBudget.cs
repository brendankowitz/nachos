namespace Nachos.Core.Dialectic;

/// <summary>
/// What remains of one dialectic request's model input, in <see cref="ModelInputRendering"/> tokens (D22). Everything
/// sent to the model is charged here before it is sent, so the request never passes its limit.
/// </summary>
/// <remarks>Not thread-safe: one request spends it, one step at a time.</remarks>
public sealed class InputBudget
{
    private readonly int _limit;

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is negative.</exception>
    public InputBudget(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        _limit = limit;
        Remaining = limit;
    }

    public int Remaining { get; private set; }

    /// <summary>Set when a tool result left a row out because this budget, not the per-result cap, ran out.</summary>
    public bool ToolResultCut { get; internal set; }

    /// <summary>Charges <paramref name="tokens"/> when they fit; otherwise charges nothing.</summary>
    /// <returns>Whether the tokens were charged.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tokens"/> is negative.</exception>
    public bool TryCharge(int tokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        if (tokens > Remaining)
        {
            return false;
        }

        Remaining -= tokens;
        return true;
    }

    /// <summary>Returns tokens charged earlier, for input that will not be sent after all.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tokens"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">More tokens are returned than are charged.</exception>
    public void Refund(int tokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        if (tokens > _limit - Remaining)
        {
            throw new InvalidOperationException($"Cannot refund {tokens} tokens: only {_limit - Remaining} are charged.");
        }

        Remaining += tokens;
    }
}
