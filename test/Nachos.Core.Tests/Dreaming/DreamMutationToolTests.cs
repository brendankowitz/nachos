using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// The dream mutation tools (spec §11.10, plan D8): every source and target id is checked on the server (it exists in the
/// dream's collection, is live, and the dream may read it), every argument is parsed once at the boundary, and nothing is
/// staged unless the whole call is valid.
/// </summary>
public sealed class DreamMutationToolTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task DeductiveRequiresExistingSource()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var tea = await f.AddAsync("alice likes green tea", session: "S1");
        var staged = new DreamStagedChanges();
        var tool = new CreateDeductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), staged);

        var missing = await CallAsync(tool, Items(Deduction("alice drinks tea", tea.PublicId), Deduction("alice is thirsty", "no-such-id")));
        Error(missing).ShouldContain("'no-such-id'");
        staged.Created.ShouldBeEmpty("one bad id stages nothing of the call");

        // A conclusion the dream's policy hides does not exist for it.
        var hiddenTool = new CreateDeductiveConclusionsTool(
            f.Conclusions, DreamToolKit.Context(policy: VisibilityPolicy.Create(["S2"], null)), staged);
        Error(await CallAsync(hiddenTool, Items(Deduction("alice drinks tea", tea.PublicId)))).ShouldContain($"'{tea.PublicId}'");
        staged.Created.ShouldBeEmpty();

        var accepted = await CallAsync(tool, Items(Deduction("alice drinks tea", tea.PublicId, tea.PublicId)));

        accepted.ContainsKey("error").ShouldBeFalse();
        var created = staged.Created.ShouldHaveSingleItem();
        created.ShouldSatisfyAllConditions(
            () => created.ObserverName.ShouldBe("bob"),
            () => created.ObservedName.ShouldBe("alice"),
            () => created.SessionName.ShouldBeNull(),
            () => created.Level.ShouldBe(ConclusionLevel.Deductive),
            () => created.Content.ShouldBe("alice drinks tea"),
            () => created.SourceIds.ShouldBe([tea.PublicId]),
            () => created.Embedding.ShouldBeNull(),
            () => ((string?)created.InternalMetadata!["prompt_id"]).ShouldBe(DreamAgentLoop.DeductionAgent));
    }

    [Fact]
    public async Task DeductiveRequiresAtLeastOneSource()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var staged = new DreamStagedChanges();
        var tool = new CreateDeductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), staged);

        Error(await CallAsync(tool, Items(Deduction("alice drinks tea")))).ShouldContain("source_ids");
        var withoutSources = Items(Deduction("alice drinks tea"));
        withoutSources["items"]![0]!.AsObject().Remove("source_ids");
        Error(await CallAsync(tool, withoutSources)).ShouldContain("source_ids");
        Error(await CallAsync(tool, new JsonObject { ["items"] = new JsonArray() })).ShouldContain("items");

        staged.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task InductiveRequiresTwoDistinctSources()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var green = await f.AddAsync("alice likes green tea");
        var black = await f.AddAsync("alice likes black tea");
        var staged = new DreamStagedChanges();
        var tool = new CreateInductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), staged);

        Error(await CallAsync(tool, Items(Induction("alice prefers tea", "preference", "high", green.PublicId))))
            .ShouldContain("two different");
        Error(await CallAsync(tool, Items(Induction("alice prefers tea", "preference", "high", green.PublicId, green.PublicId))))
            .ShouldContain("two different");
        staged.Created.ShouldBeEmpty();

        await CallAsync(tool, Items(Induction("alice prefers tea", "preference", "high", green.PublicId, black.PublicId)));

        var created = staged.Created.ShouldHaveSingleItem();
        created.Level.ShouldBe(ConclusionLevel.Inductive);
        created.SourceIds.ShouldBe([green.PublicId, black.PublicId]);
        ((string?)created.InternalMetadata!["prompt_id"]).ShouldBe(DreamAgentLoop.InductionAgent);
    }

    [Fact]
    public async Task SourcesFromAnotherCollectionAreRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var tea = await f.AddAsync("alice likes tea");
        var foreign = await f.AddAsync("bob likes coffee", observer: "alice", observed: "bob");
        var newer = await f.AddAsync("alice likes green tea");
        var staged = new DreamStagedChanges();
        var context = await DreamToolKit.ReadAsync(f, DreamToolKit.Context());

        var deductive = new CreateDeductiveConclusionsTool(f.Conclusions, context, staged);
        Error(await CallAsync(deductive, Items(Deduction("alice drinks tea", tea.PublicId, foreign.PublicId))))
            .ShouldContain($"'{foreign.PublicId}'");
        var inductive = new CreateInductiveConclusionsTool(f.Conclusions, context, staged);
        Error(await CallAsync(inductive, Items(Induction("alice drinks", "behavior", "low", tea.PublicId, foreign.PublicId))))
            .ShouldContain($"'{foreign.PublicId}'");
        var delete = new DeleteConclusionsTool(f.Conclusions, context, staged, maxDeletions: 25);
        Error(await CallAsync(delete, Items(Deletion(foreign.PublicId, "outdated", newer.PublicId)))).ShouldContain($"'{foreign.PublicId}'");

        staged.Created.ShouldBeEmpty();
        staged.TombstonedConclusionIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task TombstonedSourcesAreRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var tea = await f.AddAsync("alice likes tea");
        var coffee = await f.AddAsync("alice likes coffee");
        var newer = await f.AddAsync("alice likes green tea");
        await f.Store.Conclusions.TombstoneAsync(MemoryFixture.W, coffee.PublicId, Ct);
        var staged = new DreamStagedChanges();
        var context = await DreamToolKit.ReadAsync(f, DreamToolKit.Context());

        Error(await CallAsync(new CreateDeductiveConclusionsTool(f.Conclusions, context, staged),
            Items(Deduction("alice drinks", tea.PublicId, coffee.PublicId)))).ShouldContain($"'{coffee.PublicId}'");
        Error(await CallAsync(new DeleteConclusionsTool(f.Conclusions, context, staged, maxDeletions: 25),
            Items(Deletion(coffee.PublicId, "outdated", newer.PublicId)))).ShouldContain($"'{coffee.PublicId}'");

        staged.Created.ShouldBeEmpty();
        staged.TombstonedConclusionIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task InvalidPatternTypeOrConfidenceIsRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var green = await f.AddAsync("alice likes green tea");
        var black = await f.AddAsync("alice likes black tea");
        var staged = new DreamStagedChanges();
        var tool = new CreateInductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), staged);

        Error(await CallAsync(tool, Items(Induction("alice prefers tea", "habit", "high", green.PublicId, black.PublicId))))
            .ShouldContain("pattern_type");
        Error(await CallAsync(tool, Items(Induction("alice prefers tea", "preference", "certain", green.PublicId, black.PublicId))))
            .ShouldContain("confidence");
        var missing = Items(Induction("alice prefers tea", "preference", "high", green.PublicId, black.PublicId));
        missing["items"]![0]!.AsObject().Remove("confidence");
        Error(await CallAsync(tool, missing)).ShouldContain("confidence");

        staged.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task ContradictionKindStoresLevelThree()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var likes = await f.AddAsync("alice likes coffee");
        var hates = await f.AddAsync("alice hates coffee");
        var staged = new DreamStagedChanges();
        var tool = new CreateDeductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), staged);

        var unknownKind = Items(Deduction("alice is inconsistent", likes.PublicId));
        unknownKind["items"]![0]!["kind"] = "maybe";
        Error(await CallAsync(tool, unknownKind)).ShouldContain("kind");
        var contradiction = Items(Deduction("alice both likes and hates coffee", likes.PublicId, hates.PublicId));
        contradiction["items"]![0]!["kind"] = "contradiction";
        await CallAsync(tool, contradiction);

        staged.Created.ShouldHaveSingleItem().Level.ShouldBe(ConclusionLevel.Contradiction);
        var stored = (await CommitAsync(f, staged)).ShouldHaveSingleItem();
        ((int)stored.Level).ShouldBe(3);
        stored.SourceIds.ShouldBe([likes.PublicId, hates.PublicId]);
    }

    [Fact]
    public async Task DeleteRequiresOutdatedOrSupersededReason()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var old = await f.AddAsync("alice lives in Porto");
        var same = await f.AddAsync("alice likes tea");
        var newer = await f.AddAsync("alice lives in Lisbon and likes green tea");
        var staged = new DreamStagedChanges();
        var tool = new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), staged, maxDeletions: 25);

        Error(await CallAsync(tool, Items(Deletion(old.PublicId, "wrong", newer.PublicId)))).ShouldContain("reason");
        var missing = Items(Deletion(old.PublicId, "outdated", newer.PublicId));
        missing["items"]![0]!.AsObject().Remove("reason");
        Error(await CallAsync(tool, missing)).ShouldContain("reason");
        staged.TombstonedConclusionIds.ShouldBeEmpty();

        await CallAsync(tool, Items(
            Deletion(old.PublicId, "outdated", newer.PublicId), Deletion(same.PublicId, "superseded", newer.PublicId)));

        staged.TombstonedConclusionIds.ShouldBe([old.PublicId, same.PublicId]);
        staged.ToCommit(phase: null, expectedCardUpdatedAt: null, [], complete: true).Tombstones.Select(t => t.Reason)
            .ShouldBe([DreamDeleteCause.Outdated, DreamDeleteCause.Superseded]);
    }

    [Fact]
    public async Task DeleteOverCapIsRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var first = await f.AddAsync("alice lives in Porto");
        var second = await f.AddAsync("alice works at a bakery");
        var third = await f.AddAsync("alice has a cat");
        var newer = await f.AddAsync("alice lives in Lisbon, works from home and has a dog");
        var staged = new DreamStagedChanges();
        var tool = new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), staged, maxDeletions: 2);

        Error(await CallAsync(tool, Items(Deletion(first.PublicId, "outdated", newer.PublicId),
            Deletion(second.PublicId, "outdated", newer.PublicId), Deletion(third.PublicId, "outdated", newer.PublicId))))
            .ShouldContain("2");
        staged.TombstonedConclusionIds.ShouldBeEmpty("an over-cap call stages nothing");

        await CallAsync(tool, Items(
            Deletion(first.PublicId, "outdated", newer.PublicId), Deletion(second.PublicId, "superseded", newer.PublicId)));
        staged.TombstonedConclusionIds.ShouldBe([first.PublicId, second.PublicId]);

        // The cap is per specialist run: a later call may not exceed it either, though restaging an id costs nothing.
        Error(await CallAsync(tool, Items(Deletion(third.PublicId, "outdated", newer.PublicId)))).ShouldContain("2");
        (await CallAsync(tool, Items(Deletion(first.PublicId, "outdated", newer.PublicId)))).ContainsKey("error").ShouldBeFalse();
        staged.TombstonedConclusionIds.ShouldBe([first.PublicId, second.PublicId]);
    }

    [Fact]
    public async Task ConfidenceMapsToStoredValue()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var green = await f.AddAsync("alice likes green tea");
        var black = await f.AddAsync("alice likes black tea");
        var staged = new DreamStagedChanges();
        var tool = new CreateInductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), staged);

        await CallAsync(tool, Items(
            Induction("alice prefers tea", "preference", "high", green.PublicId, black.PublicId),
            Induction("alice drinks tea in the morning", "behavior", "medium", green.PublicId, black.PublicId),
            Induction("alice tries new teas", "tendency", "low", green.PublicId, black.PublicId),
            Induction("alice is curious", "personality", "medium", green.PublicId, black.PublicId),
            Induction("alice drinks tea when it rains", "correlation", "low", green.PublicId, black.PublicId)));

        var stored = await CommitAsync(f, staged);
        stored.Select(c => (c.Content, (string?)c.InternalMetadata["pattern_type"], (double?)c.InternalMetadata["confidence"]))
            .ShouldBe(
            [
                ("alice prefers tea", "preference", 0.9),
                ("alice drinks tea in the morning", "behavior", 0.6),
                ("alice tries new teas", "tendency", 0.3),
                ("alice is curious", "personality", 0.6),
                ("alice drinks tea when it rains", "correlation", 0.3),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public async Task EachAgentIsOfferedExactlyItsTools()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        var requests = host.Chat.Requests;
        requests.Count.ShouldBe(2);
        requests[0].Options!.Tools!.Select(tool => tool.Name).ShouldBe(
        [
            DreamToolNames.GetRecentConclusions,
            DreamToolNames.SearchConclusions,
            DreamToolNames.SearchMessages,
            DreamToolNames.CreateDeductiveConclusions,
            DreamToolNames.DeleteConclusions,
            DreamToolNames.UpdatePeerCard,
        ]);
        requests[1].Options!.Tools!.Select(tool => tool.Name).ShouldBe(
        [
            DreamToolNames.GetRecentConclusions,
            DreamToolNames.SearchConclusions,
            DreamToolNames.SearchMessages,
            DreamToolNames.CreateInductiveConclusions,
            DreamToolNames.UpdatePeerCard,
        ]);
    }

    private static Task<JsonObject> CallAsync(AIFunction tool, JsonObject arguments) =>
        DreamToolKit.CallAsync([tool], tool.Name, arguments);

    private static string Error(JsonObject result) =>
        result["error"].ShouldNotBeNull($"an error result, not {result.ToJsonString()}").GetValue<string>();

    private static JsonObject Items(params JsonObject[] items) => new() { ["items"] = new JsonArray(items) };

    private static JsonObject Deduction(string content, params string[] sources) => new()
    {
        ["content"] = content,
        ["source_ids"] = Ids(sources),
        ["kind"] = "deductive",
    };

    private static JsonObject Induction(string content, string patternType, string confidence, params string[] sources) => new()
    {
        ["content"] = content,
        ["source_ids"] = Ids(sources),
        ["pattern_type"] = patternType,
        ["confidence"] = confidence,
    };

    private static JsonObject Deletion(string id, string reason, string replacedBy) =>
        new() { ["id"] = id, ["reason"] = reason, ["replaced_by"] = replacedBy };

    private static JsonArray Ids(string[] ids) => new([.. ids.Select(id => JsonValue.Create(id))]);

    /// <summary>
    /// Commits <paramref name="staged"/> as a completing manual omni dream of bob about alice, through the store's fenced
    /// commit, and returns the conclusions it created.
    /// </summary>
    private static async Task<IReadOnlyList<ConclusionRecord>> CommitAsync(MemoryFixture f, DreamStagedChanges staged)
    {
        await f.Store.Dreams.ScheduleAsync(DreamToolKit.Request(), f.Clock.GetUtcNow(), Ct);
        var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate };
        var lease = (await f.Store.WorkQueue.TryAcquireAsync("dreamer", policy, TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();
        var begin = await f.Store.Dreams.BeginAsync(lease, new DreamOptions().ToThresholds(), Ct);
        var result = await f.Store.Dreams.CommitAsync(
            lease, begin.Request, staged.ToCommit(DreamPhase.Deduction, null, [], complete: true), Ct);
        result.Dropped.ShouldBe(0);
        var listed = await f.Store.Conclusions.ListAsync(
            MemoryFixture.W, null, ConclusionOrder.CreatedAt, new Nachos.Abstractions.PageRequest(Size: 100), Ct);
        return [.. listed.Items.Where(c => c.Level != ConclusionLevel.Explicit)];
    }
}
