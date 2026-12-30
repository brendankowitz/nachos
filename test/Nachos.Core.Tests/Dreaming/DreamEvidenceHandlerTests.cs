using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// dream-evidence@2 end to end (parent D-52): dreams on the in-memory store through <see cref="DreamHandler"/>, where a
/// rejected deletion or card leaves memory as it was after the run's fenced commit, and a supported one still lands.
/// </summary>
public sealed class DreamEvidenceHandlerTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task DeletionReplacedByItsOwnDeductionIsRejectedAndBothSurvive()
    {
        // B is deduced from A alone, and later: deleting A as superseded by B would cascade to B in the same commit.
        await using var host = new DreamHost();
        await host.SeedAsync();
        var a = await host.DeriveAsync("alice lives in Porto");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var b = await DeduceAsync(host, "alice lives in Portugal", a);
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject())
            .EnqueueToolCall(DreamToolNames.DeleteConclusions,
                DreamArgs.Deletions(DreamArgs.Deletion(a.PublicId, b.PublicId, "superseded")))
            .EnqueueText("deleted nothing")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        var error = ErrorOf(host.Chat.Requests[2]);
        error.ShouldContain("items[0].replaced_by");
        error.ShouldContain($"'{b.PublicId}'");
        (await LiveIdsAsync(host)).ShouldBe([a.PublicId, b.PublicId], ignoreOrder: true);
        host.Item().Error.ShouldBeNull();
        host.Item().PhasesDone.ShouldBe([DreamPhase.Deduction, DreamPhase.Induction]);
    }

    [Fact]
    public async Task ValidReplacementDeletesTheTargetAndCascadesItsDependents()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var a = await host.DeriveAsync("alice lives in Porto");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var dependent = await DeduceAsync(host, "alice lives in Portugal", a);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var b = await host.DeriveAsync("alice lives in Lisbon");
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject())
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(a.PublicId, b.PublicId)))
            .EnqueueText("deleted the old address")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        ResultOf(host.Chat.Requests[2]).ShouldNotContain("\"error\"");
        var live = await LiveIdsAsync(host);
        live.ShouldBe([b.PublicId], "the target is deleted with its dependent; the replacement, with no sources, survives");
        live.ShouldNotContain(dependent.PublicId);
        host.Item().Error.ShouldBeNull();
    }

    [Fact]
    public async Task RejectedDeletionsLeaveTheTargetAndItsDependentsLive()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var older = await host.DeriveAsync("alice lived in Faro");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var a = await host.DeriveAsync("alice lives in Porto");
        var tied = await host.DeriveAsync("alice works in Porto");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var dependent = await DeduceAsync(host, "alice lives in Portugal", a);
        await host.ScheduleAsync(DreamHost.Omni());
        string[] replacements = [tied.PublicId, older.PublicId, a.PublicId, "no-such-id", dependent.PublicId];
        host.Chat.EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject());
        foreach (var replacement in replacements)
        {
            host.Chat.EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(a.PublicId, replacement)));
        }

        host.Chat.EnqueueText("deleted nothing").EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        for (var i = 0; i < replacements.Length; i++)
        {
            var error = ErrorOf(host.Chat.Requests[i + 2]);
            error.ShouldContain("items[0].replaced_by");
            error.ShouldContain($"'{replacements[i]}'");
        }

        (await LiveIdsAsync(host)).ShouldBe([older.PublicId, a.PublicId, tied.PublicId, dependent.PublicId], ignoreOrder: true);
        host.Item().Error.ShouldBeNull();
    }

    [Fact]
    public async Task CardSourceCannotBeDeletedInTheSameRun()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var name = await host.DeriveAsync("alice is called Alice");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await host.DeriveAsync("alice is called Ally");
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject())
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice"))
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(name.PublicId, newer.PublicId)))
            .EnqueueText("added her name")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        var error = ErrorOf(host.Chat.Requests[3]);
        error.ShouldContain("items[0].id");
        error.ShouldContain($"'{name.PublicId}'");
        (await LiveIdsAsync(host)).ShouldBe([name.PublicId, newer.PublicId], ignoreOrder: true);
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Alice"]);
        host.Item().Error.ShouldBeNull();
    }

    [Fact]
    public async Task ConclusionStagedForDeletionCannotBeACardSource()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var name = await host.DeriveAsync("alice is called Alice");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await host.DeriveAsync("alice is called Ally");
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject())
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(name.PublicId, newer.PublicId)))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice"))
            .EnqueueText("deleted her old name")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        var error = ErrorOf(host.Chat.Requests[3]);
        error.ShouldContain("entries[0].source_ids");
        error.ShouldContain($"'{name.PublicId}'");
        (await LiveIdsAsync(host)).ShouldBe([newer.PublicId], "the deletion staged first still commits");
        (await host.CardAsync()).ShouldBeNull("the rejected card is not written");
    }

    [Fact]
    public async Task OmniRejectsANewEntryWithoutSources()
    {
        await using var host = new DreamHost();
        var before = await ArrangeCardAsync(host, DreamHost.Omni(), "IDENTITY: Al");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"), DreamArgs.Unsourced("ATTRIBUTE: Likes tea")))
            .EnqueueText("added an attribute")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[1]).ShouldContain("entries[1].source_ids");
        await ShouldBeUnchangedAsync(host, before);
        host.Item().Error.ShouldBeNull();
    }

    [Fact]
    public async Task OmniKeepsAnUnchangedEntryWithoutSources()
    {
        await using var host = new DreamHost();
        await ArrangeCardAsync(host, DreamHost.Omni(), "IDENTITY: Al");
        var tea = (await host.ConclusionsAsync()).Single(c => c.Content == "alice likes tea");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"), DreamArgs.Entry("ATTRIBUTE: Likes tea", tea.PublicId)))
            .EnqueueText("added an attribute")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        ResultOf(host.Chat.Requests[1]).ShouldNotContain("\"error\"");
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Al", "ATTRIBUTE: Likes tea"]);
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        host.Item().Error.ShouldBeNull();
    }

    [Fact]
    public async Task DeletionRefreshRejectsAnUnsourcedEntryThatLostEvidence()
    {
        await using var host = new DreamHost();
        await LoseEvidenceAsync(host, live: ["IDENTITY: Al"], lost: ["ATTRIBUTE: Likes coffee"]);
        var before = (await host.CardAsync()).ShouldNotBeNull();
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"), DreamArgs.Unsourced("ATTRIBUTE: Likes coffee")))
            .EnqueueText("kept both");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[^1]).ShouldContain("entries[1].source_ids");
        await ShouldBeUnchangedAsync(host, before);
    }

    [Fact]
    public async Task RebuildRejectsAnUnsourcedEntry()
    {
        await using var host = new DreamHost();
        var before = await ArrangeCardAsync(host, DreamHost.Refresh(DreamTrigger.Manual, rebuild: true), "IDENTITY: Al");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al")))
            .EnqueueText("rebuilt the card");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[1]).ShouldContain("entries[0].source_ids");
        await ShouldBeUnchangedAsync(host, before);
    }

    [Fact]
    public async Task EmptyCardClearsTheCard()
    {
        await using var host = new DreamHost();
        await LoseEvidenceAsync(host, live: [], lost: ["IDENTITY: Al"]);
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card())
            .EnqueueText("no conclusion supports any entry");

        await host.HandleAsync(await host.LeaseAsync());

        ResultOf(host.Chat.Requests[^1]).ShouldNotContain("\"error\"");
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBeEmpty();
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
    }

    [Fact]
    public async Task TheRemovalCapCoversBothOmniSpecialists()
    {
        await using var host = new DreamHost();
        string[] entries = [.. Enumerable.Range(0, 5).Select(i => $"ATTRIBUTE: fact {i}")];
        await ArrangeCardAsync(host, DreamHost.Omni(), entries);
        var source = (await host.ConclusionsAsync()).Single().PublicId;
        JsonObject Removing(string[] kept, params string[] gone)
        {
            var arguments = DreamArgs.Card([.. kept.Select(DreamArgs.Unsourced)]);
            arguments["removed"] = new JsonArray([.. gone.Select(text => DreamArgs.Entry(text, source))]);
            return arguments;
        }

        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(entries[3..], entries[..3]))
            .EnqueueText("removed three")
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(entries[4..], entries[3]))
            .EnqueueText("nothing else");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[3]).ShouldContain(source);
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(entries[3..]);
    }

    [Fact]
    public async Task TheTotalRemovalCapCoversBothOmniSpecialists()
    {
        await using var host = new DreamHost();
        string[] entries = [.. Enumerable.Range(0, 12).Select(i => $"ATTRIBUTE: fact {i}")];
        await ArrangeCardAsync(host, DreamHost.Omni(), entries);
        var sources = new List<string> { (await host.ConclusionsAsync()).Single().PublicId };
        for (var i = 1; i < 4; i++)
        {
            sources.Add((await host.DeriveAsync($"alice trivial {i}")).PublicId);
        }

        JsonObject Removing(int from, int to)
        {
            var arguments = DreamArgs.Card([.. entries[to..].Select(DreamArgs.Unsourced)]);
            arguments["removed"] = new JsonArray(
                [.. Enumerable.Range(from, to - from).Select(i => DreamArgs.Entry(entries[i], sources[i / 3]))]);
            return arguments;
        }

        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(0, 9))
            .EnqueueText("removed nine")
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(9, 11))
            .EnqueueText("nothing else");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[3]).ShouldContain("MaxCardRemovalsPerRun");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(entries[9..]);
    }

    /// <summary>
    /// The cap counts per run. A dream whose lease is lost after Deduction committed reruns Induction alone, with a count of
    /// its own, so over its life one dream removes at most twice the cap.
    /// </summary>
    [Fact]
    public async Task ARetriedOmniDreamRemovesAtMostTwiceTheCap()
    {
        const int Cap = DreamOptions.DefaultMaxCardRemovalsPerRun;
        await using var host = new DreamHost();
        string[] entries = [.. Enumerable.Range(0, (2 * Cap) + 2).Select(i => $"ATTRIBUTE: fact {i}")];
        await ArrangeCardAsync(host, DreamHost.Omni(), entries);
        var sources = new List<string> { (await host.ConclusionsAsync()).Single().PublicId };
        for (var i = 1; i < 4; i++)
        {
            sources.Add((await host.DeriveAsync($"alice trivial {i}")).PublicId);
        }

        // Removes entries[from..to] from the card that starts at entries[from].
        JsonObject Removing(int from, int to)
        {
            var arguments = DreamArgs.Card([.. entries[to..].Select(DreamArgs.Unsourced)]);
            arguments["removed"] = new JsonArray(
                [.. Enumerable.Range(from, to - from).Select(i => DreamArgs.Entry(entries[i], sources[(i - from) / 3]))]);
            return arguments;
        }

        WorkLease? competitor = null;
        host.Model.BeforeCall = async call =>
        {
            if (call == 3)
            {
                competitor = await host.StealAsync();
            }
        };
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(0, Cap))
            .EnqueueText("removed the cap")
            .EnqueueText("lost the lease");
        await Should.ThrowAsync<LeaseLostException>(async () => await host.HandleAsync(await host.LeaseAsync()));

        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(Cap, (2 * Cap) + 1))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Removing(Cap, 2 * Cap))
            .EnqueueText("removed the cap again");
        await host.HandleAsync(competitor.ShouldNotBeNull());

        ErrorOf(host.Chat.Requests[^2]).ShouldContain("MaxCardRemovalsPerRun");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(entries[(2 * Cap)..]);
    }

    /// <summary>Each card cap set to 1: two removals by one conclusion, or by two, are refused.</summary>
    [Theory]
    [InlineData(DreamType.Omni, "MaxTargetsPerReplacement")]
    [InlineData(DreamType.Omni, "MaxCardRemovalsPerRun")]
    [InlineData(DreamType.CardRefresh, "MaxTargetsPerReplacement")]
    [InlineData(DreamType.CardRefresh, "MaxCardRemovalsPerRun")]
    public async Task TheConfiguredCardCapsReachEverySpecialist(DreamType type, string cap)
    {
        var perConclusion = cap == "MaxTargetsPerReplacement";
        await using var host = new DreamHost(dream: options =>
        {
            options.MaxTargetsPerReplacement = perConclusion ? 1 : 3;
            options.MaxCardRemovalsPerRun = perConclusion ? 10 : 1;
        });
        string[] entries = ["ATTRIBUTE: fact 0", "ATTRIBUTE: fact 1", "ATTRIBUTE: fact 2"];
        await ArrangeCardAsync(host, type == DreamType.Omni ? DreamHost.Omni() : DreamHost.Refresh(DreamTrigger.Manual), entries);
        var first = (await host.ConclusionsAsync()).Single().PublicId;
        var second = perConclusion ? first : (await host.DeriveAsync("alice likes coffee")).PublicId;
        var arguments = DreamArgs.Card(DreamArgs.Unsourced(entries[2]));
        arguments["removed"] = new JsonArray(DreamArgs.Entry(entries[0], first), DreamArgs.Entry(entries[1], second));
        // An omni dream runs two specialists, deduction then induction; a card refresh runs one.
        var specialists = type == DreamType.Omni ? 2 : 1;
        for (var i = 0; i < specialists; i++)
        {
            host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, arguments.DeepClone().AsObject()).EnqueueText("refused");
        }

        await host.HandleAsync(await host.LeaseAsync());

        for (var i = 0; i < specialists; i++)
        {
            ErrorOf(host.Chat.Requests[(2 * i) + 1]).ShouldContain(perConclusion ? first : cap, Case.Sensitive, $"specialist {i}");
        }

        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(entries);
    }

    [Fact]
    public async Task ACoveringRefreshDropsAnyNumberOfEntriesThatLostEvidence()
    {
        await using var host = new DreamHost();
        string[] lost = [.. Enumerable.Range(0, 12).Select(i => $"ATTRIBUTE: fact {i}")];
        await LoseEvidenceAsync(host, live: ["IDENTITY: Al"], lost);
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al")))
            .EnqueueText("dropped what lost its evidence");

        await host.HandleAsync(await host.LeaseAsync());

        ResultOf(host.Chat.Requests[^1]).ShouldNotContain("\"error\"");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Al"]);
        host.Logs.At(LogLevel.Information).ShouldContain(m =>
            m.Contains("1 entries, 12 removed (12 for lost evidence), justified by []", StringComparison.Ordinal));
        var input = host.Chat.Requests[^2].Messages[1].Text;
        JsonNode.Parse(input)!["entries_that_lost_evidence"]!.AsArray().Select(e => (string)e!).ShouldBe(lost);
        host.Chat.Requests[^2].Options!.Tools!.Single(t => t.Name == DreamToolNames.UpdatePeerCard)
            .Description.ShouldContain("entries_that_lost_evidence");
    }

    [Fact]
    public async Task ACoveringRefreshHoldsSupportedAndApiEntriesToTheOrdinaryRules()
    {
        await using var host = new DreamHost();
        var (tea, _) = await LoseEvidenceAsync(host, live: ["IDENTITY: Al"], lost: ["ATTRIBUTE: Likes coffee"], api: "IDENTITY: the user's");
        var before = (await host.CardAsync()).ShouldNotBeNull();
        var both = DreamArgs.Card();
        both["removed"] = new JsonArray(DreamArgs.Entry("IDENTITY: the user's", tea));
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: the user's")))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al")))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al"), DreamArgs.Unsourced("IDENTITY: the user's")))
            .EnqueueText("done");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[^3]).ShouldContain("Entry 1 of the current card");
        ErrorOf(host.Chat.Requests[^2]).ShouldContain("Entry 3 of the current card");
        ResultOf(host.Chat.Requests[^1]).ShouldNotContain("\"error\"");
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Al", "IDENTITY: the user's"]);
        card.EntrySources.Keys.ShouldBe(["IDENTITY: Al"]);
        host.Logs.At(LogLevel.Information).ShouldContain(m =>
            m.Contains("2 entries, 1 removed (1 for lost evidence), justified by []", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyACoveringRefreshExemptsAnEntryThatLostEvidence()
    {
        await using var host = new DreamHost();
        await LoseEvidenceAsync(host, live: ["IDENTITY: Al"], lost: ["ATTRIBUTE: Likes coffee"]);
        // The queued refresh runs first and changes nothing, so the omni dream is what finds the entry.
        host.Chat.EnqueueText("nothing to change");
        await host.HandleAsync(await host.LeaseAsync());
        (await host.ScheduleAsync(DreamHost.Omni())).ShouldBe(DreamScheduleResult.Scheduled);
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al")))
            .EnqueueText("dropped one")
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[^2]).ShouldContain("Entry 2 of the current card");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Al", "ATTRIBUTE: Likes coffee"]);
    }

    /// <summary>
    /// Leaves a card refresh queued by a real deletion, over a card of dream-written entries: <paramref name="live"/> rest
    /// on a conclusion that stays, <paramref name="lost"/> on the deleted one, and <paramref name="api"/> was added by PUT.
    /// </summary>
    private static async Task<(string Live, string Deleted)> LoseEvidenceAsync(
        DreamHost host, string[] live, string[] lost, string? api = null)
    {
        await host.SeedAsync();
        var tea = await host.DeriveAsync("alice likes tea");
        var coffee = await host.DeriveAsync("alice likes coffee");
        string[] written = [.. live, .. lost];
        await DreamCardAsync(host, [.. live.Select(e => (e, tea.PublicId)), .. lost.Select(e => (e, coffee.PublicId))]);
        if (api is not null)
        {
            await host.Store.PeerCards.SetAsync(
                DreamHost.W, DreamHost.Observer, DreamHost.Observed, [.. written, api], PeerCardAuthor.Api, Ct);
        }

        await host.Store.Conclusions.TombstoneAsync(DreamHost.W, coffee.PublicId, Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        return (tea.PublicId, coffee.PublicId);
    }

    [Fact]
    public async Task AnUnrelatedDeletionDoesNotFreeEntriesWhoseEvidenceLives()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var tea = await host.DeriveAsync("alice likes tea");
        var unrelated = await host.DeriveAsync("alice owns a bike");
        string[] entries = [.. Enumerable.Range(0, 30).Select(i => $"ATTRIBUTE: fact {i}")];
        await DreamCardAsync(host, [.. entries.Select(entry => (entry, tea.PublicId))]);
        await host.Store.Conclusions.TombstoneAsync(DreamHost.W, unrelated.PublicId, Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Entry("INSTRUCTION: the only entry left", tea.PublicId)))
            .EnqueueText("done");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[^1]).ShouldContain("remove or change 30 entries");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(entries);
    }

    /// <summary>A manual card refresh that writes <paramref name="entries"/>, each resting on the conclusion given with it.</summary>
    private static async Task DreamCardAsync(DreamHost host, params (string Text, string SourceId)[] entries)
    {
        (await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual))).ShouldBe(DreamScheduleResult.Scheduled);
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card([.. entries.Select(e => DreamArgs.Entry(e.Text, e.SourceId))]))
            .EnqueueText("written");
        await host.HandleAsync(await host.LeaseAsync());
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe([.. entries.Select(e => e.Text)]);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
    }

    /// <summary>A deductive conclusion of bob about alice whose only source is <paramref name="source"/>, stored now.</summary>
    private static async Task<ConclusionRecord> DeduceAsync(DreamHost host, string content, ConclusionRecord source) =>
        (await host.Store.Conclusions.InsertAsync(DreamHost.W,
        [
            new NewConclusion(DreamHost.Observer, DreamHost.Observed, DreamHost.S, ConclusionLevel.Deductive, content, null,
                [source.PublicId], null),
        ], Ct)).Single();

    /// <summary>
    /// The explicit conclusion "alice likes tea", the card <paramref name="entries"/> written through the API, then
    /// <paramref name="request"/> scheduled.
    /// </summary>
    /// <returns>The card as written.</returns>
    private static async Task<PeerCardRecord> ArrangeCardAsync(DreamHost host, DreamRequest request, params string[] entries)
    {
        await host.SeedAsync();
        await host.DeriveAsync("alice likes tea");
        await host.Store.PeerCards.SetAsync(DreamHost.W, DreamHost.Observer, DreamHost.Observed, entries, PeerCardAuthor.Api, Ct);
        (await host.ScheduleAsync(request)).ShouldBe(DreamScheduleResult.Scheduled);
        var card = (await host.CardAsync()).ShouldNotBeNull();
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        return card;
    }

    /// <summary>The live card is still <paramref name="before"/>: the same entries, written when and by whom it was.</summary>
    private static async Task ShouldBeUnchangedAsync(DreamHost host, PeerCardRecord before)
    {
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(before.Entries);
        (card.UpdatedAt, card.UpdatedBy).ShouldBe((before.UpdatedAt, before.UpdatedBy), "the card was not written");
    }

    private static async Task<IReadOnlyList<string>> LiveIdsAsync(DreamHost host) =>
        [.. (await host.ConclusionsAsync()).Select(c => c.PublicId)];

    /// <summary>The result of the single tool call the previous reply made, as <paramref name="request"/> carries it back.</summary>
    private static string ResultOf(ChatRequest request) =>
        (string)request.Messages[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!;

    private static string ErrorOf(ChatRequest request) =>
        JsonNode.Parse(ResultOf(request))!["error"].ShouldNotBeNull($"an error result, not {ResultOf(request)}").GetValue<string>();
}
