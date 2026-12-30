using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace Nachos.Core.Tokens.O200k;

/// <summary>The vocabulary: byte sequence to rank. Immutable, so one instance serves every caller.</summary>
internal sealed class RankTable
{
    public const int NoRank = int.MaxValue;

    private const int Size = 199_998;

    private readonly Dictionary<byte[], int>.AlternateLookup<ReadOnlySpan<byte>> _ranks;
    private readonly int _longestToken;

    private RankTable(Dictionary<byte[], int> ranks, int longestToken)
    {
        _ranks = ranks.GetAlternateLookup<ReadOnlySpan<byte>>();
        _longestToken = longestToken;
    }

    public int Rank(ReadOnlySpan<byte> bytes) =>
        bytes.Length <= _longestToken && _ranks.TryGetValue(bytes, out var rank) ? rank : NoRank;

    /// <summary>Reads the package's form of the vocabulary: a capacity line, then one base64 token per line, in rank order.</summary>
    public static RankTable Load(Stream vocabulary)
    {
        using var reader = new StreamReader(vocabulary, Encoding.ASCII, leaveOpen: true);
        _ = reader.ReadLine();
        var ranks = new Dictionary<byte[], int>(Size, new Bytes());
        var longest = 0;
        Span<byte> token = stackalloc byte[1024];
        Span<byte> line = stackalloc byte[1400];
        while (reader.ReadLine() is { } encoded)
        {
            var length = Encoding.ASCII.GetBytes(encoded, line);
            if (Base64.DecodeFromUtf8(line[..length], token, out _, out var written) != OperationStatus.Done
                || !ranks.TryAdd(token[..written].ToArray(), ranks.Count))
            {
                throw new InvalidOperationException("The o200k_base vocabulary is malformed.");
            }

            longest = Math.Max(longest, written);
        }

        return ranks.Count == Size
            ? new RankTable(ranks, longest)
            : throw new InvalidOperationException("The o200k_base vocabulary is incomplete.");
    }

    private sealed class Bytes : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => GetHashCode((ReadOnlySpan<byte>)obj);

        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }
}
