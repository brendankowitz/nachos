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

    // Here one token spans the end of a character and the start of the next, and the package stops inside the second
    // while counting it as consumed. A cut here stops after the last whole character.
    [Fact]
    public void ACappedEncode_EndsAfterTheLastWholeCharacter()
    {
        var text = "\u4726\u37C4\u00A3\u0C77\uD2FC\u6C19\u1984\u5688\uB3E4\uD029\u5F07";
        var all = Cl100kBaseTokenizer.Instance.EncodeToIds(text);

        var ids = Cl100kBaseTokenizer.Instance.EncodeToIds(text, 22, out _, out var consumed);

        (ids.Count, consumed).ShouldBe((20, 8));
        ids.ShouldBe(all.Take(20));
        Cl100kBaseTokenizer.Instance.Decode(ids).ShouldBe(text[..8]);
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

    // The merger rescans a piece of up to 99 bytes and keeps a heap from 100 on: pieces of one to four bytes a character
    // around that size, as they are and behind the space that joins a word's piece.
    [Theory]
    [InlineData("a", 97)]
    [InlineData("é", 48)]
    [InlineData("漢", 31)]
    [InlineData("!", 97)]
    [InlineData("🎉", 23)]
    public void GivesThePackagesIdsAroundTheMergersThreshold(string atom, int from)
    {
        for (var times = from; times <= from + 5; times++)
        {
            var piece = string.Concat(Enumerable.Repeat(atom, times));
            ShouldMatch(piece, 11);
            ShouldMatch("x " + piece + " x", 11);
        }
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData(" \r\n")]
    [InlineData(" ")]
    [InlineData("\t \u00A0")]
    [InlineData("\n\n ")]
    public void GivesThePackagesIdsOnLongWhiteSpace_WithAndWithoutAFollowingWord(string space)
    {
        foreach (var times in new[] { 1, 2, 50, 700 })
        {
            var run = string.Concat(Enumerable.Repeat(space, times));
            ShouldMatch(run, 5);
            ShouldMatch(run + "word", 5);
            ShouldMatch("word" + run + "!", 5);
        }
    }

    // Small chunk sizes cut inside a piece, and inside the tokens of one character.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(100)]
    [InlineData(512)]
    public void ChunksAsThePackagesTokenizerDoes_AtEverySize(int size)
    {
        var random = new Random(20260103);
        var ours = new MessageChunker(EmbeddingChunking.Cl100kBase(), size);
        var stock = new MessageChunker(new EmbeddingChunking(Stock.Value, 512), size);
        var bytes = new byte[1_500];
        random.NextBytes(bytes);
        foreach (var text in new[]
        {
            new string('a', 1_300),
            string.Concat(Enumerable.Range(0, 1_500).Select(_ => (char)('a' + random.Next(26)))),
            Convert.ToBase64String(bytes),
            string.Concat(Enumerable.Range(0, 600).Select(_ => (char)(0x4E00 + random.Next(3_000)))),
            string.Concat(Enumerable.Repeat("👩‍💻🎉𝔘", 120)),
            "word " + new string(' ', 900) + "word\r\n\r\n" + new string('!', 900),
        })
        {
            ours.Chunk(text).ShouldBe(stock.Chunk(text), $"size {size}, text starting {text[..10]}");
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

    // The package's tokenizer holds the vocabulary a second time, and only Decode needs it.
    [Fact]
    public void LoadsThePackagesTokenizerOnlyToDecode()
    {
        using var resource = Assembly.Load("Microsoft.ML.Tokenizers.Data.Cl100kBase")
            .GetManifestResourceStream("cl100k_base.tiktoken.deflate");
        var tokenizer = Cl100kBaseTokenizer.Create(resource);
        var decoder = (Lazy<TiktokenTokenizer>)typeof(Cl100kBaseTokenizer)
            .GetField("_decoder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tokenizer)!;

        var ids = tokenizer.EncodeToIds("tokens");
        tokenizer.CountTokens("tokens").ShouldBe(ids.Count);
        tokenizer.GetIndexByTokenCount("tokens", 1, out _, out _).ShouldBeGreaterThan(0);
        new MessageChunker(new EmbeddingChunking(tokenizer, 4), 4).Chunk("one two three four five six").Count.ShouldBeGreaterThan(1);
        decoder.IsValueCreated.ShouldBeFalse();

        tokenizer.Decode(ids).ShouldBe("tokens");
        decoder.IsValueCreated.ShouldBeTrue();
    }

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
        // The capped encode, and both capped cuts, are the package's.
        var ids = ours.EncodeToIds(text, limit, out var normalized, out var consumed);
        ids.ShouldBe(stock.EncodeToIds(text, limit, out var stockNormalized, out var stockConsumed), because);
        (normalized, consumed).ShouldBe((stockNormalized, stockConsumed), because);
        ours.EncodeToTokens(text, out _).Count.ShouldBe(tokens.Count, because);
        ours.GetIndexByTokenCount(text, limit, out _, out var fromStart)
            .ShouldBe(stock.GetIndexByTokenCount(text, limit, out _, out var stockFromStart), because);
        fromStart.ShouldBe(stockFromStart, because);
        ours.GetIndexByTokenCountFromEnd(text, limit, out _, out var fromEnd)
            .ShouldBe(stock.GetIndexByTokenCountFromEnd(text, limit, out _, out var stockFromEnd), because);
        fromEnd.ShouldBe(stockFromEnd, because);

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
