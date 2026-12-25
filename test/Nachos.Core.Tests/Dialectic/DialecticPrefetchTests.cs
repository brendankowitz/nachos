using Nachos.Abstractions.Domain;
using Nachos.Core.Tests.Memory;
using Nachos.DataLayer.InMemory;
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
        DialecticFixture.Ids(higher).ShouldBe([.. newer.AsEnumerable().Reverse().Take(24), drawn.PublicId],
            "the ranked higher-level rows first, newest first, one fewer than the cap, then the derived row the ranking left out");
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

    [Theory]
    [InlineData("minimal", 10)]
    [InlineData("low", 25)]
    public async Task PrefetchKeepsTheHigherLevelSectionWithinThePrefetchSize(string level, int prefetch)
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var premise = await f.Memory.AddAsync("alice drinks tea");
        var drawn = new List<string>();
        for (var i = 0; i < (2 * prefetch) + 10; i++)
        {
            drawn.Add((await f.Memory.InsertAsync($"deduced fact {i}", [premise.PublicId])).PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(level: level));

        // Guard (M5 Task 8): mutation — append the derived rows to the ranked ones with no combined cap. The ranking
        // returns the newest rows, so the oldest derived ones are the extra rows.
        var reserve = prefetch / 2;
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe(
            [.. drawn.AsEnumerable().Reverse().Take(prefetch - reserve), .. drawn.Take(reserve)],
            "at most the prefetch size in all: the newest ranked rows, then the derived rows' reserve of the oldest");
    }

    [Theory]
    [InlineData("minimal", 10)]
    [InlineData("low", 25)]
    public async Task PrefetchReservesSlotsForDerivedConclusionsWhenTheRankingFillsTheCap(string level, int prefetch)
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var premise = await f.Memory.AddAsync("alice drinks tea");
        var reserve = prefetch / 2;
        var drawn = new List<string>();
        for (var i = 0; i < reserve + 3; i++)
        {
            drawn.Add((await f.Memory.InsertAsync($"drawn fact {i}", [premise.PublicId])).PublicId);
        }

        var newer = new List<string>();
        for (var i = 0; i < prefetch + 3; i++)
        {
            newer.Add((await f.Memory.InsertAsync($"deduced fact {i}")).PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(level: level));

        // Guard (M5 Task 8): mutation — give the ranked rows the whole cap, so the derived rows never reach the model.
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe(
            [.. newer.AsEnumerable().Reverse().Take(prefetch - reserve), .. drawn.Take(reserve)],
            "the ranking fills the cap, yet the derived rows keep their reserve");
    }

    [Theory]
    [InlineData("minimal", 10)]
    [InlineData("low", 25)]
    public async Task PrefetchBackfillsTheDerivedReserveItDoesNotUse(string level, int prefetch)
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var premise = await f.Memory.AddAsync("alice drinks tea");
        var drawn = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            drawn.Add((await f.Memory.InsertAsync($"drawn fact {i}", [premise.PublicId])).PublicId);
        }

        var newer = new List<string>();
        for (var i = 0; i < prefetch + 3; i++)
        {
            newer.Add((await f.Memory.InsertAsync($"deduced fact {i}")).PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(level: level));

        // Guard (M5 Task 8): mutation — always cut the ranked rows to prefetch - reserve, leaving the unused reserve empty.
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe(
            [.. newer.AsEnumerable().Reverse().Take(prefetch - 2), .. drawn],
            "the two derived rows use two slots; the ranked rows take the rest of the cap");
    }

    [Theory]
    [InlineData("minimal", 10)]
    [InlineData("low", 25)]
    public async Task PrefetchFillsUnusedRankedSlotsWithDerivedConclusions(string level, int prefetch)
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var oldExplicit = new List<string>();
        for (var i = 0; i < prefetch + 3; i++)
        {
            oldExplicit.Add((await f.Memory.AddAsync($"old explicit {i}")).PublicId);
        }

        var premise = await f.Memory.AddAsync("new explicit premise");
        for (var i = 1; i < prefetch; i++)
        {
            await f.Memory.AddAsync($"new explicit {i}");
        }

        var store = (InMemoryMemoryStore)f.Memory.Store;
        // Synthetic data: production never stores explicit conclusions with sources; this pins the take - ranked.Count branch.
        foreach (var citingId in oldExplicit)
        {
            store.SeedConclusionSource(MemoryFixture.W, citingId, premise.PublicId);
        }

        var ranked = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            ranked.Add((await f.Memory.AddAsync($"ranked deductive {i}", level: ConclusionLevel.Deductive)).PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(level: level));

        // Guard (M5 Task 8 r-m5-8): mutation — derivedTake uses take / 2 instead of Math.Max(take / 2, take - ranked.Count).
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe(
            [.. ranked.AsEnumerable().Reverse(), .. oldExplicit.Take(prefetch - 2)],
            "the two ranked rows are followed by derived explicit rows that fill every unused ranked slot");
    }

    [Theory]
    [InlineData("minimal", 10)]
    [InlineData("low", 25)]
    public async Task PrefetchReadsPastTheRankedRowsToFillTheDerivedReserve(string level, int prefetch)
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var ranked = new List<string>();
        for (var i = 0; i < prefetch; i++)
        {
            ranked.Add((await f.Memory.InsertAsync($"ranked deductive {i}")).PublicId);
        }

        var reserve = prefetch / 2;
        var seededExplicit = new List<string>();
        for (var i = 0; i < reserve + 1; i++)
        {
            seededExplicit.Add((await f.Memory.AddAsync($"older explicit {i}")).PublicId);
        }

        var premise = await f.Memory.AddAsync("newest explicit premise");
        for (var i = 1; i < prefetch; i++)
        {
            await f.Memory.AddAsync($"newest explicit {i}");
        }

        var store = (InMemoryMemoryStore)f.Memory.Store;
        // Synthetic data: production never stores explicit conclusions with sources; this pins the full-ranking headroom branch.
        foreach (var citingId in ranked.Concat(seededExplicit))
        {
            store.SeedConclusionSource(MemoryFixture.W, citingId, premise.PublicId);
        }

        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(level: level));

        // Guard (M5 Task 8 r-m5-8): mutation — use take instead of take + ranked.Count for the derived read's limit.
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["higher_level_conclusions"]).ShouldBe(
            [.. ranked.AsEnumerable().Reverse().Take(prefetch - reserve), .. seededExplicit.Take(reserve)],
            "the newest ranked rows are followed by the oldest seeded rows from beyond the ranked read limit");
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
