namespace Nachos.Core.Tokens;

/// <summary>Counts content tokens without adding chat framing.</summary>
public interface ITokenCounter
{
    int Count(string text);

    /// <summary>
    /// The most UTF-16 code units one token can stand for. Text longer than this many per token of a budget is over the
    /// budget without being counted. A counter with no such bound keeps the default.
    /// </summary>
    int MaxCharactersPerToken => int.MaxValue;
}
