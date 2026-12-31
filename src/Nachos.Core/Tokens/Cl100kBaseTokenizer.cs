using System.Buffers;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;
using Nachos.Core.Tokens.O200k;

namespace Nachos.Core.Tokens;

/// <summary>The <c>cl100k_base</c> tokenizer of OpenAI's text-embedding-3 and ada-002 models, for sizing message chunks.</summary>
/// <remarks>
/// It gives the ids and offsets of <see cref="TiktokenTokenizer"/> over the same pattern and vocabulary, but merges each
/// piece with <see cref="BytePairMerger"/>: the package's merge takes time that grows with the square of a piece's
/// length, and a piece, such as a run of one letter, can be as long as the text. A token that holds part of a character
/// has the whole character in its offset.
/// </remarks>
internal sealed class Cl100kBaseTokenizer : Tokenizer
{
    // Pattern and vocabulary provenance: THIRD-PARTY-NOTICES.md.
    private const string Pattern =
        @"'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";

    private const string VocabularyResource = "cl100k_base.tiktoken.deflate";
    private const string VocabularySha256 = "05DD7477A7FEEDA8B71EB826B7E4C702E5DF6F44C35D6CE4D1EF3F7BFC8A0F36";
    private const int VocabularySize = 100_256;

    private static readonly Lazy<Cl100kBaseTokenizer> Shared = new(Create);

    private readonly Regex _pieces;
    private readonly RankTable _ranks;
    // Only Decode needs the package's tokenizer, which holds the vocabulary a second time; nothing in Nachos decodes.
    private readonly Lazy<TiktokenTokenizer> _decoder;

    private Cl100kBaseTokenizer(Regex pieces, RankTable ranks) =>
        (_pieces, _ranks, _decoder) = (pieces, ranks, new(() => CreateDecoder(pieces)));

    public static Cl100kBaseTokenizer Instance => Shared.Value;

    private static Cl100kBaseTokenizer Create()
    {
        using var resource = OpenVocabulary();
        return Create(resource);
    }

    private static Stream? OpenVocabulary() =>
        Assembly.Load("Microsoft.ML.Tokenizers.Data.Cl100kBase").GetManifestResourceStream(VocabularyResource);

    private static TiktokenTokenizer CreateDecoder(Regex pieces)
    {
        // The bytes were checked when this tokenizer was made.
        using var resource = OpenVocabulary()!;
        using var vocabulary = new DeflateStream(resource, CompressionMode.Decompress);
        // No special tokens: message text such as "<|endoftext|>" is ordinary text to size, not a control token.
        return TiktokenTokenizer.Create(
            vocabulary, new RegexPreTokenizer(pieces, specialTokens: null), normalizer: null, specialTokens: null);
    }

    // The caller owns the compressed stream, positioned at its start; the tokenizer retains no stream.
    internal static Cl100kBaseTokenizer Create(Stream? resource)
    {
        // The embedded resource name/format is not a public contract; reject changed bytes, never fall back.
        if (resource is null)
        {
            throw new InvalidOperationException("The pinned cl100k_base vocabulary resource is missing.");
        }

        if (Convert.ToHexString(SHA256.HashData(resource)) != VocabularySha256)
        {
            throw new InvalidOperationException("The embedded cl100k_base vocabulary does not match the pinned SHA-256.");
        }

        resource.Position = 0;
        using var vocabulary = new DeflateStream(resource, CompressionMode.Decompress, leaveOpen: true);
        return new Cl100kBaseTokenizer(
            new Regex(Pattern, RegexOptions.CultureInvariant), RankTable.Load(vocabulary, VocabularySize));
    }

    // Tokenizer's own members take no cancellation token; the work these are given does, and is looked at between and
    // inside pieces.
    internal int Count(ReadOnlySpan<char> text, TokenizerWork work) =>
        Encode(text, considerPreTokenization: true, tokens: null, work);

    internal IReadOnlyList<EncodedToken> Tokens(string text, TokenizerWork work)
    {
        var tokens = new List<EncodedToken>();
        Encode(text, considerPreTokenization: true, tokens, work);
        return tokens;
    }

    protected override EncodeResults<EncodedToken> EncodeToTokens(string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings)
    {
        var source = text is null ? textSpan : text.AsSpan();
        var tokens = new List<EncodedToken>();
        Encode(source, settings.ConsiderPreTokenization, tokens, new TokenizerWork());
        var consumed = source.Length;
        if (tokens.Count > settings.MaxTokenCount)
        {
            (consumed, var count) = Cut(tokens, settings.MaxTokenCount, fromEnd: false, source.Length);
            tokens.RemoveRange(count, tokens.Count - count);
        }

        return new EncodeResults<EncodedToken> { Tokens = tokens, NormalizedText = null, CharsConsumed = consumed };
    }

    protected override int CountTokens(string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings) =>
        Encode(text is null ? textSpan : text.AsSpan(), settings.ConsiderPreTokenization, tokens: null, new TokenizerWork());

    protected override int GetIndexByTokenCount(
        string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings, bool fromEnd, out string? normalizedText,
        out int tokenCount)
    {
        var source = text is null ? textSpan : text.AsSpan();
        var tokens = new List<EncodedToken>();
        Encode(source, settings.ConsiderPreTokenization, tokens, new TokenizerWork());
        normalizedText = null;
        (var index, tokenCount) = Cut(tokens, settings.MaxTokenCount, fromEnd, source.Length);
        return index;
    }

    // The longest run of tokens, from one end, that is within the limit and splits no character, and where it ends in the
    // text: the longest such prefix (or suffix) of the full token list. The package usually cuts there too, but not when
    // one token spans the end of a character and the start of the next, or around a lone surrogate.
    private static (int Index, int Count) Cut(List<EncodedToken> tokens, int limit, bool fromEnd, int length)
    {
        var (index, count) = (fromEnd ? length : 0, 0);
        for (var taken = 1; taken <= Math.Min(limit, tokens.Count); taken++)
        {
            var at = fromEnd ? tokens.Count - taken : taken - 1;
            var neighbour = fromEnd ? at - 1 : at + 1;
            var offset = tokens[at].Offset;
            var splits = neighbour >= 0 && neighbour < tokens.Count && (fromEnd
                ? tokens[neighbour].Offset.End.Value > offset.Start.Value
                : tokens[neighbour].Offset.Start.Value < offset.End.Value);
            if (!splits)
            {
                (index, count) = (fromEnd ? offset.Start.Value : offset.End.Value, taken);
            }
        }

        return (index, count);
    }

    public override OperationStatus Decode(IEnumerable<int> ids, Span<char> destination, out int idsConsumed, out int charsWritten) =>
        _decoder.Value.Decode(ids, destination, out idsConsumed, out charsWritten);

    /// <summary>The number of tokens of <paramref name="text"/>; they are added to <paramref name="tokens"/> when given.</summary>
    private int Encode(ReadOnlySpan<char> text, bool considerPreTokenization, List<EncodedToken>? tokens, TokenizerWork work)
    {
        work.ThrowIfCancelled();
        var merger = new BytePairMerger(_ranks, work);
        var count = 0;
        if (!considerPreTokenization)
        {
            count = text.IsEmpty ? 0 : EncodePiece(text, 0, merger, tokens, work);
        }
        else
        {
            foreach (var piece in _pieces.EnumerateMatches(text))
            {
                work.Step();
                count += EncodePiece(text.Slice(piece.Index, piece.Length), piece.Index, merger, tokens, work);
            }
        }

        // Cancelled during the last stretch is cancelled too.
        work.ThrowIfCancelled();
        return count;
    }

    private int EncodePiece(
        ReadOnlySpan<char> piece, int start, BytePairMerger merger, List<EncodedToken>? tokens, TokenizerWork work)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(piece.Length * 3);
        // For each byte, the first and the last-but-one index of the character it belongs to.
        var from = tokens is null ? null : ArrayPool<int>.Shared.Rent(piece.Length * 3);
        var to = tokens is null ? null : ArrayPool<int>.Shared.Rent(piece.Length * 3);
        try
        {
            var length = 0;
            for (var i = 0; i < piece.Length;)
            {
                work.Step();
                int written;
                if (Rune.DecodeFromUtf16(piece[i..], out var rune, out var chars) == OperationStatus.Done)
                {
                    written = rune.EncodeToUtf8(bytes.AsSpan(length));
                }
                else
                {
                    // A lone surrogate keeps its own three bytes, as the package encodes it.
                    chars = 1;
                    var half = piece[i];
                    bytes[length] = (byte)(0xE0 | (half >> 12));
                    bytes[length + 1] = (byte)(0x80 | ((half >> 6) & 0x3F));
                    bytes[length + 2] = (byte)(0x80 | (half & 0x3F));
                    written = 3;
                }

                if (from is not null)
                {
                    from.AsSpan(length, written).Fill(start + i);
                    to!.AsSpan(length, written).Fill(start + i + chars);
                }

                length += written;
                i += chars;
            }

            if (tokens is null)
            {
                return merger.Encode(bytes.AsSpan(0, length), ids: null);
            }

            var ids = new List<int>();
            var count = merger.Encode(bytes.AsSpan(0, length), ids);
            var at = 0;
            foreach (var id in ids)
            {
                work.Step();
                var end = at + _ranks.Length(id);
                var range = new Range(from![at], to![end - 1]);
                tokens.Add(new EncodedToken(id, piece[(range.Start.Value - start)..(range.End.Value - start)].ToString(), range));
                at = end;
            }

            return count;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            if (from is not null)
            {
                ArrayPool<int>.Shared.Return(from);
                ArrayPool<int>.Shared.Return(to!);
            }
        }
    }
}
