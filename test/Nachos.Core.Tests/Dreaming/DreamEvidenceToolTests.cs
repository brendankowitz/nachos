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
/// dream-evidence@2 at the tools (parent D-52): <c>delete_conclusions</c> stages a deletion only with a replacement that is a
/// live, visible conclusion of the pair, explicit with no sources and strictly newer than its target; <c>update_peer_card</c>
/// stages a card only when every entry cites such conclusions, except an omni dream's unchanged entry; and a conclusion this
/// run cited is never staged for deletion, nor a staged one cited. A call with any violation stages nothing.
/// </summary>
public sealed class DreamEvidenceToolTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task DeletionWithoutValidReplacementIsRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var missing = DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId);
        missing.Remove("replaced_by");
        var cases = new (string Name, JsonObject Arguments, VisibilityPolicy? Policy, string[] Expected)[]
        {
            ("missing", DreamArgs.Deletions(missing), null, ["items[0].replaced_by"]),
            ("unknown", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, "no-such-id")), null,
                ["items[0].replaced_by", "'no-such-id'"]),
            ("foreign pair", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Foreign.PublicId)), null,
                ["items[0].replaced_by", $"'{m.Foreign.PublicId}'"]),
            ("hidden by policy", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.InS2.PublicId)),
                VisibilityPolicy.Create(["S1"], null), ["items[0].replaced_by", $"'{m.InS2.PublicId}'"]),
            ("self", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Target.PublicId)), null,
                ["items[0].replaced_by", $"'{m.Target.PublicId}'", "is the conclusion being deleted"]),
            ("tied", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Tied.PublicId)), null,
                ["items[0].replaced_by", $"'{m.Tied.PublicId}'"]),
            ("older", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Older.PublicId)), null,
                ["items[0].replaced_by", $"'{m.Older.PublicId}'"]),
            ("derived", DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Derived.PublicId)), null,
                ["items[0].replaced_by", $"'{m.Derived.PublicId}'"]),
            ("second item bad", DreamArgs.Deletions(
                    DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId), DreamArgs.Deletion(m.Older.PublicId, m.Derived.PublicId)),
                null, ["items[1].replaced_by", $"'{m.Derived.PublicId}'"]),
        };
        var lookupErrors = new Dictionary<string, string>();

        foreach (var (name, arguments, policy, expected) in cases)
        {
            var staged = new DreamStagedChanges();
            var tool = new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context(policy: policy)), staged, maxDeletions: 25);

            var error = Error(await CallAsync(tool, arguments), name);
            if (name is "unknown" or "foreign pair" or "hidden by policy")
            {
                lookupErrors.Add(name, error);
            }

            foreach (var fragment in expected)
            {
                error.ShouldContain(fragment, Case.Sensitive, name);
            }

            ShouldStageNothing(staged, name);
        }

        ShouldHaveUniformNotFoundErrors(
            (lookupErrors["unknown"], "no-such-id"),
            (lookupErrors["foreign pair"], m.Foreign.PublicId),
            (lookupErrors["hidden by policy"], m.InS2.PublicId));

        // (control) The same target with a valid replacement is staged, and so is its replacement's citation.
        var accepted = new DreamStagedChanges();
        var valid = new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), accepted, maxDeletions: 25);
        (await CallAsync(valid, DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId))))
            .ContainsKey("error").ShouldBeFalse();
        accepted.TombstonedConclusionIds.ShouldBe([m.Target.PublicId]);
        accepted.CitedConclusionIds.ShouldBe([m.Replacement.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task ReplacementStagedForDeletionIsRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);

        // In an earlier call: Target is staged, then cited as the replacement of Older.
        var staged = new DreamStagedChanges();
        var tool = new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), staged, maxDeletions: 25);
        (await CallAsync(tool, DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Other.PublicId))))
            .ContainsKey("error").ShouldBeFalse();
        var error = Error(await CallAsync(tool, DreamArgs.Deletions(DreamArgs.Deletion(m.Older.PublicId, m.Target.PublicId))));
        error.ShouldContain("items[0].replaced_by");
        error.ShouldContain($"'{m.Target.PublicId}'");
        staged.TombstonedConclusionIds.ShouldBe([m.Target.PublicId], "nothing of the second call is staged");
        staged.CitedConclusionIds.ShouldBe([m.Other.PublicId], ignoreOrder: true);

        // In the same call, whichever item comes first.
        foreach (var (arguments, index) in new[]
        {
            (DreamArgs.Deletions(
                DreamArgs.Deletion(m.Target.PublicId, m.Other.PublicId), DreamArgs.Deletion(m.Older.PublicId, m.Target.PublicId)), 1),
            (DreamArgs.Deletions(
                DreamArgs.Deletion(m.Older.PublicId, m.Target.PublicId), DreamArgs.Deletion(m.Target.PublicId, m.Other.PublicId)), 0),
        })
        {
            var fresh = new DreamStagedChanges();
            var sameCall = Error(await CallAsync(
                new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), fresh, maxDeletions: 25), arguments));
            sameCall.ShouldContain($"items[{index}].replaced_by");
            sameCall.ShouldContain($"'{m.Target.PublicId}'");
            ShouldStageNothing(fresh);
        }
    }

    [Fact]
    public async Task CitedReplacementCannotBeDeletedLater()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var staged = new DreamStagedChanges();
        var tool = new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), staged, maxDeletions: 25);
        (await CallAsync(tool, DreamArgs.Deletions(DreamArgs.Deletion(m.Older.PublicId, m.Target.PublicId))))
            .ContainsKey("error").ShouldBeFalse();

        var error = Error(await CallAsync(tool, DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Other.PublicId))));

        error.ShouldContain("items[0].id");
        error.ShouldContain($"'{m.Target.PublicId}'");
        staged.TombstonedConclusionIds.ShouldBe([m.Older.PublicId], "nothing of the second call is staged");
        staged.CitedConclusionIds.ShouldBe([m.Target.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task CardSourceStagedForDeletionIsRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var staged = new DreamStagedChanges();
        var context = await DreamToolKit.ReadAsync(f, DreamToolKit.Context());
        var delete = new DeleteConclusionsTool(f.Conclusions, context, staged, maxDeletions: 25);
        var card = new UpdatePeerCardTool(f.Conclusions, context, staged);
        (await CallAsync(delete, DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId))))
            .ContainsKey("error").ShouldBeFalse();

        var error = Error(await CallAsync(card, DreamArgs.Card(
            DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon", m.Replacement.PublicId),
            DreamArgs.Entry("ATTRIBUTE: Lives in Porto", m.Target.PublicId))));

        error.ShouldContain("entries[1].source_ids");
        error.ShouldContain($"'{m.Target.PublicId}'");
        staged.CardEntries.ShouldBeNull("nothing of the second call is staged");
        staged.CitedConclusionIds.ShouldBe([m.Replacement.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task CardSourceCannotBeDeletedLater()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var staged = new DreamStagedChanges();
        var context = await DreamToolKit.ReadAsync(f, DreamToolKit.Context());
        var delete = new DeleteConclusionsTool(f.Conclusions, context, staged, maxDeletions: 25);
        var card = new UpdatePeerCardTool(f.Conclusions, context, staged);
        (await CallAsync(card, DreamArgs.CardCiting(m.Target.PublicId, "ATTRIBUTE: Lives in Porto"))).ContainsKey("error").ShouldBeFalse();
        // A later card no longer cites Target: what this run cited stays cited.
        (await CallAsync(card, DreamArgs.CardCiting(m.Replacement.PublicId, "ATTRIBUTE: Lives in Lisbon"))).ContainsKey("error").ShouldBeFalse();

        var error = Error(await CallAsync(delete, DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Other.PublicId))));

        error.ShouldContain("items[0].id");
        error.ShouldContain($"'{m.Target.PublicId}'");
        staged.TombstonedConclusionIds.ShouldBeEmpty("nothing of the second call is staged");
        staged.CitedConclusionIds.ShouldBe([m.Target.PublicId, m.Replacement.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task OmniCardEntryNeedsValidSourcesUnlessUnchanged()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var start = await CardAsync(f, "IDENTITY: Al");
        var context = DreamToolKit.Context(card: start);
        var hiding = DreamToolKit.Context(policy: VisibilityPolicy.Create(["S1"], null), card: start);
        var unchanged = "IDENTITY: Al";
        var elevenSources = Enumerable.Repeat(m.Replacement.PublicId, 11).ToArray();
        var cases = new (string Name, JsonObject Arguments, DreamAgentContext Context, string[] Expected)[]
        {
            ("new entry, no property", DreamArgs.Card(DreamArgs.Unsourced(unchanged), DreamArgs.Unsourced("ATTRIBUTE: Lives in Lisbon")),
                context, ["entries[1].source_ids"]),
            ("new entry, empty", DreamArgs.Card(DreamArgs.Unsourced(unchanged), DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon")),
                context, ["entries[1].source_ids"]),
            ("changed entry", DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Ally")), context, ["entries[0].source_ids"]),
            ("unknown", DreamArgs.Card(DreamArgs.Entry(unchanged, "no-such-id")), context, ["entries[0].source_ids", "'no-such-id'"]),
            ("foreign", DreamArgs.Card(DreamArgs.Entry(unchanged, m.Foreign.PublicId)), context,
                ["entries[0].source_ids", $"'{m.Foreign.PublicId}'"]),
            ("hidden", DreamArgs.Card(DreamArgs.Entry(unchanged, m.InS2.PublicId)), hiding,
                ["entries[0].source_ids", $"'{m.InS2.PublicId}'"]),
            ("derived", DreamArgs.Card(DreamArgs.Entry(unchanged, m.Derived.PublicId)), context,
                ["entries[0].source_ids", $"'{m.Derived.PublicId}'"]),
            ("too many", DreamArgs.Card(DreamArgs.Entry(unchanged, elevenSources)), context, ["entries[0].source_ids", "10"]),
        };
        var lookupErrors = new Dictionary<string, string>();

        foreach (var (name, arguments, caseContext, expected) in cases)
        {
            var staged = new DreamStagedChanges();
            var error = Error(await CallAsync(new UpdatePeerCardTool(f.Conclusions, caseContext, staged), arguments), name);
            if (name is "unknown" or "foreign" or "hidden")
            {
                lookupErrors.Add(name, error);
            }

            foreach (var fragment in expected)
            {
                error.ShouldContain(fragment, Case.Sensitive, name);
            }

            ShouldStageNothing(staged, name);
        }

        ShouldHaveUniformNotFoundErrors(
            (lookupErrors["unknown"], "no-such-id"),
            (lookupErrors["foreign"], m.Foreign.PublicId),
            (lookupErrors["hidden"], m.InS2.PublicId));

        // (control) The unchanged entry may go without sources, missing or empty, beside a new entry that cites one.
        foreach (var keep in new[] { DreamArgs.Unsourced(unchanged), DreamArgs.Entry(unchanged) })
        {
            var staged = new DreamStagedChanges();
            (await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged),
                    DreamArgs.Card(keep, DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon", m.Replacement.PublicId))))
                .ContainsKey("error").ShouldBeFalse();
            staged.CardEntries.ShouldBe([unchanged, "ATTRIBUTE: Lives in Lisbon"]);
            staged.CitedConclusionIds.ShouldBe([m.Replacement.PublicId], ignoreOrder: true);
        }
    }

    [Theory]
    [InlineData(ConclusionLevel.Deductive)]
    [InlineData(ConclusionLevel.Inductive)]
    [InlineData(ConclusionLevel.Contradiction)]
    public async Task DerivedConclusionWhoseSourcesReadEmptyIsNotEvidence(ConclusionLevel level)
    {
        // dream-evidence@2: the conclusion and its source links are read apart, so a derived conclusion can momentarily read
        // with no sources; its level comes with the row. The generic store insert supplies one directly.
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var derived = (await f.Store.Conclusions.InsertAsync(MemoryFixture.W,
            [new NewConclusion("bob", "alice", "S1", level, "alice lives in Lisbon, in sum", null, [], null)], Ct)).Single();
        derived.SourceIds.ShouldBeEmpty("the premise: a derived conclusion that reads with no sources");
        derived.CreatedAt.ShouldBeGreaterThan(m.Target.CreatedAt);

        var deletion = new DreamStagedChanges();
        var deleteError = Error(await CallAsync(
            new DeleteConclusionsTool(f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), deletion, maxDeletions: 25),
            DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, derived.PublicId))));
        deleteError.ShouldContain("items[0].replaced_by");
        deleteError.ShouldContain($"'{derived.PublicId}'");
        ShouldStageNothing(deletion);

        var card = new DreamStagedChanges();
        var cardError = Error(await CallAsync(
            new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(), card),
            DreamArgs.Card(
                DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon", m.Replacement.PublicId),
                DreamArgs.Entry("ATTRIBUTE: Works in Lisbon", derived.PublicId))));
        cardError.ShouldContain("entries[1].source_ids");
        cardError.ShouldContain($"'{derived.PublicId}'");
        ShouldStageNothing(card);

        // (control) An explicit conclusion with no sources is accepted for both.
        var accepted = new DreamStagedChanges();
        var context = await DreamToolKit.ReadAsync(f, DreamToolKit.Context());
        (await CallAsync(new DeleteConclusionsTool(f.Conclusions, context, accepted, maxDeletions: 25),
                DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId))))
            .ContainsKey("error").ShouldBeFalse();
        (await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, accepted),
                DreamArgs.CardCiting(m.Other.PublicId, "ATTRIBUTE: Works in Lisbon")))
            .ContainsKey("error").ShouldBeFalse();
        accepted.CitedConclusionIds.ShouldBe([m.Replacement.PublicId, m.Other.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task ARebuiltOrLostEntryNeedsSources()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var start = await CardAsync(f, "IDENTITY: Al");
        var deletion = new DreamAgentContext(
            new DreamRequest(MemoryFixture.W, DreamType.CardRefresh, "bob", "alice", false, null, DreamTrigger.Deletion),
            start, VisibilityPolicy.Unrestricted)
        {
            CoversDeletion = true,
            CardEntriesLostEvidence = ["IDENTITY: Al"],
        };
        var rebuild = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh, rebuild: true), start, VisibilityPolicy.Unrestricted);

        foreach (var (name, context, entry) in new[]
        {
            ("deletion refresh, kept entry", deletion, DreamArgs.Unsourced("IDENTITY: Al")),
            ("deletion refresh, kept entry, empty", deletion, DreamArgs.Entry("IDENTITY: Al")),
            ("rebuild", rebuild, DreamArgs.Unsourced("IDENTITY: Al")),
            ("deletion refresh, derived source", deletion, DreamArgs.Entry("IDENTITY: Al", m.Derived.PublicId)),
        })
        {
            var staged = new DreamStagedChanges();
            Error(await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card(entry)), name)
                .ShouldContain("entries[0].source_ids", Case.Sensitive, name);
            ShouldStageNothing(staged, name);
        }

        // (control) A cited entry, and an empty card, which needs no sources.
        foreach (var context in new[] { deletion, rebuild })
        {
            var staged = new DreamStagedChanges();
            var tool = new UpdatePeerCardTool(f.Conclusions, context, staged);
            (await CallAsync(tool, DreamArgs.CardCiting(m.Replacement.PublicId, "IDENTITY: Al"))).ContainsKey("error").ShouldBeFalse();
            staged.CardEntries.ShouldBe(["IDENTITY: Al"]);
            (await CallAsync(tool, DreamArgs.Card())).ContainsKey("error").ShouldBeFalse();
            staged.CardEntries.ShouldNotBeNull().ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task OneReplacementSupersedesAtMostTheConfiguredTargetsAcrossTheRun()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var old = new List<ConclusionRecord>();
        for (var i = 0; i < 5; i++)
        {
            old.Add(await f.AddAsync($"alice old fact {i}"));
        }

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var first = await f.AddAsync("alice new fact");
        var second = await f.AddAsync("alice newer fact");
        var staged = new DreamStagedChanges();
        var tool = new DeleteConclusionsTool(
            f.Conclusions, await DreamToolKit.ReadAsync(f, DreamToolKit.Context()), staged, maxDeletions: 25, maxTargetsPerReplacement: 3);
        JsonObject Superseding(ConclusionRecord by, params int[] targets) =>
            DreamArgs.Deletions([.. targets.Select(i => DreamArgs.Deletion(old[i].PublicId, by.PublicId))]);

        Error(await CallAsync(tool, Superseding(first, 0, 1, 2, 3))).ShouldContain("items[3].replaced_by");
        ShouldStageNothing(staged, "one call over the cap stages nothing");

        (await CallAsync(tool, Superseding(first, 0, 1))).ContainsKey("error").ShouldBeFalse();
        // A target staged before, or repeated, is counted once.
        (await CallAsync(tool, Superseding(first, 1, 2, 2))).ContainsKey("error").ShouldBeFalse();
        var error = Error(await CallAsync(tool, Superseding(first, 3)));
        error.ShouldContain($"'{first.PublicId}'");
        error.ShouldContain("3");
        (await CallAsync(tool, Superseding(second, 3, 4))).ContainsKey("error").ShouldBeFalse();

        staged.TombstonedConclusionIds.Count.ShouldBe(5);
    }

    [Fact]
    public async Task SourceOfAStagedConclusionCannotBeDeletedNorADeletedOneCited()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);

        foreach (var inductive in new[] { false, true })
        {
            JsonObject Creation() => DreamArgs.Deletions(inductive
                ? new JsonObject
                {
                    ["content"] = "alice is settled", ["pattern_type"] = "preference", ["confidence"] = "high",
                    ["source_ids"] = DreamArgs.Ids([m.Target.PublicId, m.Other.PublicId]),
                }
                : new JsonObject
                {
                    ["content"] = "alice is in Portugal", ["kind"] = "deductive",
                    ["source_ids"] = DreamArgs.Ids([m.Target.PublicId]),
                });
            var deletion = DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId));
            AIFunction Create(DreamStagedChanges into) => inductive
                ? new CreateInductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), into)
                : new CreateDeductiveConclusionsTool(f.Conclusions, DreamToolKit.Context(), into);
            var read = await DreamToolKit.ReadAsync(f, DreamToolKit.Context());
            DeleteConclusionsTool Delete(DreamStagedChanges into) => new(f.Conclusions, read, into, maxDeletions: 25);

            var createdFirst = new DreamStagedChanges();
            (await CallAsync(Create(createdFirst), Creation())).ContainsKey("error").ShouldBeFalse();
            var refusedDelete = Error(await CallAsync(Delete(createdFirst), deletion.DeepClone().AsObject()));
            refusedDelete.ShouldContain("items[0].id");
            refusedDelete.ShouldContain($"'{m.Target.PublicId}'");
            createdFirst.TombstonedConclusionIds.ShouldBeEmpty();

            var deletedFirst = new DreamStagedChanges();
            (await CallAsync(Delete(deletedFirst), deletion)).ContainsKey("error").ShouldBeFalse();
            var refusedCreate = Error(await CallAsync(Create(deletedFirst), Creation()));
            refusedCreate.ShouldContain("source_ids");
            refusedCreate.ShouldContain($"'{m.Target.PublicId}'");
            deletedFirst.Created.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task OmniDreamCannotEmptyACardThatHasEntries()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var card = await CardAsync(f, "IDENTITY: Al");

        var staged = new DreamStagedChanges();
        var tool = new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(card: card), staged);
        Error(await CallAsync(tool, DreamArgs.Card())).ShouldContain("empty");
        staged.CardEntries.ShouldBeNull();

        // With no entries to lose, an empty card is still valid.
        var bare = new DreamStagedChanges();
        (await CallAsync(new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(), bare), DreamArgs.Card()))
            .ContainsKey("error").ShouldBeFalse();
        bare.CardEntries.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task CardEntriesHaveALengthCapThatExistingEntriesAreNotHeldTo()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var source = await f.AddAsync("alice is Al");
        string Entry(int length) => "IDENTITY: " + new string('a', length - "IDENTITY: ".Length);
        var longer = Entry(800);
        var card = await CardAsync(f, longer);
        var staged = new DreamStagedChanges();
        var tool = new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(card: card), staged);

        Error(await CallAsync(tool, DreamArgs.CardCiting(source.PublicId, longer, Entry(501) + "b"))).ShouldContain("500");
        staged.CardEntries.ShouldBeNull();

        // The entry already there may stay as it is, beside one at the cap.
        (await CallAsync(tool, DreamArgs.CardCiting(source.PublicId, longer, Entry(500)))).ContainsKey("error").ShouldBeFalse();
        staged.CardEntries.ShouldBe([longer, Entry(500)]);

        // Editing it brings it under the cap.
        Error(await CallAsync(tool, DreamArgs.CardCiting(source.PublicId, Entry(700)))).ShouldContain("500");
    }

    [Theory]
    [InlineData(DreamType.Omni)]
    [InlineData(DreamType.CardRefresh)]
    public async Task RemovingACardEntryNeedsTheConclusionThatReplacesIt(DreamType type)
    {
        using var f = await new MemoryFixture().SeedAsync();
        var keeps = await f.AddAsync("alice is Al");
        var moved = await f.AddAsync("alice lives in Lisbon");
        var derived = (await f.Store.Conclusions.InsertAsync(MemoryFixture.W,
            [new NewConclusion("bob", "alice", null, ConclusionLevel.Deductive, "alice is Portuguese", null, [moved.PublicId], null)],
            Ct)).Single();
        var card = await CardAsync(f, "IDENTITY: Al", "ATTRIBUTE: Lives in Porto");
        var staged = new DreamStagedChanges();
        var tool = new UpdatePeerCardTool(
            f.Conclusions, new DreamAgentContext(DreamToolKit.Request(type: type), card, VisibilityPolicy.Unrestricted), staged);
        JsonObject Replace(JsonObject? removed)
        {
            var arguments = DreamArgs.Card(
                DreamArgs.Entry("IDENTITY: Al", keeps.PublicId), DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon", moved.PublicId));
            if (removed is not null)
            {
                arguments["removed"] = new JsonArray(removed);
            }

            return arguments;
        }

        Error(await CallAsync(tool, Replace(null))).ShouldContain("removed");
        Error(await CallAsync(tool, Replace(DreamArgs.Entry("ATTRIBUTE: Lives in Porto")))).ShouldContain("removed[0]");
        Error(await CallAsync(tool, Replace(DreamArgs.Entry("ATTRIBUTE: Lives in Porto", derived.PublicId)))).ShouldContain("removed[0]");
        Error(await CallAsync(tool, Replace(DreamArgs.Entry("ATTRIBUTE: Never there", moved.PublicId)))).ShouldContain("removed[0]");
        staged.CardEntries.ShouldBeNull();

        (await CallAsync(tool, Replace(DreamArgs.Entry("ATTRIBUTE: Lives in Porto", moved.PublicId)))).ContainsKey("error").ShouldBeFalse();
        staged.CardEntries.ShouldBe(["IDENTITY: Al", "ATTRIBUTE: Lives in Lisbon"]);
        // The unchanged entry keeps the sources it has, so what was sent for it is not taken.
        staged.CitedConclusionIds.ShouldBe([moved.PublicId]);
    }

    [Fact]
    public async Task ARefreshThatCoversADeletionDropsEntriesWithoutEvidence()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var card = await CardAsync(f, "IDENTITY: Al");
        var staged = new DreamStagedChanges();
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh), card, VisibilityPolicy.Unrestricted)
        {
            CoversDeletion = true,
            CardEntriesLostEvidence = card.Entries,
        };

        (await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card())).ContainsKey("error").ShouldBeFalse();

        staged.CardEntries.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task OneConclusionJustifiesAtMostTheConfiguredCardRemovals()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var source = await f.AddAsync("alice moved");
        string[] entries = [.. Enumerable.Range(0, 40).Select(i => $"ATTRIBUTE: fact {i}")];
        var card = await CardAsync(f, entries);
        var staged = new DreamStagedChanges();
        var tool = new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(card: card), staged, maxRemovalsPerConclusion: 3);
        JsonObject Removing(params int[] gone)
        {
            var arguments = DreamArgs.Card([.. entries.Where((_, i) => !gone.Contains(i)).Select(DreamArgs.Unsourced)]);
            arguments["removed"] = new JsonArray([.. gone.Select(i => DreamArgs.Entry(entries[i], source.PublicId))]);
            return arguments;
        }

        var replaced = Removing([.. Enumerable.Range(0, 40)]);
        replaced["entries"]!.AsArray().Add((JsonNode)DreamArgs.Entry("INSTRUCTION: the only entry left", source.PublicId));
        Error(await CallAsync(tool, replaced)).ShouldContain(source.PublicId);
        Error(await CallAsync(tool, Removing(0, 1, 2, 3))).ShouldContain("3");
        ShouldStageNothing(staged, "over the cap");

        (await CallAsync(tool, Removing(0, 1, 2))).ContainsKey("error").ShouldBeFalse();
        // The same removals sent again count once; a fourth entry, in a later call, does not fit.
        (await CallAsync(tool, Removing(0, 1, 2))).ContainsKey("error").ShouldBeFalse();
        Error(await CallAsync(tool, Removing(3))).ShouldContain(source.PublicId);
        staged.CardEntries.ShouldNotBeNull().Count.ShouldBe(37);
    }

    [Fact]
    public async Task OneRunRemovesAtMostTheConfiguredNumberOfCardEntries()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var sources = new List<string>();
        for (var i = 0; i < 14; i++)
        {
            sources.Add((await f.AddAsync($"alice trivial {i}")).PublicId);
        }

        string[] entries = [.. Enumerable.Range(0, 40).Select(i => $"ATTRIBUTE: fact {i}")];
        var card = await CardAsync(f, entries);
        var staged = new DreamStagedChanges();
        var tool = new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(card: card), staged);
        // The first count entries removed, three by each conclusion.
        JsonObject Removing(int count, params int[] also)
        {
            int[] gone = [.. Enumerable.Range(0, count), .. also];
            var arguments = DreamArgs.Card([.. entries.Where((_, i) => !gone.Contains(i)).Select(DreamArgs.Unsourced)]);
            arguments["removed"] = new JsonArray([.. gone.Select(i => DreamArgs.Entry(entries[i], sources[i / 3]))]);
            return arguments;
        }

        var replaced = Removing(40);
        replaced["entries"]!.AsArray().Add((JsonNode)DreamArgs.Entry("INSTRUCTION: the only entry left", sources[0]));
        Error(await CallAsync(tool, replaced)).ShouldContain("MaxCardRemovalsPerRun");
        Error(await CallAsync(tool, Removing(11))).ShouldContain("10");
        ShouldStageNothing(staged, "over the total");

        (await CallAsync(tool, Removing(10))).ContainsKey("error").ShouldBeFalse();
        // The same removals sent again count once; an eleventh entry, in a later call, does not fit.
        (await CallAsync(tool, Removing(10))).ContainsKey("error").ShouldBeFalse();
        Error(await CallAsync(tool, Removing(0, 30))).ShouldContain("MaxCardRemovalsPerRun");
        staged.CardEntries.ShouldNotBeNull().Count.ShouldBe(30);
    }

    [Fact]
    public async Task ARefreshThatCoversADeletionMayRemoveMoreThanTheTotal()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var card = await CardAsync(f, [.. Enumerable.Range(0, 40).Select(i => $"ATTRIBUTE: fact {i}")]);
        var staged = new DreamStagedChanges();
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh), card, VisibilityPolicy.Unrestricted)
        {
            CoversDeletion = true,
            CardEntriesLostEvidence = card.Entries,
        };

        (await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card())).ContainsKey("error").ShouldBeFalse();

        staged.CardEntries.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task ATextTheCardHoldsTwiceMayBeCitedOnEachCopy()
    {
        // PUT P/card stores duplicates, and a refresh that covers a deletion may keep a card as long as it is.
        using var f = await new MemoryFixture().SeedAsync();
        var first = await f.AddAsync("alice is Al");
        var second = await f.AddAsync("alice goes by Al");
        var card = await CardAsync(f, "IDENTITY: Al", "IDENTITY: Al");
        var staged = new DreamStagedChanges();
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh), card, VisibilityPolicy.Unrestricted)
        {
            CoversDeletion = true,
            CardEntriesLostEvidence = ["IDENTITY: Al"],
        };

        var result = await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card(
            DreamArgs.Entry("IDENTITY: Al", first.PublicId), DreamArgs.Entry("IDENTITY: Al", second.PublicId)));

        if (result.ContainsKey("error"))
        {
            // Refusing the copy is as good as taking both, as long as the call is answered.
            staged.CardEntries.ShouldBeNull();
            return;
        }

        staged.ToCommit(null, null, [], complete: true).CardEntrySources["IDENTITY: Al"]
            .ShouldBe([first.PublicId, second.PublicId]);
    }

    [Fact]
    public async Task AConclusionReadOnlyInPartCannotBeDeleted()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var longOne = await f.AddAsync(string.Join(' ', Enumerable.Repeat("tea", 6_000)), session: null);
        var context = DreamToolKit.Context();
        var read = await DreamToolKit.CallAsync(
            DreamToolKit.Tools(f, DreamAgentLoop.DeductionAgent, context), DreamToolNames.GetRecentConclusions);
        read["conclusions"]!.AsArray().ShouldHaveSingleItem()!["truncated"]!.GetValue<bool>().ShouldBeTrue("the premise");
        var replacement = await f.AddAsync("alice likes coffee now");
        var staged = new DreamStagedChanges();

        var result = await CallAsync(
            new DeleteConclusionsTool(f.Conclusions, context, staged, maxDeletions: 25),
            DreamArgs.Deletions(DreamArgs.Deletion(longOne.PublicId, replacement.PublicId)));

        Error(result).ShouldContain("in full");
        ShouldStageNothing(staged, "read in part");
    }

    [Fact]
    public async Task AManualRefreshThatCoversNoDeletionHasNoLostEvidenceExemption()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var card = await CardAsync(f, "IDENTITY: Al", "ATTRIBUTE: Likes coffee");
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh), card, VisibilityPolicy.Unrestricted)
        {
            CardEntriesLostEvidence = card.Entries,
        };
        var staged = new DreamStagedChanges();

        Error(await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"))))
            .ShouldContain("Entry 2 of the current card");
        ShouldStageNothing(staged, "no covered deletion");
    }

    [Fact]
    public async Task ARemovalsEvidenceGoesToTheCommitToBeCheckedAgain()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var moved = await f.AddAsync("alice moved");
        var card = await CardAsync(f, "ATTRIBUTE: Lives in Porto");
        var staged = new DreamStagedChanges();
        var arguments = DreamArgs.Card();
        arguments["entries"]!.AsArray().Add((JsonNode)DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon", moved.PublicId));
        var removal = await f.AddAsync("alice left Porto");
        arguments["removed"] = new JsonArray(DreamArgs.Entry("ATTRIBUTE: Lives in Porto", removal.PublicId));

        (await CallAsync(new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(card: card), staged), arguments))
            .ContainsKey("error").ShouldBeFalse();

        staged.ToCommit(null, null, [], complete: true).CardSourceIds.ShouldBe([moved.PublicId, removal.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task EntriesThatLostTheirEvidenceDoNotCountAsTheRunsRemovals()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var moved = await f.AddAsync("alice moved");
        string[] lost = [.. Enumerable.Range(0, 11).Select(i => $"ATTRIBUTE: lost {i}")];
        var card = await CardAsync(f, ["ATTRIBUTE: Lives in Porto", .. lost]);
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh), card, VisibilityPolicy.Unrestricted)
        {
            CoversDeletion = true,
            CardEntriesLostEvidence = lost,
        };
        var tool = new UpdatePeerCardTool(f.Conclusions, context, new DreamStagedChanges());

        (await CallAsync(tool, DreamArgs.Card(DreamArgs.Unsourced("ATTRIBUTE: Lives in Porto")))).ContainsKey("error").ShouldBeFalse();
        var arguments = DreamArgs.Card();
        arguments["removed"] = new JsonArray(DreamArgs.Entry("ATTRIBUTE: Lives in Porto", moved.PublicId));

        // One removal by the run, not twelve: the eleven that lost their evidence are not removals.
        (await CallAsync(tool, arguments)).ContainsKey("error").ShouldBeFalse();
    }

    [Fact]
    public async Task AnOmniRunHasNoLostEvidenceExemption()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var card = await CardAsync(f, "IDENTITY: Al", "ATTRIBUTE: Likes coffee");
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.Omni), card, VisibilityPolicy.Unrestricted)
        {
            CoversDeletion = true,
            CardEntriesLostEvidence = card.Entries,
        };
        var staged = new DreamStagedChanges();

        Error(await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"))))
            .ShouldContain("Entry 2 of the current card");
        ShouldStageNothing(staged, "omni");
    }

    [Fact]
    public async Task AnUnchangedEntryMayStayWhateverItsForm()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var source = await f.AddAsync("alice is Al");
        string[] odd = ["likes tea", "  ATTRIBUTE: spaced  ", "ATTRIBUTE: twice", "ATTRIBUTE: twice"];
        string[] entries = [.. odd, .. Enumerable.Range(0, 41).Select(i => $"ATTRIBUTE: fact {i}")];
        var card = await CardAsync(f, entries);
        var tool = new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(card: card), new DreamStagedChanges());
        JsonObject Card(IEnumerable<string> texts) => DreamArgs.Card([.. texts.Select(DreamArgs.Unsourced)]);

        // Kept whole, over 40 entries.
        (await CallAsync(tool, Card(entries))).ContainsKey("error").ShouldBeFalse();

        // One omitted, one corrected.
        var changed = Card(entries.Skip(2));
        changed["entries"]!.AsArray().Add((JsonNode)DreamArgs.Entry("ATTRIBUTE: Likes tea", source.PublicId));
        changed["removed"] = new JsonArray(
            DreamArgs.Entry(odd[0], source.PublicId), DreamArgs.Entry(odd[1], source.PublicId));
        (await CallAsync(tool, changed)).ContainsKey("error").ShouldBeFalse();

        // It may not grow, and what is new follows every rule.
        var grown = Card(entries);
        grown["entries"]!.AsArray().Add((JsonNode)DreamArgs.Entry("ATTRIBUTE: one more", source.PublicId));
        Error(await CallAsync(tool, grown)).ShouldContain("at most 45");
        foreach (var bad in new[] { "no category", "  ATTRIBUTE: padded ", "ATTRIBUTE: fact 0" })
        {
            var arguments = Card(entries.Take(10));
            arguments["entries"]!.AsArray().Add((JsonNode)DreamArgs.Entry(bad, source.PublicId));
            arguments["removed"] = new JsonArray([.. entries.Skip(10).Distinct().Select(t => DreamArgs.Entry(t, source.PublicId))]);
            var roomy = new UpdatePeerCardTool(
                f.Conclusions, DreamToolKit.Context(card: card), new DreamStagedChanges(), maxRemovalsPerConclusion: 100, maxRemovalsPerRun: 100);
            Error(await CallAsync(roomy, arguments), bad).ShouldContain("Entry 11", Case.Sensitive, bad);
        }
    }

    [Fact]
    public async Task ARefreshThatCoversNoDeletionMayKeepAnEntryWithoutSources()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var card = await CardAsync(f, "IDENTITY: Al");
        var staged = new DreamStagedChanges();
        var context = new DreamAgentContext(DreamToolKit.Request(type: DreamType.CardRefresh), card, VisibilityPolicy.Unrestricted);

        (await CallAsync(new UpdatePeerCardTool(f.Conclusions, context, staged), DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"))))
            .ContainsKey("error").ShouldBeFalse();

        staged.CardEntries.ShouldBe(["IDENTITY: Al"]);
    }

    [Fact]
    public async Task DeletingAConclusionTheRunNeverReadIsRejected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var m = await SeedAsync(f);
        var staged = new DreamStagedChanges();
        var context = DreamToolKit.Context();
        var tool = new DeleteConclusionsTool(f.Conclusions, context, staged, maxDeletions: 25);
        JsonObject Arguments() => DreamArgs.Deletions(DreamArgs.Deletion(m.Target.PublicId, m.Replacement.PublicId));

        var error = Error(await CallAsync(tool, Arguments()));

        error.ShouldContain("items[0].id");
        error.ShouldContain("read");
        ShouldStageNothing(staged, "never read");

        await DreamToolKit.ReadAsync(f, context);
        (await CallAsync(tool, Arguments())).ContainsKey("error").ShouldBeFalse();
    }

    [Fact]
    public void StagedChangesNeverDeleteWhatTheyCite()
    {
        // The staging area holds the rule itself, whichever tool stages through it.
        var staged = new DreamStagedChanges();
        staged.Tombstone([new("a", "b", "text a")]);
        staged.SetCard(["IDENTITY: Al"], ["c"]);

        Should.Throw<ArgumentException>(() => staged.Tombstone([new("b", "d", "text b")]), "b is cited as a replacement");
        Should.Throw<ArgumentException>(() => staged.Tombstone([new("c", "d", "text c")]), "c is cited as a card source");
        Should.Throw<ArgumentException>(() => staged.Tombstone([new("d", "a", "text d")]), "a is staged for deletion");
        Should.Throw<ArgumentException>(() => staged.Tombstone([new("d", "e", "text d"), new("e", "f", "text e")]), "e is deleted in the same call");
        Should.Throw<ArgumentException>(() => staged.SetCard(["IDENTITY: Al"], ["a"]), "a is staged for deletion");

        Should.Throw<ArgumentException>(() => staged.Create([Derived("a")]), "a is staged for deletion");
        staged.Created.ShouldBeEmpty();
        staged.Create([Derived("g")]);
        Should.Throw<ArgumentException>(() => staged.Tombstone([new("g", "h", "text g")]), "g is cited as a source");

        staged.TombstonedConclusionIds.ShouldBe(["a"]);
        staged.CitedConclusionIds.ShouldBe(["b", "c", "g"], ignoreOrder: true);
        staged.CardEntries.ShouldBe(["IDENTITY: Al"]);
    }

    [Fact]
    public void CommitCarriesEachDeletionsReplacementAndOnlyTheFinalCardsSources()
    {
        var staged = new DreamStagedChanges();
        staged.Tombstone([new("a", "b", "text a"), new("c", "d", "text c")]);
        staged.SetCard(["IDENTITY: Al"], ["e"]);
        staged.SetCard(["IDENTITY: Alex"], ["f"]);

        var commit = staged.ToCommit(phase: null, expectedCardUpdatedAt: null, [], complete: true);

        commit.Tombstones.ShouldBe([new("a", "b", "text a"), new("c", "d", "text c")]);
        commit.CardSourceIds.ShouldBe(["f"]);
    }

    /// <summary>
    /// bob's memory of alice, a minute apart unless stated: Older; Target and Tied at the same instant; Derived, deduced from
    /// Target; Replacement; Other; InS2, stated in session S2; and Foreign, alice's memory of bob.
    /// </summary>
    private static async Task<Memory> SeedAsync(MemoryFixture f)
    {
        var older = await f.AddAsync("alice lived in Faro");
        var same = await f.Store.Conclusions.InsertAsync(MemoryFixture.W,
        [
            new NewConclusion("bob", "alice", "S1", ConclusionLevel.Explicit, "alice lives in Porto", null, [], null),
            new NewConclusion("bob", "alice", "S1", ConclusionLevel.Explicit, "alice works in Porto", null, [], null),
        ], Ct);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var derived = (await f.Store.Conclusions.InsertAsync(MemoryFixture.W,
            [new NewConclusion("bob", "alice", "S1", ConclusionLevel.Deductive, "alice lives in Portugal", null, [same[0].PublicId], null)],
            Ct)).Single();
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var replacement = await f.AddAsync("alice lives in Lisbon");
        var other = await f.AddAsync("alice works in Lisbon");
        var inS2 = await f.AddAsync("alice moved to Lisbon", session: "S2");
        var foreign = await f.AddAsync("bob lives in Lisbon", observer: "alice", observed: "bob");
        (same[0].CreatedAt, derived.CreatedAt > same[0].CreatedAt).ShouldBe((same[1].CreatedAt, true), "the premise: a tie, then later");
        return new Memory(older, same[0], same[1], derived, replacement, other, inS2, foreign);
    }

    private static async Task<PeerCardRecord> CardAsync(MemoryFixture f, params string[] entries)
    {
        await f.Store.PeerCards.SetAsync(MemoryFixture.W, "bob", "alice", entries, PeerCardAuthor.Api, Ct);
        return (await f.Store.PeerCards.GetAsync(MemoryFixture.W, "bob", "alice", Ct)).ShouldNotBeNull();
    }

    private static NewConclusion Derived(string source) =>
        new("bob", "alice", null, ConclusionLevel.Deductive, "text", null, [source], null);

    private static void ShouldStageNothing(DreamStagedChanges staged, string? because = null)
    {
        staged.TombstonedConclusionIds.ShouldBeEmpty(because);
        staged.CardEntries.ShouldBeNull(because);
        staged.CitedConclusionIds.ShouldBeEmpty(because);
    }

    private static Task<JsonObject> CallAsync(AIFunction tool, JsonObject arguments) =>
        DreamToolKit.CallAsync([tool], tool.Name, arguments);

    private static void ShouldHaveUniformNotFoundErrors(params (string Error, string Id)[] errors) =>
        errors.Select(x => x.Error.Replace($"'{x.Id}'", "'<id>'", StringComparison.Ordinal))
            .Distinct()
            .Count()
            .ShouldBe(1);

    private static string Error(JsonObject result, string? because = null) =>
        result["error"].ShouldNotBeNull($"{because}: an error result, not {result.ToJsonString()}").GetValue<string>();

    private sealed record Memory(
        ConclusionRecord Older,
        ConclusionRecord Target,
        ConclusionRecord Tied,
        ConclusionRecord Derived,
        ConclusionRecord Replacement,
        ConclusionRecord Other,
        ConclusionRecord InS2,
        ConclusionRecord Foreign);
}
