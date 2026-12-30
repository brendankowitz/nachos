namespace Nachos.Core.Tokens;

/// <summary>Counts content tokens without adding chat framing.</summary>
public interface ITokenCounter
{
    int Count(string text);

    /// <summary>
    /// <see cref="Count(string)"/> for a caller that may give up. A counter that can stop part way overrides this; the
    /// default only refuses to start.
    /// </summary>
    int Count(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Count(text);
    }
}
