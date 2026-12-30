using System.Buffers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.Tokenizers;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Deriver;
using Nachos.Core.Tokens;
using Nachos.Core.Tokens.O200k;
using NSubstitute;
using Shouldly;

namespace Nachos.Core.Tests.Memory;

public sealed class ChunkingCancellationTests
{
    [Fact]
    public void Cl100k_IsCancelledInsideOnePiece()
    {
        using var cancel = new CancellationTokenSource();
        var checks = 0;
        var work = new TokenizerWork(cancel.Token) { Checkpoint = () => { if (++checks == 3) cancel.Cancel(); } };

        Should.Throw<OperationCanceledException>(() => Cl100kBaseTokenizer.Instance.Tokens(new string('a', 100_000), work));

        // The merge of this one piece takes several steps a byte; it stopped long before it was through.
        work.Steps.ShouldBeLessThan(10_000);
    }

    // The first tokenizing call of Chunk counts the content, the second reads its tokens.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Chunk_CancelledInsideATokenizingCall_StopsInThatCall(int call)
    {
        var content = string.Concat(Enumerable.Repeat("tea ", 5_000));
        var chunking = new EmbeddingChunking(Cl100kBaseTokenizer.Instance, 512);
        var whole = new List<TokenizerWork>();
        new MessageChunker(chunking, 512) { NewWork = ct => Keep(whole, new TokenizerWork(ct)) }.Chunk(content);
        using var cancel = new CancellationTokenSource();
        var works = new List<TokenizerWork>();
        var chunker = new MessageChunker(chunking, 512)
        {
            NewWork = ct =>
            {
                var (number, checks) = (works.Count + 1, 0);
                return Keep(works, new TokenizerWork(ct)
                {
                    Checkpoint = () => { if (number == call && ++checks == 3) cancel.Cancel(); },
                });
            },
        };

        Should.Throw<OperationCanceledException>(() => chunker.Chunk(content, cancel.Token));

        works.Count.ShouldBe(call);
        works[^1].Steps.ShouldBeLessThan(whole[call - 1].Steps / 2);

        static TokenizerWork Keep(List<TokenizerWork> list, TokenizerWork work)
        {
            list.Add(work);
            return work;
        }
    }

    [Fact]
    public void Chunk_CancelledBetweenChunks_CutsNoMore()
    {
        using var cancel = new CancellationTokenSource();
        var tokenizer = new LetterTokenizer { WhenCounting = cancel.Cancel };
        var chunker = new MessageChunker(new EmbeddingChunking(tokenizer, 10), 10);

        Should.Throw<OperationCanceledException>(() => chunker.Chunk(new string('a', 100), cancel.Token));

        tokenizer.Counts.ShouldBe(1);
    }

    [Fact]
    public void Chunk_CancelledWhileAHostsTokenizerCounts_ReturnsNothing()
    {
        using var cancel = new CancellationTokenSource();
        var tokenizer = new LetterTokenizer { WhenCounting = () => { }, WhenMeasuring = cancel.Cancel };
        var chunker = new MessageChunker(new EmbeddingChunking(tokenizer, 512), 512);

        // The content fits one chunk, so nothing after the count would look.
        Should.Throw<OperationCanceledException>(() => chunker.Chunk("tea", cancel.Token));
    }

    // A host's tokenizer that normalizes is cut by measuring pieces, several to a chunk; one that counts more than the
    // text's tokens is measured again with a token fewer until it fits.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void Chunk_CancelledWhileAHostsTokenizerCountsAPiece_CountsNoMore(bool normalizes, int extra)
    {
        using var cancel = new CancellationTokenSource();
        var tokenizer = new LetterTokenizer { WhenCounting = cancel.Cancel, Normalizes = normalizes, Extra = extra };
        var chunker = new MessageChunker(new EmbeddingChunking(tokenizer, 10), 10);

        Should.Throw<OperationCanceledException>(() => chunker.Chunk(new string('a', 100), cancel.Token));

        tokenizer.Counts.ShouldBe(1);
    }

    // The third piece of work is the first chunk's own count, after the whole text's count and tokens.
    [Fact]
    public void Chunk_CancelledWhileAChunkIsCounted_CutsNothing()
    {
        using var cancel = new CancellationTokenSource();
        var works = 0;
        var chunker = new MessageChunker(new EmbeddingChunking(Cl100kBaseTokenizer.Instance, 512), 512)
        {
            NewWork = ct => ++works == 3
                ? new TokenizerWork(ct) { Checkpoint = cancel.Cancel }
                : new TokenizerWork(ct),
        };
        string? first = null;

        Should.Throw<OperationCanceledException>(
            () => first = chunker.FirstChunk(string.Concat(Enumerable.Repeat("tea ", 1_000)), cancel.Token));

        first.ShouldBeNull();
        works.ShouldBe(3);
    }

    // "hello" is one token, which the merger finds without a step: the steps are the piece, its five characters and,
    // when tokens are built, that token. The last check is after all of it.
    [Fact]
    public void APiece_LooksForCancellationWhileItIsConvertedAndBuilt_AndAfterwards()
    {
        var counted = new TokenizerWork();
        var built = new TokenizerWork();
        using var cancel = new CancellationTokenSource();
        var checks = 0;
        var last = new TokenizerWork(cancel.Token)
        {
            Checkpoint = () => { if (++checks == 2) cancel.Cancel(); },
        };

        Cl100kBaseTokenizer.Instance.Count("hello", counted).ShouldBe(1);
        Cl100kBaseTokenizer.Instance.Tokens("hello", built);

        counted.Steps.ShouldBe(6);
        built.Steps.ShouldBe(7);
        Should.Throw<OperationCanceledException>(() => Cl100kBaseTokenizer.Instance.Count("hello", last));
    }

    [Fact]
    public void Chunk_WithACancelledToken_DoesNotTokenize()
    {
        var tokenizer = new SpyTokenizer();
        var chunker = new MessageChunker(new EmbeddingChunking(tokenizer, 512), 512);

        Should.Throw<OperationCanceledException>(() => chunker.Chunk("tea", new CancellationToken(canceled: true)));
        tokenizer.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Append_CancelledBeforeChunking_ChunksAndStoresNothing()
    {
        using var cancel = new CancellationTokenSource();
        var tokenizer = new SpyTokenizer();
        var counter = Substitute.For<ITokenCounter>();
        counter.Count(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cancel.Cancel();
            return 1;
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(counter);
        services.AddNachos(builder => builder.UseInMemory().UseEmbeddingGenerator(
            _ => new FlakyEmbeddingGenerator(), _ => new EmbeddingChunking(tokenizer, 512)));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IMemoryStore>();
        var service = scope.ServiceProvider.GetRequiredService<NachosService>();
        await service.GetOrCreateWorkspaceAsync("W");
        await service.GetOrCreateSessionAsync("W", "S");

        await Should.ThrowAsync<OperationCanceledException>(() =>
            service.CreateMessagesAsync("W", "S", [new MessageCreate("tea", "alice")], ct: cancel.Token));

        tokenizer.Calls.ShouldBe(0);
        (await store.Messages.ListAsync("W", "S", null, new PageRequest(1, 10), default)).Items.ShouldBeEmpty();
    }

    // One token a character; counting a piece, as the chunker does for each chunk it cuts, runs the hook.
    private sealed class LetterTokenizer : Tokenizer
    {
        public required Action WhenCounting { get; init; }

        public int Counts { get; private set; }

        // Runs when the whole text is counted.
        public Action? WhenMeasuring { get; init; }

        public bool Normalizes { get; init; }

        // What counting a piece reports beyond its tokens.
        public int Extra { get; init; }

        protected override EncodeResults<EncodedToken> EncodeToTokens(string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings)
        {
            var source = text ?? textSpan.ToString();
            return new EncodeResults<EncodedToken>
            {
                Tokens = [.. source.Select((c, i) => new EncodedToken(c, c.ToString(), new Range(i, i + 1)))],
                NormalizedText = null,
                CharsConsumed = source.Length,
            };
        }

        protected override int CountTokens(string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings)
        {
            Counts++;
            WhenCounting();
            return (text?.Length ?? textSpan.Length) + Extra;
        }

        protected override int GetIndexByTokenCount(
            string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings, bool fromEnd, out string? normalizedText,
            out int tokenCount)
        {
            WhenMeasuring?.Invoke();
            normalizedText = Normalizes ? (text ?? textSpan.ToString()).ToUpperInvariant() : null;
            tokenCount = text?.Length ?? textSpan.Length;
            return tokenCount;
        }

        public override OperationStatus Decode(IEnumerable<int> ids, Span<char> destination, out int idsConsumed, out int charsWritten) =>
            throw new NotSupportedException();
    }

    private sealed class SpyTokenizer : Tokenizer
    {
        public int Calls { get; private set; }

        protected override EncodeResults<EncodedToken> EncodeToTokens(string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings)
        {
            Calls++;
            return new EncodeResults<EncodedToken> { Tokens = [], NormalizedText = null, CharsConsumed = 0 };
        }

        public override OperationStatus Decode(IEnumerable<int> ids, Span<char> destination, out int idsConsumed, out int charsWritten) =>
            throw new NotSupportedException();
    }
}
