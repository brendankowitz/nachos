using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class SearchConclusionsToolTests
{
    private static JsonObject Args(string query, int? topK = null)
    {
        var arguments = new JsonObject { ["query"] = query };
        if (topK is not null)
        {
            arguments["top_k"] = topK;
        }

        return arguments;
    }

    private static async Task<string[]> SearchAsync(MemoryFixture fixture, JsonObject arguments, VisibilityPolicy? policy = null)
    {
        var result = await new SearchConclusionsTool(fixture.Conclusions)
            .InvokeAsync(ToolKit.Context(policy), arguments, CancellationToken.None);
        result.Messages.ShouldBeEmpty();
        return [.. result.Conclusions.Select(c => c.PublicId)];
    }

    [Fact]
    public async Task ALongQuery_IsEmbeddedAsItsFirstChunk()
    {
        var chunker = new MessageChunker(EmbeddingChunking.Cl100kBase(), 50);
        var query = string.Join(' ', Enumerable.Repeat("tea", 200));
        using var fixture = await new MemoryFixture().SeedAsync();
        var conclusions = new ConclusionService(fixture.Store, null, fixture.Embeddings, chunker);

        await new SearchConclusionsTool(conclusions).InvokeAsync(ToolKit.Context(), Args(query), CancellationToken.None);

        var first = chunker.FirstChunk(query).ShouldNotBeNull();
        first.Length.ShouldBeLessThan(query.Length);
        fixture.Embeddings.Inputs.ShouldHaveSingleItem().ShouldBe(first);
    }

    [Fact]
    public async Task ReadsOnlyObserverObservedCollection()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var mine = await fixture.AddAsync("alice likes tea");
        await fixture.AddAsync("bob likes tea", observer: "alice", observed: "bob");
        await fixture.AddAsync("alice says she likes tea", observer: "alice", observed: "alice");
        await fixture.AddAsync("bob says he likes tea", observer: "bob", observed: "bob");

        (await SearchAsync(fixture, Args("tea", 25))).ShouldBe([mine.PublicId]);
    }

    [Fact]
    public async Task Allowlist_ExplicitFromAllowlistedSessionsOnly()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var visible = await fixture.AddAsync("alice likes tea in S1");
        await fixture.AddAsync("alice likes tea in S2", session: "S2");
        await fixture.AddAsync("alice likes tea everywhere", session: null);
        await fixture.AddAsync("alice probably likes tea", level: ConclusionLevel.Deductive);

        (await SearchAsync(fixture, Args("tea", 25), VisibilityPolicy.Create(["S1"], null))).ShouldBe([visible.PublicId]);
        (await SearchAsync(fixture, Args("tea", 25))).Length.ShouldBe(4);
    }

    [Fact]
    public async Task TopKBounds()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        for (var i = 0; i < 12; i++)
        {
            await fixture.AddAsync($"alice likes tea number {i}");
        }

        (await SearchAsync(fixture, Args("tea", 2))).Length.ShouldBe(2);
        (await SearchAsync(fixture, Args("tea"))).Length.ShouldBe(10, "top_k defaults to 10");
        (await SearchAsync(fixture, Args("tea", 25))).Length.ShouldBe(12);
        (await SearchAsync(fixture, Args(string.Concat(Enumerable.Repeat("🍵", 1000))))).Length.ShouldBe(10,
            "the query is measured in characters, not UTF-16 code units");
        // JSON Schema's integer is any integral number, however it is spelled (as M4-2's validator reads it).
        string[] validSpellings = ["3.0", "3e0", "30e-1", "0.3e1", "3.000E+0"];
        foreach (var spelling in validSpellings)
        {
            var arguments = JsonNode.Parse($$"""{"query":"tea","top_k":{{spelling}}}""")!.AsObject();
            (await SearchAsync(fixture, arguments)).Length.ShouldBe(3, spelling);
        }

        (await SearchAsync(fixture, JsonNode.Parse("""{"query":"tea","top_k":25.0}""")!.AsObject())).Length.ShouldBe(12);

        string[] invalidSpellings =
            ["2.5", "3.0000000000000000000000000000001", "25.000000000000000000000000000001", "1e400", "1e-400", "-0.5", "26.0", "0e0", "2.5e-1"];
        JsonObject[] invalid =
        [
            Args("tea", 0),
            Args("tea", 26),
            new() { ["query"] = "tea", ["top_k"] = "5" },
            new() { ["query"] = "tea", ["top_k"] = 2.5 },
            new() { ["query"] = "tea", ["top_k"] = true },
            .. invalidSpellings.Select(spelling => JsonNode.Parse($$"""{"query":"tea","top_k":{{spelling}}}""")!.AsObject()),
            Args(""),
            Args(new string('a', 1001)),
            new() { ["top_k"] = 5 },
            new() { ["query"] = 5 },
            new() { ["query"] = "tea", ["limit"] = 5 },
        ];
        foreach (var arguments in invalid)
        {
            await Should.ThrowAsync<ToolArgumentException>(() => SearchAsync(fixture, arguments), arguments.ToJsonString());
        }
    }
}
