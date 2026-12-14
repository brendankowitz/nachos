using Nachos.Abstractions;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class DialecticServiceTests
{
    [Fact]
    public async Task RankedRepresentation_ExposesConclusionsBestFirst()
    {
        using var f = await new MemoryFixture().SeedAsync();
        await f.AddAsync("old match");
        await f.AddAsync("newer");
        await f.AddAsync("newest");

        var ranked = await f.Representations.RankAsync(MemoryFixture.W, "bob", "alice", VisibilityPolicy.Unrestricted,
            new(MaxConclusions: 2, SearchQuery: "old match", SearchTopK: 1), default);

        // The semantic match ranks first, then the newest conclusion; the capped one is left out.
        ranked.Conclusions.Select(c => c.Content).ShouldBe(["old match", "newest"]);
        ranked.Conclusions.Count.ShouldBe(ranked.Count);
    }
}
