using System.Text;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Tokens;
using Nachos.Core.Validation;
using Shouldly;

namespace Nachos.Core.Tests;

/// <summary>Caller text over a size limit is refused, or left out, before any of it is tokenized.</summary>
public sealed class InputLimitTests
{
    /// <summary>Records what it is asked to count. One token per four characters at most.</summary>
    private sealed class SpyCounter : ITokenCounter
    {
        public List<string> Inputs { get; } = [];

        public int MaxCharactersPerToken => 4;

        public int Count(string text)
        {
            Inputs.Add(text);
            return (text.Length + 3) / 4;
        }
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
        using var f = new InMemoryServiceFixture(counter, withEmbeddings: true);
        await f.Seed();

        var refused = await Should.ThrowAsync<RequestValidationException>(() => SearchAsync(f.Service, route, TooLongQuery));

        refused.Errors.ShouldHaveSingleItem().Type.ShouldBe("string_too_long");
        counter.Inputs.ShouldBeEmpty();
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

        refused.Errors.ShouldHaveSingleItem().Type.ShouldBe(type);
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

    [Fact]
    public async Task InstructionsThatCannotFitTheBudget_AreRefusedUncounted()
    {
        var counter = new SpyCounter();
        using var f = new InMemoryServiceFixture(counter);
        var budget = new Configuration.NachosOptions().Deriver.MaxCustomInstructionsTokens;
        var text = new StringBuilder().Append('x', budget * counter.MaxCharactersPerToken + 1).ToString();

        await Should.ThrowAsync<NachosValidationException>(
            () => f.Service.GetOrCreateWorkspaceAsync("W", configuration: new WorkspaceConfiguration(CustomInstructions: text)));

        counter.Inputs.ShouldBeEmpty();
    }
}
