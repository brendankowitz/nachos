using Microsoft.ML.Tokenizers;
using Nachos.Core.Llm;
using Nachos.Core.Tokens;
using Nachos.Core.Tokens.O200k;
using Nachos.Core.Validation;

namespace Nachos.Core.Memory;

/// <summary>
/// Splits message content into the pieces that are embedded for search (spec §11.1): at most
/// <c>min(Embeddings:ChunkTokens, EmbeddingChunking.MaxTokens)</c> tokens of the embedding model's tokenizer each, with
/// 20% of that size shared between neighbours.
/// </summary>
public sealed class MessageChunker
{
    private const int OverlapPercent = 20;

    private readonly Tokenizer _tokenizer;
    private readonly int _chunkTokens;
    private readonly int _stepTokens;

    /// <summary>What a cl100k_base call counts its work with, so a test can cancel part way through one.</summary>
    internal Func<CancellationToken, TokenizerWork> NewWork { get; init; } = static ct => new TokenizerWork(ct);

    /// <param name="chunking">The active embedding model's tokenizer and limit.</param>
    /// <param name="chunkTokens">The configured <c>Embeddings:ChunkTokens</c>; the model's limit caps it.</param>
    public MessageChunker(EmbeddingChunking chunking, int chunkTokens)
    {
        ArgumentNullException.ThrowIfNull(chunking);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkTokens, 1);
        _tokenizer = chunking.Tokenizer;
        _chunkTokens = Math.Min(chunkTokens, chunking.MaxTokens);
        _stepTokens = _chunkTokens - _chunkTokens * OverlapPercent / 100;
    }

    /// <summary>
    /// The chunks of <paramref name="content"/>, in order: none for blank content, one when it fits a chunk. Every chunk is
    /// a piece of <paramref name="content"/> itself, never the tokenizer's normalized form, and re-tokenizes to at most the
    /// chunk size, even where a cut changes how the tokenizer merges the text around it.
    /// </summary>
    /// <param name="content">The message's content.</param>
    /// <param name="cancellationToken">Looked for between chunks, and with cl100k_base inside the tokenizing too.</param>
    public IReadOnlyList<string> Chunk(string content, CancellationToken cancellationToken = default) =>
        Chunk(content, firstOnly: false, out _, cancellationToken);

    // cut: with firstOnly, whether the chunk returned ends before the content does.
    private List<string> Chunk(string content, bool firstOnly, out bool cut, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        cut = false;
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        ct.ThrowIfCancellationRequested();
        // cl100k_base is ours and can be cancelled part way; a host's own tokenizer cannot.
        var cl100k = _tokenizer as Cl100kBaseTokenizer;
        string? normalized = null;
        int tokenCount;
        if (cl100k is not null)
        {
            tokenCount = cl100k.Count(content, NewWork(ct));
        }
        // One pass counts every token and reports the normalized text (2.0.0 has no CountTokens overload that returns it).
        else
        {
            _tokenizer.GetIndexByTokenCount(content, int.MaxValue, out normalized, out tokenCount);
        }

        // A host's tokenizer cannot be stopped, so what was cancelled meanwhile is seen after each of its counts.
        ct.ThrowIfCancellationRequested();

        if (tokenCount <= _chunkTokens)
        {
            return [content];
        }

        // A normalizing tokenizer (BERT lower-cases, strips accents, spaces out CJK) reports offsets into its normalized
        // text, whose length can differ from the original, so its offsets cannot locate a cut in the original.
        return normalized is null || string.Equals(normalized, content, StringComparison.Ordinal)
            ? ChunkByTokenOffsets(content, cl100k?.Tokens(content, NewWork(ct)) ?? _tokenizer.EncodeToTokens(content, out _), firstOnly, out cut, ct)
            : ChunkByMeasuring(content, firstOnly, out cut, ct);
    }

    /// <summary>
    /// A first chunk of <paramref name="content"/>, or null when it is blank, reading only as far into it as that chunk
    /// needs and never past <see cref="InputLimits.MaxQueryCharacters"/> characters. A query is embedded as this alone, so
    /// the rest of a long one is never tokenized.
    /// </summary>
    /// <remarks>
    /// It is usually the first of <see cref="Chunk(string, CancellationToken)"/>. It need not be: a normalizing (BERT) tokenizer can cut a
    /// prefix differently from the whole text, and content past the cap is not read. An embedding query needs no exact
    /// boundary.
    /// </remarks>
    public string? FirstChunk(string content, CancellationToken cancellationToken = default) =>
        FirstChunk(content, out _, cancellationToken);

    internal string? FirstChunk(string content, out int charactersRead, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > InputLimits.MaxQueryCharacters)
        {
            // So that leading white space alone does not read as blank.
            content = content.TrimStart();
        }

        var most = Math.Min(content.Length, InputLimits.MaxQueryCharacters);
        // A chunk the token limit cut is taken; until then, take twice as much.
        for (var length = (int)Math.Min(most, _chunkTokens * 8L); ; length = (int)Math.Min(most, length * 2L))
        {
            cancellationToken.ThrowIfCancellationRequested();
            charactersRead = length < content.Length && char.IsHighSurrogate(content[length - 1]) ? length - 1 : length;
            var chunks = Chunk(content[..charactersRead], firstOnly: true, out var cut, cancellationToken);
            if (cut || length == most)
            {
                return chunks.Count == 0 ? null : chunks[0];
            }
        }
    }

    private List<string> ChunkByTokenOffsets(
        string text, IReadOnlyList<EncodedToken> tokens, bool firstOnly, out bool cut, CancellationToken ct)
    {
        cut = false;
        var chunks = new List<string>();
        var first = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var last = Math.Min(first + _chunkTokens, tokens.Count);
            var chunk = Fit(text, tokens, first, ref last, ct);
            if (!string.IsNullOrWhiteSpace(chunk))
            {
                chunks.Add(chunk);
                if (firstOnly)
                {
                    cut = last < tokens.Count;
                    return chunks;
                }
            }

            if (last >= tokens.Count)
            {
                return chunks;
            }

            first = Math.Max(first + 1, Math.Min(first + _stepTokens, last - 1));
        }
    }

    /// <summary>
    /// Cuts the original text by measuring it: each chunk is the longest piece from its start that counts within the
    /// limit, moved back to the last whitespace in its second half, and the next one starts at the latest word start that
    /// keeps about 20% of the chunk size as overlap. It needs no offsets: it counts candidate pieces, a logarithmic number
    /// of them per chunk.
    /// </summary>
    private List<string> ChunkByMeasuring(string content, bool firstOnly, out bool cut, CancellationToken ct)
    {
        cut = false;
        var overlapTokens = _chunkTokens - _stepTokens;
        var chunks = new List<string>();
        var start = SkipWhiteSpace(content, 0);
        while (start < content.Length)
        {
            ct.ThrowIfCancellationRequested();
            var end = LongestFit(content, start, ct);
            if (end < content.Length)
            {
                end = BackToWhiteSpace(content, start, end);
            }

            var chunk = content[start..end];
            if (!string.IsNullOrWhiteSpace(chunk))
            {
                chunks.Add(chunk);
                if (firstOnly)
                {
                    cut = end < content.Length;
                    return chunks;
                }
            }

            if (end >= content.Length)
            {
                break;
            }

            start = SkipWhiteSpace(content, Math.Max(OverlapStart(content, start, end, overlapTokens), NextBoundary(content, start)));
        }

        return chunks;
    }

    /// <summary>The largest end after <paramref name="start"/> whose piece counts within the limit; at least one character (or surrogate pair).</summary>
    private int LongestFit(string content, int start, CancellationToken ct)
    {
        bool Fits(int end)
        {
            var fits = _tokenizer.CountTokens(content.AsSpan(start, end - start)) <= _chunkTokens;
            ct.ThrowIfCancellationRequested();
            return fits;
        }

        var good = NextBoundary(content, start);
        if (good >= content.Length || !Fits(good))
        {
            return good;
        }

        // Gallop from a guess of a few characters per token, then bisect between the last fit and the first miss.
        var step = Math.Max(1, _chunkTokens * 4);
        var bad = -1;
        while (bad < 0)
        {
            var probe = Boundary(content, Math.Min(content.Length, good + step), good);
            if (Fits(probe))
            {
                if (probe >= content.Length)
                {
                    return probe;
                }

                good = probe;
                step *= 2;
            }
            else
            {
                bad = probe;
            }
        }

        while (bad - good > 1)
        {
            var middle = Boundary(content, good + (bad - good) / 2, good);
            if (middle <= good || middle >= bad)
            {
                break;
            }

            if (Fits(middle))
            {
                good = middle;
            }
            else
            {
                bad = middle;
            }
        }

        return good;
    }

    /// <summary>
    /// The smallest start in <c>(start, end]</c> whose piece up to <paramref name="end"/> counts at most
    /// <paramref name="overlapTokens"/>, moved forward to a word start so the overlap does not begin mid-word.
    /// </summary>
    private int OverlapStart(string content, int start, int end, int overlapTokens)
    {
        bool Fits(int from) => _tokenizer.CountTokens(content.AsSpan(from, end - from)) <= overlapTokens;

        var low = NextBoundary(content, start);
        var high = end;
        while (low < high)
        {
            var middle = Boundary(content, low + (high - low) / 2, low);
            if (middle >= high)
            {
                break;
            }

            if (Fits(middle))
            {
                high = middle;
            }
            else
            {
                low = NextBoundary(content, middle);
            }
        }

        var word = high;
        while (word < end && word > 0 && !char.IsWhiteSpace(content[word - 1]))
        {
            word++;
        }

        return word < end ? word : high;
    }

    /// <summary><paramref name="end"/> moved back to just before the last whitespace in the second half of the piece, when there is one.</summary>
    private static int BackToWhiteSpace(string content, int start, int end)
    {
        for (var i = end; i > start + (end - start) / 2; i--)
        {
            if (char.IsWhiteSpace(content[i - 1]))
            {
                return i - 1;
            }
        }

        return end;
    }

    private static int SkipWhiteSpace(string content, int index)
    {
        while (index < content.Length && char.IsWhiteSpace(content[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>The cut after the character (or surrogate pair) at <paramref name="index"/>.</summary>
    private static int NextBoundary(string content, int index) =>
        index + (char.IsHighSurrogate(content[index]) && index + 1 < content.Length && char.IsLowSurrogate(content[index + 1]) ? 2 : 1);

    /// <summary>
    /// <paramref name="index"/>, moved off the middle of a surrogate pair: back, unless that would reach
    /// <paramref name="floor"/>, else forward.
    /// </summary>
    private static int Boundary(string content, int index, int floor)
    {
        if (index >= content.Length || index == 0 || !char.IsLowSurrogate(content[index]) || !char.IsHighSurrogate(content[index - 1]))
        {
            return index;
        }

        return index - 1 > floor ? index - 1 : index + 1;
    }

    /// <summary>The text of tokens <c>[first, last)</c>, with <paramref name="last"/> lowered until it re-tokenizes within the limit.</summary>
    private string Fit(string text, IReadOnlyList<EncodedToken> tokens, int first, ref int last, CancellationToken ct)
    {
        var start = tokens[first].Offset.Start.Value;
        while (true)
        {
            var chunk = Slice(text, start, tokens[last - 1].Offset.End.Value);
            var fits = last - first == 1
                || (_tokenizer is Cl100kBaseTokenizer cl100k ? cl100k.Count(chunk, NewWork(ct)) : _tokenizer.CountTokens(chunk)) <= _chunkTokens;
            ct.ThrowIfCancellationRequested();
            if (fits)
            {
                return chunk;
            }

            last--;
        }
    }

    // A cut inside a surrogate pair would leave a lone surrogate, which does not survive a round trip to the database.
    private static string Slice(string text, int start, int end)
    {
        if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
        {
            start--;
        }

        if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
        {
            end++;
        }

        return text[start..end];
    }
}
