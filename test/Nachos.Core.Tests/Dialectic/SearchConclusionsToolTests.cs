using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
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

        JsonObject[] invalid =
        [
            Args("tea", 0),
            Args("tea", 26),
            new() { ["query"] = "tea", ["top_k"] = "5" },
            new() { ["query"] = "tea", ["top_k"] = 2.5 },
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
