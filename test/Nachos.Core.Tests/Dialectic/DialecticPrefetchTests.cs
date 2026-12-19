using Nachos.Abstractions.Domain;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>What the dialectic prefetch reads: the conclusions derived from the explicit ones, and one query embedding.</summary>
public sealed class DialecticPrefetchTests
{
    [Fact]
    public async Task PrefetchIncludesDerivedConclusions()
    {
        // Without a generator the ranked reads are newest first, so the conclusion drawn from the explicit one, older than
        // twenty-five others, is beyond what the ranked higher-level read returns.
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var premise = await f.Memory.AddAsync("alice drinks tea");
        var drawn = await f.Memory.InsertAsync("alice prefers tea", [premise.PublicId]);
        var newer = new List<string>();
        for (var i = 0; i < 25; i++)
        {
            newer.Add((await f.Memory.InsertAsync($"deduced fact {i}")).PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync();

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([premise.PublicId]);
        var higher = document["higher_level_conclusions"]!.AsArray();
        DialecticFixture.Ids(higher).ShouldBe([.. newer.AsEnumerable().Reverse(), drawn.PublicId],
            "the ranked higher-level rows first, newest first, then the derived row the ranking left out");
        higher[^1]!["source_ids"]!.AsArray().Select(id => id!.GetValue<string>()).ShouldBe([premise.PublicId]);
    }

    [Fact]
    public async Task PrefetchDoesNotRepeatDerivedConclusionsTheRankingReturned()
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var premise = await f.Memory.AddAsync("alice drinks tea");
        var drawn = await f.Memory.InsertAsync("alice prefers tea", [premise.PublicId]);
        var other = await f.Memory.InsertAsync("alice likes rain");
        f.Chat.EnqueueText("answer");

        await f.AnswerAsync();

        // Guard (M5 Task 8): mutation — append every derived row without skipping those the ranking already returned.
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe([other.PublicId, drawn.PublicId]);
    }

    [Fact]
    public async Task PrefetchCapsTheDerivedConclusionsAtThePrefetchSize()
    {
        const int prefetch = 25; // the low level's prefetch size
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var premise = await f.Memory.AddAsync("alice drinks tea");
        var drawn = new List<string>();
        for (var i = 0; i < (2 * prefetch) + 10; i++)
        {
            drawn.Add((await f.Memory.InsertAsync($"deduced fact {i}", [premise.PublicId])).PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync();

        // Guard (M5 Task 8): mutation — pass 10000 instead of the prefetch size as the derived read's limit.
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe(
            [.. drawn.AsEnumerable().Reverse().Take(prefetch), .. drawn.Take(prefetch)],
            "the newest prefetch-size ranked rows, then only the oldest prefetch-size derived rows the ranking left out");
    }

    [Fact]
    public async Task PrefetchEmbedsTheQueryOnce()
    {
        using var f = await new DialecticFixture().SeedAsync();
        for (var i = 0; i < 3; i++)
        {
            await f.Memory.AddAsync($"explicit fact {i}");
            await f.Memory.InsertAsync($"deduced fact {i}");
        }

        f.Chat.EnqueueText("answer");
        var before = f.Memory.Embeddings.Calls;

        await f.AnswerAsync();

        f.Chat.Requests.ShouldHaveSingleItem();
        (f.Memory.Embeddings.Calls - before).ShouldBe(1, "the explicit and the higher-level reads share one embedding of the query");
    }

    [Fact]
    public async Task PrefetchWithoutHigherLevelsStillEmbedsOnce()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("explicit fact");
        f.Chat.EnqueueText("answer");
        var before = f.Memory.Embeddings.Calls;

        // Guard (M5 Task 8): mutation — embed the query for the higher-level read before checking the session allowlist.
        await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        f.Chat.Requests.ShouldHaveSingleItem();
        (f.Memory.Embeddings.Calls - before).ShouldBe(1);
    }
}
