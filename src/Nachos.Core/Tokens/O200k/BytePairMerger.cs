using System.Buffers;

namespace Nachos.Core.Tokens.O200k;

/// <summary>
/// The byte-pair merge of one piece, with tiktoken's rule: merge the adjacent pair of lowest rank, the leftmost on a tie,
/// until no adjacent pair is in the vocabulary. A piece that is itself in the vocabulary is one token.
/// </summary>
/// <remarks>
/// Short pieces rescan for the lowest rank after each merge, which is quadratic but small. Long pieces keep the candidates
/// in a heap, ordered by (rank, offset), so a piece of n bytes costs O(n log n). One instance serves one call.
/// </remarks>
internal sealed class BytePairMerger(RankTable ranks, TokenizerWork work)
{
    /// <summary>Pieces of fewer bytes than this are rescanned; longer ones use the heap.</summary>
    internal const int HeapThreshold = 100;

    private PriorityQueue<(int Node, int Version), long>? _heap;

    /// <summary>The number of tokens of <paramref name="piece"/>; their ids are added to <paramref name="ids"/> when given.</summary>
    public int Encode(ReadOnlySpan<byte> piece, List<int>? ids)
    {
        var whole = ranks.Rank(piece);
        if (whole != RankTable.NoRank)
        {
            ids?.Add(whole);
            return 1;
        }

        return piece.Length < HeapThreshold ? Rescan(piece, ids) : Heap(piece, ids);
    }

    private int Rescan(ReadOnlySpan<byte> piece, List<int>? ids)
    {
        // Part i is piece[start[i]..start[i + 1]], and rank[i] is that of parts i and i + 1 together.
        Span<int> start = stackalloc int[HeapThreshold + 1];
        Span<int> rank = stackalloc int[HeapThreshold + 1];
        var parts = piece.Length;
        for (var i = 0; i <= parts; i++)
        {
            start[i] = i;
        }

        for (var i = 0; i < parts; i++)
        {
            rank[i] = i + 2 <= parts ? ranks.Rank(piece.Slice(i, 2)) : RankTable.NoRank;
        }

        while (true)
        {
            var best = -1;
            var lowest = RankTable.NoRank;
            for (var i = 0; i < parts - 1; i++)
            {
                work.Step();
                if (rank[i] < lowest)
                {
                    (lowest, best) = (rank[i], i);
                }
            }

            if (best < 0)
            {
                break;
            }

            start[(best + 2)..(parts + 1)].CopyTo(start[(best + 1)..]);
            rank[(best + 2)..parts].CopyTo(rank[(best + 1)..]);
            parts--;
            rank[best] = best + 2 <= parts ? ranks.Rank(piece[start[best]..start[best + 2]]) : RankTable.NoRank;
            if (best > 0)
            {
                rank[best - 1] = ranks.Rank(piece[start[best - 1]..start[best + 1]]);
            }
        }

        if (ids is not null)
        {
            for (var i = 0; i < parts; i++)
            {
                ids.Add(ranks.Rank(piece[start[i]..start[i + 1]]));
            }
        }

        return parts;
    }

    private int Heap(ReadOnlySpan<byte> piece, List<int>? ids)
    {
        var length = piece.Length;
        // A part is named by its first byte. Its version rises whenever it grows, gains a new neighbour or disappears,
        // which marks the candidates queued for it as stale.
        var next = ArrayPool<int>.Shared.Rent(length);
        var previous = ArrayPool<int>.Shared.Rent(length);
        var version = ArrayPool<int>.Shared.Rent(length);
        try
        {
            var heap = _heap ??= new PriorityQueue<(int Node, int Version), long>();
            heap.Clear();
            for (var i = 0; i < length; i++)
            {
                work.Step();
                (next[i], previous[i], version[i]) = (i + 1, i - 1, 0);
                if (i + 1 < length)
                {
                    Offer(piece, i, i + 2, 0);
                }
            }

            var parts = length;
            while (heap.TryDequeue(out var candidate, out _))
            {
                work.Step();
                var node = candidate.Node;
                if (version[node] != candidate.Version)
                {
                    continue;
                }

                var right = next[node];
                var after = next[right];
                next[node] = after;
                if (after < length)
                {
                    previous[after] = node;
                }

                version[right]++;
                version[node]++;
                parts--;
                if (after < length)
                {
                    Offer(piece, node, next[after], version[node]);
                }

                var left = previous[node];
                if (left >= 0)
                {
                    version[left]++;
                    Offer(piece, left, after, version[left]);
                }
            }

            if (ids is not null)
            {
                for (var i = 0; i < length; i = next[i])
                {
                    work.Step();
                    ids.Add(ranks.Rank(piece[i..next[i]]));
                }
            }

            return parts;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(next);
            ArrayPool<int>.Shared.Return(previous);
            ArrayPool<int>.Shared.Return(version);
        }
    }

    private void Offer(ReadOnlySpan<byte> piece, int node, int end, int version)
    {
        var rank = ranks.Rank(piece[node..end]);
        if (rank != RankTable.NoRank)
        {
            _heap!.Enqueue((node, version), ((long)rank << 32) | (uint)node);
        }
    }
}
