using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tokens;
using Shouldly;

namespace Nachos.Core.Tests.Tokens;

/// <summary>Our cl100k encoder against the package's: the same ids and offsets, which chunks are cut by.</summary>
public sealed class Cl100kBaseEquivalenceTests
{
    private static readonly Lazy<TiktokenTokenizer> Stock = new(CreateStock);

    private static readonly string[] Atoms =
    [
        "a", "A", "e", "th", "ing", " the", "0", "7", " ", "  ", "\t", "\n", "\r\n", "!", "?", ".", ",", "'", "'s", "'LL",
        "-", "_", "/", "(", "\"", "é", "e\u0301", "ß", "İ", "ſ", "漢", "龘", "한", "ا", "क", "\u00A0", "\u2028", "\u200D",
        "\uFEFF", "½", "Ⅻ", "🎉", "👩‍💻", "𝔘", "𠜎", "\uD800", "\uDC00", "\0", "<|endoftext|>",
    ];

    [Fact]
    public void GivesThePackagesIdsOffsetsAndCounts_OnMixedText()
    {
        var random = new Random(20260101);
        for (var round = 0; round < 3000; round++)
        {
            // A few atoms per text, so that long runs of one kind occur.
            var palette = Enumerable.Range(0, 1 + random.Next(6)).Select(_ => Atoms[random.Next(Atoms.Length)]).ToArray();
            var text = new StringBuilder();
            for (var i = random.Next(round % 10 == 0 ? 600 : 60); i > 0; i--)
            {
                text.Append(palette[random.Next(palette.Length)]);
            }

            ShouldMatch(text.ToString(), 1 + random.Next(40));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("!")]
    [InlineData(" ")]
    [InlineData("漢")]
    [InlineData("🎉")]
    public void GivesThePackagesIdsOffsetsAndCounts_OnOneRepeatedPiece(string atom)
    {
        foreach (var times in new[] { 1, 99, 100, 101, 1_000, 3_000 })
        {
            ShouldMatch(string.Concat(Enumerable.Repeat(atom, times)) + "x", 7);
        }
    }

    [Fact]
    public void ChunksAsThePackagesTokenizerDoes()
    {
        var random = new Random(20260102);
        var ours = new MessageChunker(EmbeddingChunking.Cl100kBase(), 64);
        var stock = new MessageChunker(new EmbeddingChunking(Stock.Value, 512), 64);
        for (var round = 0; round < 40; round++)
        {
            var text = new StringBuilder();
            while (text.Length < 2_000)
            {
                var atom = Atoms[random.Next(Atoms.Length)];
                text.Insert(text.Length, atom, random.Next(8) == 0 ? random.Next(300) : 1);
            }

            ours.Chunk(text.ToString()).ShouldBe(stock.Chunk(text.ToString()), $"round {round}");
        }
    }

    // The package's merge takes minutes over one piece of this length; the bound is far above what ours takes on a slow host.
    [Theory]
    [InlineData('a')]
    [InlineData('!')]
    [InlineData(' ')]
    public void ChunksALongRunOfOneCharacterInSeconds(char run)
    {
        var chunker = new MessageChunker(EmbeddingChunking.Cl100kBase(), 512);
        var watch = Stopwatch.StartNew();

        chunker.Chunk(new string(run, 400_000) + "x").ShouldNotBeEmpty();

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void DecodesItsOwnIds() =>
        Cl100kBaseTokenizer.Instance.Decode(Cl100kBaseTokenizer.Instance.EncodeToIds("tokens 漢 🎉"))
            .ShouldBe("tokens 漢 🎉");

    private static void ShouldMatch(string text, int limit)
    {
        var ours = Cl100kBaseTokenizer.Instance;
        var stock = Stock.Value;
        var because = $"for: {string.Join(' ', text.Select(c => ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture)))}, limit {limit}";

        var expected = stock.EncodeToTokens(text, out _).Select(t => (t.Id, t.Offset.Start.Value, t.Offset.End.Value, t.Value));
        ours.EncodeToTokens(text, out _).Select(t => (t.Id, t.Offset.Start.Value, t.Offset.End.Value, t.Value))
            .ShouldBe(expected, because);
        ours.CountTokens(text).ShouldBe(stock.CountTokens(text), because);
        ours.GetIndexByTokenCount(text, int.MaxValue, out _, out var all).ShouldBe(text.Length, because);
        all.ShouldBe(stock.CountTokens(text), because);

        // With a limit it answers with a cut between two tokens of the whole text, on neither side of which a character is
        // split, so it is within the limit and no longer such cut is.
        var tokens = ours.EncodeToTokens(text, out _);
        var cuts = Enumerable.Range(0, tokens.Count + 1)
            .Where(n => n == 0 || n == tokens.Count || tokens[n - 1].Offset.End.Value <= tokens[n].Offset.Start.Value)
            .ToList();
        var first = cuts.Last(n => n <= limit);
        ours.GetIndexByTokenCount(text, limit, out _, out var count)
            .ShouldBe(first == 0 ? 0 : tokens[first - 1].Offset.End.Value, because);
        count.ShouldBe(first, because);
        var last = cuts.First(n => tokens.Count - n <= limit);
        ours.GetIndexByTokenCountFromEnd(text, limit, out _, out count)
            .ShouldBe(last == tokens.Count ? text.Length : tokens[last].Offset.Start.Value, because);
        count.ShouldBe(tokens.Count - last, because);
        ours.CountTokens(text, considerPreTokenization: false)
            .ShouldBe(stock.CountTokens(text, considerPreTokenization: false), because);
    }

    private static TiktokenTokenizer CreateStock()
    {
        const string Pattern =
            @"'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";
        using var resource = Assembly.Load("Microsoft.ML.Tokenizers.Data.Cl100kBase")
            .GetManifestResourceStream("cl100k_base.tiktoken.deflate")!;
        using var vocabulary = new DeflateStream(resource, CompressionMode.Decompress);
        var pieces = new RegexPreTokenizer(new Regex(Pattern, RegexOptions.CultureInvariant), specialTokens: null);
        return TiktokenTokenizer.Create(vocabulary, pieces, normalizer: null, specialTokens: null);
    }
}
