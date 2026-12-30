using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Nachos.Core.Tokens;
using Nachos.Core.Tokens.O200k;
using Shouldly;

namespace Nachos.Core.Tests.Tokens;

/// <summary>Token ids, the work a count takes, and cancellation. Work is counted in steps, so nothing here is timed.</summary>
public sealed class O200kWorkTests
{
    private static readonly O200kTokenizer Tokenizer = CreateTokenizer();

    [Fact]
    public void ACancellationAtTheLastCheck_IsObserved()
    {
        // A text this short is checked before its first piece and after its last one.
        using var cancel = new CancellationTokenSource();
        var checks = 0;
        var work = new TokenizerWork(cancel.Token)
        {
            Checkpoint = () =>
            {
                if (++checks == 2)
                {
                    cancel.Cancel();
                }
            },
        };

        Should.Throw<OperationCanceledException>(() => Tokenizer.Encode("hello there", ids: null, work));
    }

    [Fact]
    public void LettersEndAtTheLastLowerCaseOrOtherLetter_WhenNoneFollowsTheCapitals() =>
        PreTokenizer.NextEnd("\u4e2dAB"u8, 0, new TokenizerWork()).ShouldBe(3);

    [Fact]
    public void TokenIds_MatchTheReferenceTokenizer()
    {
        var different = O200kReferenceTests.Cases().Where(item => !Encode(item.Text).SequenceEqual(item.Ids)).ToList();

        different.ShouldBeEmpty();
    }

    [Fact]
    public void EveryUnicodeScalar_MatchesTheReferenceTokenizer()
    {
        var blocks = O200kReferenceTests.Lines("o200k-scalars.tsv.gz").Select(line => line.Split('\t')).ToList();

        var different = blocks.Where(block => HashOfBlock(int.Parse(block[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture)) != block[1])
            .Select(block => block[0]).ToList();

        blocks.Count.ShouldBe(0x110);
        different.ShouldBeEmpty();
    }

    // Some boundaries leave the ids unchanged with this vocabulary, so the vectors cannot see them: U+017F (long s)
    // folds to s in a contraction, which the pattern takes together with the word before it.
    [Theory]
    [InlineData("a'sb", "a's")]
    [InlineData("a'\u017fb", "a'\u017f")]
    [InlineData("a'LLb", "a'LL")]
    [InlineData("a'xb", "a")]
    public void APiece_TakesItsContraction(string text, string first)
    {
        var end = PreTokenizer.NextEnd(Encoding.UTF8.GetBytes(text), 0, new TokenizerWork());

        end.ShouldBe(Encoding.UTF8.GetByteCount(first));
    }

    // Runs that make one long piece, or that a splitter could rescan over and over.
    [Theory]
    [InlineData("\u4e2d")]
    [InlineData("\u4e2d\u6587\u7684")]
    [InlineData("a")]
    [InlineData("A")]
    [InlineData("aA")]
    [InlineData("\u02b0A")]
    [InlineData(" ")]
    [InlineData(" \n")]
    [InlineData("!")]
    [InlineData("7")]
    [InlineData("\U0001F600")]
    [InlineData("\u0301")]
    public void Work_IsLinearInTheLengthOfARun(string unit)
    {
        foreach (var length in new[] { 25_000, 100_000 })
        {
            var text = string.Concat(Enumerable.Repeat(unit, length / unit.Length));
            var work = new TokenizerWork();

            Tokenizer.Encode(text, ids: null, work);

            // The bytes bound the work. Rescanning short pieces costs at most HeapThreshold steps a byte.
            work.Steps.ShouldBeLessThan(BytePairMerger.HeapThreshold * (long)Encoding.UTF8.GetByteCount(text));
            work.Steps.ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public void ALongPiece_IsMergedWithoutRescanning()
    {
        const int Characters = 100_000;
        var work = new TokenizerWork();

        Tokenizer.Encode(new string('\u4e2d', Characters), ids: null, work);

        // One piece of 300,000 bytes: a few steps a byte with the heap, about 10^10 by rescanning.
        work.Steps.ShouldBeLessThan(5L * 3 * Characters);
    }

    [Fact]
    public void Counting_IsNotStartedWhenAlreadyCancelled()
    {
        var work = new TokenizerWork(new CancellationToken(canceled: true));

        Should.Throw<OperationCanceledException>(() => Tokenizer.Encode("hello", ids: null, work));

        work.Steps.ShouldBe(0);
        Should.Throw<OperationCanceledException>(() => Tokenizer.CountTokens("", new CancellationToken(canceled: true)));
    }

    // 100,000 CJK characters are one piece: scanning takes the first 100,000 steps or so, then the heap is set up,
    // merged and read back. Cancelling at each of these points stops the count within one stride.
    [Theory]
    [InlineData(2_000)]
    [InlineData(150_000)]
    [InlineData(300_000)]
    [InlineData(500_000)]
    public void Counting_StopsWithinAStrideOfCancellation(int cancelAt)
    {
        using var cancellation = new CancellationTokenSource();
        TokenizerWork work = null!;
        work = new TokenizerWork(cancellation.Token)
        {
            Checkpoint = () =>
            {
                if (work.Steps >= cancelAt)
                {
                    cancellation.Cancel();
                }
            },
        };
        var ids = new List<int>();

        Should.Throw<OperationCanceledException>(() => Tokenizer.Encode(new string('\u4e2d', 100_000), ids, work));

        work.Steps.ShouldBeInRange(cancelAt, cancelAt + 1024);
    }

    private static int[] Encode(string text)
    {
        var ids = new List<int>();
        Tokenizer.Encode(text, ids, new TokenizerWork()).ShouldBe(ids.Count);
        return [.. ids];
    }

    private static string HashOfBlock(int block)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var ids = new List<int>();
        var line = new StringBuilder();
        for (var code = block; code < block + 0x1000; code++)
        {
            if (code is >= 0xD800 and <= 0xDFFF)
            {
                continue;
            }

            var c = char.ConvertFromUtf32(code);
            foreach (var text in new[] { $"a{c}b", $" {c}{c}1", $"'{c} A{c}\n" })
            {
                ids.Clear();
                Tokenizer.Encode(text, ids, new TokenizerWork());
                line.Clear();
                foreach (var id in ids)
                {
                    line.Append(CultureInfo.InvariantCulture, $"{id},");
                }

                digest.AppendData(Encoding.ASCII.GetBytes(line.Append(';').ToString()));
            }
        }

        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    private static O200kTokenizer CreateTokenizer()
    {
        using var resource = System.Reflection.Assembly.Load("Microsoft.ML.Tokenizers.Data.O200kBase")
            .GetManifestResourceStream("o200k_base.tiktoken.deflate");
        return TiktokenTokenCounter.CreateTokenizer(resource);
    }
}
