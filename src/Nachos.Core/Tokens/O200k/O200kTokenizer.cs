using System.Buffers;
using System.Text;

namespace Nachos.Core.Tokens.O200k;

/// <summary>
/// o200k_base over ordinary text, with the token ids of tiktoken's <c>encode_ordinary</c>: special-token spellings are
/// plain text, and a lone surrogate counts as U+FFFD. Safe to share: a call keeps its state to itself.
/// </summary>
internal sealed class O200kTokenizer(RankTable ranks)
{
    public int CountTokens(string text, CancellationToken cancellationToken = default) =>
        Encode(text, ids: null, new TokenizerWork(cancellationToken));

    /// <summary>The number of tokens; their ids are added to <paramref name="ids"/> when given.</summary>
    public int Encode(string text, List<int>? ids, TokenizerWork work)
    {
        work.ThrowIfCancelled();
        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(text.Length));
        try
        {
            ReadOnlySpan<byte> utf8 = buffer.AsSpan(0, Encoding.UTF8.GetBytes(text, buffer));
            var merger = new BytePairMerger(ranks, work);
            var count = 0;
            for (var start = 0; start < utf8.Length;)
            {
                var end = PreTokenizer.NextEnd(utf8, start, work);
                count += merger.Encode(utf8[start..end], ids);
                start = end;
            }

            work.ThrowIfCancelled();
            return count;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
