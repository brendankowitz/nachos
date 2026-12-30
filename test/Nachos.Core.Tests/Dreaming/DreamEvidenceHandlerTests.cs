using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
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
    public async Task DeletionRefreshRejectsAnUnsourcedEntryKeptFromTheCard()
    {
        await using var host = new DreamHost();
        var before = await ArrangeCardAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "IDENTITY: Al", "ATTRIBUTE: Likes coffee");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Al")))
            .EnqueueText("removed an entry no conclusion supports");

        await host.HandleAsync(await host.LeaseAsync());

        ErrorOf(host.Chat.Requests[1]).ShouldContain("entries[0].source_ids");
        await ShouldBeUnchangedAsync(host, before);
        host.Item(DreamType.CardRefresh).Error.ShouldBeNull();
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
        await ArrangeCardAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "IDENTITY: Al");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card())
            .EnqueueText("no conclusion supports any entry");

        await host.HandleAsync(await host.LeaseAsync());

        ResultOf(host.Chat.Requests[1]).ShouldNotContain("\"error\"");
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBeEmpty();
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        host.Item(DreamType.CardRefresh).Error.ShouldBeNull();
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
    public async Task ACoveringRefreshRecordsNoListedRemovals()
    {
        await using var host = new DreamHost();
        await ArrangeCardAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "ATTRIBUTE: fact 0", "ATTRIBUTE: fact 1");
        var source = (await host.ConclusionsAsync()).Single().PublicId;
        var arguments = DreamArgs.Card(DreamArgs.Entry("ATTRIBUTE: fact 1", source));
        arguments["removed"] = new JsonArray(DreamArgs.Entry("ATTRIBUTE: fact 0", source));
        host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, arguments).EnqueueText("dropped one");

        await host.HandleAsync(await host.LeaseAsync());

        host.Logs.At(LogLevel.Information).ShouldContain(m =>
            m.Contains("1 entries, 1 removed, justified by []", StringComparison.Ordinal));
        Console.WriteLine(string.Join("\n", host.Logs.Entries.Select(e => e.Message)));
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
