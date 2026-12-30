using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Microsoft.Extensions.AI;
using Nachos.Core.Configuration;
using Nachos.Core.Llm;
using Nachos.Core.Tokens;
using Nachos.Core.Validation;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Nachos.Core.Tests;

/// <summary>Caller text over a size limit is refused, or left out, before any of it is tokenized.</summary>
public sealed class InputLimitTests
{
    /// <summary>Records what it is asked to count. One token per four characters at most.</summary>
    private sealed class SpyCounter : ITokenCounter
    {
        public List<string> Inputs { get; } = [];

        public int Count(string text)
        {
            Inputs.Add(text);
            return (text.Length + 3) / 4;
        }
    }

    private sealed class CountingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly DeterministicEmbeddingGenerator _inner = new();

        public int Calls { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return _inner.GenerateAsync(values, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

        public void Dispose() => _inner.Dispose();
    }

    private static readonly string TooLongQuery = new('q', InputLimits.MaxQueryCharacters + 1);

    public static TheoryData<string> QueryRoutes() =>
        ["workspace search", "session search", "peer search", "conclusion query", "representation", "peer context", "session context"];

    private static Task SearchAsync(NachosService service, string route, string query) => route switch
    {
        "workspace search" => service.SearchWorkspaceAsync("W", new WorkspaceMessageSearchOptions(query)),
        "session search" => service.SearchSessionAsync("W", "S", new MessageSearchOptions(query)),
        "peer search" => service.SearchPeerAsync("W", "alice", new MessageSearchOptions(query)),
        "conclusion query" => service.QueryConclusionsAsync("W", new ConclusionQuery(query)),
        "representation" => service.GetRepresentationAsync("W", "alice", new PeerRepresentationGet(SearchQuery: query)),
        "peer context" => service.GetPeerContextAsync("W", "alice", new PeerContextQuery(SearchQuery: query)),
        _ => service.GetSessionContextAsync("W", "S", new SessionContextQuery(PeerTarget: "alice", SearchQuery: query)),
    };

    [Theory]
    [MemberData(nameof(QueryRoutes))]
    public async Task QueryOverTheLimit_IsRefusedUntokenized(string route)
    {
        var counter = new SpyCounter();
        using var generator = new CountingGenerator();
        using var f = new InMemoryServiceFixture(counter, withEmbeddings: true, generator);
        await f.Seed();

        var refused = await Should.ThrowAsync<RequestValidationException>(() => SearchAsync(f.Service, route, TooLongQuery));

        refused.Errors.ShouldHaveSingleItem().Type.ShouldBe("string_too_long");
        counter.Inputs.ShouldBeEmpty();
        generator.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task QueryAtTheLimit_InCharactersNotCodeUnits_IsAccepted()
    {
        using var f = new InMemoryServiceFixture(withEmbeddings: true);
        await f.Seed();
        var query = string.Concat(Enumerable.Repeat("\U0001F600", InputLimits.MaxQueryCharacters));

        await SearchAsync(f.Service, "workspace search", query);
    }

    [Theory]
    [InlineData(InputLimits.MaxPeerCardEntries + 1, 1, "too_long")]
    [InlineData(1, InputLimits.MaxPeerCardEntryCharacters + 1, "string_too_long")]
    [InlineData(21, InputLimits.MaxPeerCardEntryCharacters, "too_long")]
    public async Task CardOverALimit_IsRefused(int entries, int length, string type)
    {
        var counter = new SpyCounter();
        using var f = new InMemoryServiceFixture(counter);
        await f.Seed();
        await f.Service.GetOrCreatePeerAsync("W", "alice");

        var refused = await Should.ThrowAsync<RequestValidationException>(
            () => f.Service.SetPeerCardAsync("W", "alice", [.. Enumerable.Repeat(new string('c', length), entries)]));

        var error = refused.Errors.ShouldHaveSingleItem();
        error.Type.ShouldBe(type);
        if (entries > InputLimits.MaxPeerCardEntries)
        {
            error.Msg.ShouldBe($"List should have at most {InputLimits.MaxPeerCardEntries} items");
        }
        counter.Inputs.ShouldBeEmpty();
        (await f.Service.GetPeerCardAsync("W", "alice")).PeerCard.ShouldBeNull();
    }

    [Theory]
    [InlineData(InputLimits.MaxPeerCardEntries, 400)]
    [InlineData(20, InputLimits.MaxPeerCardEntryCharacters)]
    public async Task CardAtTheLimits_IsStored(int entries, int length)
    {
        using var f = new InMemoryServiceFixture();
        await f.Seed();
        await f.Service.GetOrCreatePeerAsync("W", "alice");

        var card = await f.Service.SetPeerCardAsync("W", "alice", [.. Enumerable.Repeat(new string('c', length), entries)]);

        card.PeerCard.ShouldNotBeNull().Count.ShouldBe(entries);
    }

    [Fact]
    public async Task CardLengths_CountCharacters_NotCodeUnits()
    {
        using var f = new InMemoryServiceFixture();
        await f.Seed();
        await f.Service.GetOrCreatePeerAsync("W", "alice");
        var entry = string.Concat(Enumerable.Repeat("\U0001F600", InputLimits.MaxPeerCardEntryCharacters));

        var card = await f.Service.SetPeerCardAsync("W", "alice", [.. Enumerable.Repeat(entry, 20)]);

        card.PeerCard.ShouldNotBeNull().Count.ShouldBe(20);
    }

    [Theory]
    [InlineData(InputLimits.MaxPeerCardEntries + 1, 1, InputLimits.MaxPeerCardEntries)]
    [InlineData(1, InputLimits.MaxPeerCardEntryCharacters + 1, 0)]
    public async Task SessionContext_OverAStoredCard_KeepsWhatFits_OrNoCard(int entries, int length, int kept)
    {
        using var f = new InMemoryServiceFixture();
        await f.Seed();
        await f.Service.GetOrCreatePeerAsync("W", "alice");
        await f.Store.PeerCards.SetAsync(
            "W", "alice", "alice", [.. Enumerable.Repeat(new string('c', length), entries)], PeerCardAuthor.Api, default);

        var context = await f.Service.GetSessionContextAsync("W", "S", new SessionContextQuery(PeerTarget: "alice"));

        if (kept == 0)
        {
            context.PeerCard.ShouldBeNull();
        }
        else
        {
            context.PeerCard.ShouldNotBeNull().Count.ShouldBe(kept);
        }
    }

    /// <summary>A card stored over the limits, by another writer or before them.</summary>
    [Fact]
    public async Task SessionContext_UsesOnlyTheLeadingEntriesThatFit_AndCountsNoOther()
    {
        var counter = new SpyCounter();
        using var f = new InMemoryServiceFixture(counter);
        await f.Seed();
        await f.Service.GetOrCreatePeerAsync("W", "alice");
        string[] stored = ["first", "second", "OVER" + new string('c', InputLimits.MaxPeerCardEntryCharacters), "last"];
        await f.Store.PeerCards.SetAsync("W", "alice", "alice", stored, PeerCardAuthor.Api, default);

        var context = await f.Service.GetSessionContextAsync("W", "S", new SessionContextQuery(PeerTarget: "alice"));

        context.PeerCard.ShouldBe(["first", "second"]);
        counter.Inputs.ShouldNotContain(text => text.StartsWith("OVER", StringComparison.Ordinal) || text == "last");
    }

    private static readonly int InstructionLimit =
        new NachosOptions().Deriver.MaxCustomInstructionsTokens * InputLimits.MaxInstructionCharactersPerToken;

    private static MessageCreate Instructed(string instructions) =>
        new("hello", "alice", Configuration: new(new(CustomInstructions: instructions)));

    private static RequestValidator Validator(ITokenCounter counter) =>
        new(Options.Create(new NachosOptions()), counter);

    [Fact]
    public void Instructions_AreRefusedOverTheCharacterLimit_Uncounted()
    {
        var counter = new SpyCounter();

        Should.Throw<NachosValidationException>(() => Validator(counter).ValidateWorkspaceConfiguration(
                new WorkspaceConfiguration(CustomInstructions: new string('x', InstructionLimit + 1))))
            .Message.ShouldContain($"{InstructionLimit} characters");
        counter.Inputs.ShouldBeEmpty();
    }

    [Fact]
    public void Instructions_AtTheCharacterLimit_AreCounted()
    {
        var counter = new SpyCounter();
        var text = new string('x', InstructionLimit);

        // Refused for its tokens, at four characters each, so it passed the character limit.
        Should.Throw<NachosValidationException>(() => Validator(counter).ValidateMessages([Instructed(text)]))
            .Message.ShouldContain("token limit");
        counter.Inputs.ShouldBe([text]);
    }

    [Fact]
    public void Instructions_ABatchRepeats_AreCountedOnce()
    {
        var counter = new SpyCounter();

        Validator(counter).ValidateMessages([.. Enumerable.Range(0, 100).Select(_ => Instructed(new string('x', 4_000)))]);

        counter.Inputs.Count.ShouldBe(1);
    }

    [Fact]
    public void TheTotalOfARequest_CountsCharacters_NotCodeUnits()
    {
        var counter = new SpyCounter();
        const int Length = 2_000;
        // Exactly the limit in characters, and twice it in UTF-16 code units.
        MessageCreate[] messages =
        [
            .. Enumerable.Range(0, InputLimits.MaxInstructionCharactersPerRequest / Length).Select(i => Instructed(
                ((char)('a' + i)).ToString() + string.Concat(Enumerable.Repeat("\U0001F600", Length - 1)))),
        ];

        Validator(counter).ValidateMessages(messages);

        counter.Inputs.Count.ShouldBe(messages.Length);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void DistinctInstructions_OfARequest_HaveATotalLimit(int over, bool refused)
    {
        var counter = new SpyCounter();
        const int Length = 5_000;
        var count = InputLimits.MaxInstructionCharactersPerRequest / Length;
        MessageCreate[] messages =
        [
            .. Enumerable.Range(0, count).Select(i => Instructed(
                ((char)('a' + i)).ToString() + new string('x', Length - 1 + (i == 0 ? over : 0)))),
        ];

        if (refused)
        {
            Should.Throw<NachosValidationException>(() => Validator(counter).ValidateMessages(messages))
                .Message.ShouldContain($"{InputLimits.MaxInstructionCharactersPerRequest} characters");
            counter.Inputs.ShouldBeEmpty();
        }
        else
        {
            Validator(counter).ValidateMessages(messages);
            counter.Inputs.Count.ShouldBe(count);
        }
    }
}
