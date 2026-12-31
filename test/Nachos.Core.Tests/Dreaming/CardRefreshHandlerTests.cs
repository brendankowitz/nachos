using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Dreaming;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// <see cref="CardRefreshDream"/> through <see cref="DreamHandler"/> (spec §11.10, plan D5, D8, D19, D20, D23, D29, D43): the
/// card-refresh agent with only the card and search tools, one completing commit of the card it staged, and the outcome that
/// commit persisted.
/// </summary>
public sealed class CardRefreshHandlerTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task OnlyCardAndSearchToolsAreOffered()
    {
        await using var host = new DreamHost();
        var (tea, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual));
        // A model that tries to delete or create a conclusion is told the tool is not offered.
        host.Chat
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject
                {
                    ["id"] = tea.PublicId,
                    ["reason"] = "outdated",
                    ["replaced_by"] = name.PublicId,
                }),
            })
            .EnqueueToolCall(DreamToolNames.CreateDeductiveConclusions, new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject
                {
                    ["content"] = "alice drinks tea every morning",
                    ["source_ids"] = new JsonArray(tea.PublicId),
                    ["kind"] = "deductive",
                }),
            })
            .EnqueueText("nothing to change");

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
        ToolsOf(host.Chat.Requests[0])
            .ShouldBe([DreamToolNames.SearchConclusions, DreamToolNames.SearchMessages, DreamToolNames.UpdatePeerCard]);
        ResultOf(host.Chat.Requests[1]).ShouldContain("\"error\"");
        ResultOf(host.Chat.Requests[2]).ShouldContain("\"error\"");
        (await host.ConclusionsAsync()).Select(c => (c.Level, c.Content))
            .ShouldBe([(ConclusionLevel.Explicit, "alice likes tea"), (ConclusionLevel.Explicit, "alice is called Alice")]);
        Item(host).Error.ShouldBeNull();
    }

    [Fact]
    public async Task RebuildStartsFromAnEmptyCard()
    {
        await using var host = new DreamHost();
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual, rebuild: true), "IDENTITY: Al", "ATTRIBUTE: Likes coffee");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice"))
            .EnqueueText("rebuilt the card from one conclusion");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
        var input = InputOf(host.Chat.Requests[0]);
        ((bool?)input["rebuild"]).ShouldBe(true);
        input["peer_card"].ShouldBeNull("a rebuild never shows the existing card");
        host.Chat.Requests[0].Messages.ShouldNotContain(m => m.Text.Contains("Likes coffee", StringComparison.Ordinal));
        // The commit expects the card Begin read, so the rebuilt card replaces it without a conflict.
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Alice"]);
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        Item(host).Error.ShouldBeNull();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    [Fact]
    public async Task NonRebuildInjectsTheExistingCard()
    {
        await using var host = new DreamHost();
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "IDENTITY: Al", "ATTRIBUTE: Likes coffee");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Al").Removing(name.PublicId, "ATTRIBUTE: Likes coffee"))
            .EnqueueText("removed an entry the evidence contradicts");

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
        var input = InputOf(host.Chat.Requests[0]);
        ((bool?)input["rebuild"]).ShouldBe(false);
        input["peer_card"]!.AsArray().Select(entry => (string)entry!).ShouldBe(["IDENTITY: Al", "ATTRIBUTE: Likes coffee"]);
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Al"]);
        Item(host).Error.ShouldBeNull();
    }

    [Fact]
    public async Task CommitsThroughPolicyValidatedCardOnly()
    {
        await using var host = new DreamHost();
        var (tea, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), "IDENTITY: Al");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Entry("IDENTITY: Al", name.PublicId), DreamArgs.Entry("likes tea", tea.PublicId)))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Entry("IDENTITY: Alice", name.PublicId), DreamArgs.Entry("ATTRIBUTE: Likes tea", tea.PublicId))
                    .Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.Card(
                DreamArgs.Entry("IDENTITY: Alice", name.PublicId),
                DreamArgs.Entry("ATTRIBUTE: Likes tea", tea.PublicId),
                DreamArgs.Entry("ATTRIBUTE: Likes tea", tea.PublicId)))
            .EnqueueText("renamed her and added an attribute");

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe(Enumerable.Repeat(DreamAgentLoop.CardRefreshAgent, 4));
        ResultOf(host.Chat.Requests[1]).ShouldContain("\"error\"", customMessage: "an entry without a category prefix");
        ResultOf(host.Chat.Requests[2]).ShouldNotContain("\"error\"");
        ResultOf(host.Chat.Requests[3]).ShouldContain("\"error\"", customMessage: "a duplicate entry");
        // Only the valid card was staged; a rejected one never replaced it.
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Alice", "ATTRIBUTE: Likes tea"]);
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Dream);
        Item(host).Error.ShouldBeNull();
    }

    [Fact]
    public async Task StaleCardIsReportedAsCardConflict()
    {
        await using var host = new DreamHost();
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), "IDENTITY: Al");
        // The card changes through the API after Begin read it.
        host.Model.BeforeCall = async call =>
        {
            if (call == 1)
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                await WriteCardAsync(host, "IDENTITY: Alicia");
            }
        };
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText("renamed her");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Alicia"], "the stale card write is dropped");
        card.UpdatedBy.ShouldBe(PeerCardAuthor.Api);
        var item = Item(host);
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe("partially_succeeded:card_conflict");
        probe.Outcomes.ShouldBe([("card_refresh", "partially_succeeded")]);
    }

    [Fact]
    public async Task DoesNotMoveSchedulerGates()
    {
        // D20: a card refresh, even one that writes the card, moves no scheduler gate.
        await using var host = new DreamHost();
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), "IDENTITY: Al");
        var before = await host.CollectionAsync();
        before.NewExplicitCount.ShouldBe(2, "the premise: two explicit conclusions to count");
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText("renamed her");

        await host.HandleAsync(await host.LeaseAsync());

        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Alice"]);
        var after = await host.CollectionAsync();
        after.NewExplicitCount.ShouldBe(before.NewExplicitCount);
        after.LastActivityAt.ShouldBe(before.LastActivityAt);
        after.LastDreamAt.ShouldBeNull();
    }

    [Fact]
    public async Task DeletionTriggerIsNeverIdleCancelled()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "IDENTITY: Al");
        // New activity after the refresh was enqueued, and a message not yet derived: either would cancel an idle dream.
        await host.DeriveAsync("alice likes green tea");
        await host.Fixture.SayAsync("I moved to Lisbon");
        host.Chat.EnqueueText("nothing to change");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent]);
        var item = Item(host);
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    [Theory]
    [InlineData(DreamType.Omni)]
    [InlineData(DreamType.CardRefresh)]
    public async Task RunningOutOfInputBudgetIsAPartialSuccessWithAWarning(DreamType type)
    {
        await using var host = new DreamHost(dream: options => options.MaxInputTokens = 8000);
        await ArrangeAsync(host, type == DreamType.Omni ? DreamHost.Omni() : DreamHost.Refresh(DreamTrigger.Manual));
        // A call too large to charge ends the specialist's tool use; it then answers from what it has read.
        var oversized = new JsonObject { ["query"] = string.Concat(Enumerable.Repeat("tea ", 20_000)) };
        for (var specialist = 0; specialist < (type == DreamType.Omni ? 2 : 1); specialist++)
        {
            host.Chat.EnqueueToolCall(DreamToolNames.SearchMessages, oversized.DeepClone().AsObject()).EnqueueText("out of room");
        }

        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Item(type).Error.ShouldBe("partially_succeeded:input_budget");
        probe.Outcomes.ShouldHaveSingleItem().Outcome.ShouldBe("partially_succeeded");
        host.Logs.At(LogLevel.Warning).ShouldContain(m => m.Contains("Dream:MaxInputTokens", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACardWriteIsLoggedWithCountsAndTheIdsThatJustifiedARemoval()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var moved = await host.DeriveAsync("alice lives in Lisbon");
        await host.Store.PeerCards.SetAsync(DreamHost.W, DreamHost.Observer, DreamHost.Observed,
            ["ATTRIBUTE: Lives in Porto"], PeerCardAuthor.Api, CancellationToken.None);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual));
        var arguments = DreamArgs.Card(DreamArgs.Entry("ATTRIBUTE: Lives in Lisbon", moved.PublicId));
        arguments["removed"] = new JsonArray(DreamArgs.Entry("ATTRIBUTE: Lives in Porto", moved.PublicId));
        host.Chat.EnqueueToolCall(DreamToolNames.UpdatePeerCard, arguments).EnqueueText("updated");

        await host.HandleAsync(await host.LeaseAsync());

        host.Logs.At(LogLevel.Information).ShouldContain(m =>
            m.Contains("wrote the card: 1 entries, 1 removed", StringComparison.Ordinal)
            && m.Contains(moved.PublicId, StringComparison.Ordinal));
        host.Logs.Entries.ShouldNotContain(e => e.Message.Contains("Porto", StringComparison.Ordinal)
            || e.Message.Contains("Lisbon", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EachCommitLogsItsCountsAndItsDeletionsByIdOnly()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var old = await host.DeriveAsync("alice lives in Porto");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var current = await host.DeriveAsync("alice lives in Lisbon");
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject())
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(old.PublicId, current.PublicId)))
            .EnqueueText("removed the old address")
            .EnqueueText("no pattern");

        await host.HandleAsync(await host.LeaseAsync());

        var logged = host.Logs.At(LogLevel.Information).ToList();
        logged.ShouldContain(m => m.Contains("0 created, 1 tombstoned, 0 dropped", StringComparison.Ordinal));
        logged.ShouldContain(m => m.Contains(old.PublicId, StringComparison.Ordinal) && m.Contains(current.PublicId, StringComparison.Ordinal));
        host.Logs.Entries.ShouldNotContain(e => e.Message.Contains("Porto", StringComparison.Ordinal)
            || e.Message.Contains("Lisbon", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConclusionChangedSinceTheModelReadItCannotBeDeleted()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var old = await host.DeriveAsync("alice lives in Porto");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var current = await host.DeriveAsync("alice lives in Lisbon");
        await host.ScheduleAsync(DreamHost.Omni());
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, new JsonObject())
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(old.PublicId, current.PublicId)))
            .EnqueueText("done")
            .EnqueueText("no pattern");
        // A derivation enriches the conclusion after the model has read it.
        host.Model.BeforeCall = async call =>
        {
            if (call != 2)
            {
                return;
            }

            await host.Fixture.SayAsync("near the river");
            var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = WorkBatchPolicy.Immediate };
            var lease = (await host.Store.WorkQueue.TryAcquireAsync("deriver", policy, WorkerFixture.Lease, CancellationToken.None))
                .ShouldNotBeNull();
            await host.Store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(
                DreamHost.W, [], [], [new ConclusionReplacement(old.PublicId, "alice lives in Porto, near the river", null)]),
                CancellationToken.None);
        };

        await host.HandleAsync(await host.LeaseAsync());

        var result = host.Chat.Requests[2].Messages[^1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        result.ShouldContain("changed since you read it");
        (await host.ConclusionsAsync()).Select(c => c.Content).ShouldContain("alice lives in Porto, near the river");
    }

    [Fact]
    public async Task NoCardChangeStillCompletes()
    {
        await using var host = new DreamHost();
        var arranged = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "IDENTITY: Alice");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        host.Chat.EnqueueText("every entry rests on a conclusion; nothing to change");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent]);
        await ShouldBeUnchangedAsync(host, arranged.Card!);
        var item = Item(host);
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    [Fact]
    public async Task ManualRebuildPromotedOntoDeletionItemRunsAsRebuild()
    {
        await using var host = new DreamHost();
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Deletion), "IDENTITY: Al", "ATTRIBUTE: Likes coffee");
        var lease = await host.LeaseAsync();
        (await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual, rebuild: true))).ShouldBe(DreamScheduleResult.Promoted);
        // Once the refresh has started, another manual rebuild is a no-op (D5): it is neither joined nor queued behind it.
        DreamScheduleResult? during = null;
        host.Model.BeforeCall = async call =>
        {
            if (call == 1)
            {
                during = await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual, rebuild: true));
            }
        };
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice"))
            .EnqueueText("rebuilt the card from one conclusion");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(lease);

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
        ((string?)lease.Items.ShouldHaveSingleItem().Payload["trigger"]).ShouldBe("deletion", "the leased payload predates the promotion");
        var input = InputOf(host.Chat.Requests[0]);
        ((bool?)input["rebuild"]).ShouldBe(true);
        input["peer_card"].ShouldBeNull();
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Alice"]);
        probe.Spans.ShouldHaveSingleItem().GetTagItem("trigger").ShouldBe("manual");
        during.ShouldBe(DreamScheduleResult.NoOp);
        var key = WorkUnitKeys.Dream(DreamType.CardRefresh, DreamHost.W, DreamHost.Observer, DreamHost.Observed);
        host.Fixture.Inner.ReadDreamItems().Where(row => row.WorkUnitKey == key).ShouldHaveSingleItem();
        Item(host).State.ShouldBe(DreamItemState.Succeeded);
    }

    [Fact]
    public async Task CardRefreshIsResolvedByTheKeyedRegistration()
    {
        await using var host = new DreamHost();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetKeyedService<IDreamRun>(DreamType.CardRefresh).ShouldBeOfType<CardRefreshDream>();
        }

        await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual));
        host.Chat.EnqueueText("nothing to change");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent], "the handler ran the registered card refresh");
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    [Fact]
    public async Task SpecialistFailureFailsTheItem()
    {
        await using var host = new DreamHost();
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), "IDENTITY: Al");
        // The agent stages a card, then gives a blank final answer: a single specialist cannot be partial.
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText(" ");
        var lease = await host.LeaseAsync();
        using var probe = TelemetryProbe.Start();

        await Should.ThrowAsync<DreamSpecialistException>(() => host.HandleAsync(lease));

        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Al"], "nothing staged is committed");
        var item = Item(host);
        item.State.ShouldBe(DreamItemState.Open, "the queue applies its retry and dead-letter policy");
        item.PartialReasons.ShouldBeEmpty();
        probe.Outcomes.ShouldBeEmpty();
    }

    [Fact]
    public async Task SessionScopeComesFromTheBegunRequest()
    {
        await using var host = new DreamHost();
        var scoped = new DreamRequest(
            DreamHost.W, DreamType.CardRefresh, DreamHost.Observer, DreamHost.Observed, false, DreamHost.S, DreamTrigger.Manual);
        await ArrangeAsync(host, scoped);
        host.Chat.EnqueueText("nothing to change");

        await host.HandleAsync(await host.LeaseAsync());

        ((string?)InputOf(host.Chat.Requests.ShouldHaveSingleItem())["session_id"]).ShouldBe(DreamHost.S);
        Item(host).State.ShouldBe(DreamItemState.Succeeded);
    }

    [Fact]
    public async Task NoConclusionSearchLeavesTheCardUnchanged()
    {
        // Without an embedding generator search_conclusions is not offered, so neither is update_peer_card: a card entry rests
        // only on a conclusion the agent found.
        await using var host = new DreamHost(services: services => services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>());
        var arranged = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), "IDENTITY: Al");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(arranged.Name.PublicId, "IDENTITY: Alice"))
            .EnqueueText("I cannot read conclusions, so the card stays as it is");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
        ToolsOf(host.Chat.Requests[0]).ShouldBe([DreamToolNames.SearchMessages]);
        ResultOf(host.Chat.Requests[1]).ShouldContain("\"error\"", customMessage: "a tool not offered stages nothing");
        await ShouldBeUnchangedAsync(host, arranged.Card!);
        var item = Item(host);
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    [Fact]
    public async Task StoreContentionInCardRefreshCommitIsReleasedNotFailed()
    {
        // (guard) D-21: contention the store reports from the card refresh's commit reaches the consumer unchanged and is
        // released; one attempt allowed, so a charged failure would dead-letter the dream.
        await using var host = new DreamHost(maxAttempts: 1, services: ContendedStore.Register);
        var (_, name, _) = await ArrangeAsync(host, DreamHost.Refresh(DreamTrigger.Manual), "IDENTITY: Al");
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText("renamed her")
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice").Removing(name.PublicId, "IDENTITY: Al"))
            .EnqueueText("renamed her");
        using var probe = TelemetryProbe.Start();
        var store = host.Services.GetRequiredService<ContendedStore>();
        var consumer = ActivatorUtilities.CreateInstance<QueueConsumerService>(host.Services, store);
        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await Pump.UntilAsync(
                host.Clock,
                () => !host.Store.Releases.IsEmpty || !host.Store.Failures.IsEmpty || Item(host).State != DreamItemState.Open,
                Step);
            host.Store.Failures.ShouldBeEmpty("contention is transient: released, not failed");
            Item(host).State.ShouldBe(DreamItemState.Open, "the contended attempt ends nothing; the item is released");
            probe.Outcomes.ShouldBeEmpty("a released dream has no outcome yet");
            host.Agents().ShouldBe([DreamAgentLoop.CardRefreshAgent, DreamAgentLoop.CardRefreshAgent]);
            (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Al"], "the contended commit wrote nothing");

            await Pump.UntilAsync(host.Clock, () => Item(host).State != DreamItemState.Open, Step);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }

        var item = Item(host);
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull("contention is no partial reason");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Alice"]);
        host.Store.Releases.ShouldHaveSingleItem().Items.ShouldHaveSingleItem().Attempts.ShouldBe(1);
        store.Commits.ShouldBe(2);
        host.Store.Failures.ShouldBeEmpty();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")], "counted once, by the run that completed; never failed");
    }

    /// <summary>
    /// Two explicit conclusions of bob about alice, the card <paramref name="entries"/> when there are any, then
    /// <paramref name="request"/> scheduled.
    /// </summary>
    /// <returns>The conclusions (alice likes tea; alice is called Alice), and the card as written (null without entries).</returns>
    private static async Task<(ConclusionRecord Tea, ConclusionRecord Name, PeerCardRecord? Card)> ArrangeAsync(
        DreamHost host, DreamRequest request, params string[] entries)
    {
        await host.SeedAsync();
        var tea = await host.DeriveAsync("alice likes tea");
        var name = await host.DeriveAsync("alice is called Alice");
        PeerCardRecord? card = null;
        if (entries.Length > 0)
        {
            await WriteCardAsync(host, entries);
            card = await host.CardAsync();
        }

        (await host.ScheduleAsync(request)).ShouldBe(DreamScheduleResult.Scheduled);
        return (tea, name, card);
    }

    private static DreamItemSnapshot Item(DreamHost host) => host.Item(DreamType.CardRefresh);

    /// <summary>The live card is still <paramref name="before"/>: the same entries, written when and by whom it was.</summary>
    private static async Task ShouldBeUnchangedAsync(DreamHost host, PeerCardRecord before)
    {
        var card = (await host.CardAsync()).ShouldNotBeNull();
        card.Entries.ShouldBe(before.Entries);
        (card.UpdatedAt, card.UpdatedBy).ShouldBe((before.UpdatedAt, before.UpdatedBy), "the card was not written");
    }

    private static async Task WriteCardAsync(DreamHost host, params string[] entries) =>
        await host.Store.PeerCards.SetAsync(
            DreamHost.W, DreamHost.Observer, DreamHost.Observed, entries, PeerCardAuthor.Api, CancellationToken.None);

    /// <summary>The first user message of a specialist run: the peers, the session scope, the rebuild flag and the card.</summary>
    private static JsonObject InputOf(ChatRequest request) => JsonNode.Parse(request.Messages[1].Text)!.AsObject();

    private static IReadOnlyList<string> ToolsOf(ChatRequest request) => [.. request.Options!.Tools!.Select(tool => tool.Name)];

    /// <summary>The result of the single tool call the previous reply made, as <paramref name="request"/> carries it back.</summary>
    private static string ResultOf(ChatRequest request) =>
        (string)request.Messages[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!;

    /// <summary>
    /// A store whose dream store fails the first completing commit with <see cref="StoreContentionException"/>, and which
    /// reports that failure as transient, as the SQL store reports a deadlock (1205); the SQL exception is internal to the
    /// data layer, so this test type stands in for it.
    /// </summary>
    private sealed class ContendedStore(IMemoryStore inner) : IMemoryStore, IDreamStore
    {
        private int _contentions = 1;
        private int _commits;

        /// <summary>The number of <see cref="CommitAsync"/> calls, the contended one included.</summary>
        public int Commits => Volatile.Read(ref _commits);

        public IWorkspaceStore Workspaces => inner.Workspaces;
        public IPeerStore Peers => inner.Peers;
        public ISessionStore Sessions => inner.Sessions;

        public IScopeStore Scopes => inner.Scopes;
        public IMessageStore Messages => inner.Messages;
        public IGrantStore Grants => inner.Grants;
        public IIdempotencyStore Idempotency => inner.Idempotency;
        public IConclusionStore Conclusions => inner.Conclusions;
        public IPeerCardStore PeerCards => inner.PeerCards;
        public IWorkQueue WorkQueue => inner.WorkQueue;
        public IEmbeddingStore Embeddings => inner.Embeddings;
        public ISummaryStore Summaries => inner.Summaries;
        public IMessageSearch Search => inner.Search;
        public IDeletionStore Deletion => inner.Deletion;
        public IDreamStore Dreams => this;

        /// <summary>
        /// Registers the store over the registered one, and the dream handler and the card refresh run on it; the test's
        /// consumer uses it too.
        /// </summary>
        public static void Register(IServiceCollection services)
        {
            services.AddSingleton(provider => new ContendedStore(provider.GetRequiredService<IMemoryStore>()));
            services.Remove(services.Single(d => d.ServiceType == typeof(IWorkHandler) && d.ImplementationType == typeof(DreamHandler)));
            services.AddScoped<IWorkHandler>(provider =>
                ActivatorUtilities.CreateInstance<DreamHandler>(provider, provider.GetRequiredService<ContendedStore>()));
            services.AddKeyedScoped<IDreamRun>(DreamType.CardRefresh, (provider, _) =>
                ActivatorUtilities.CreateInstance<CardRefreshDream>(provider, provider.GetRequiredService<ContendedStore>()));
        }

        public bool IsTransientFailure(Exception exception) =>
            exception is StoreContentionException || inner.IsTransientFailure(exception);

        public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

        public Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct) =>
            inner.Dreams.ScheduleAsync(request, availableAt, ct);

        public Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct) =>
            inner.Dreams.ListCandidatesAsync(minNewExplicit, after, limit, ct);

        public Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct) =>
            inner.Dreams.BeginAsync(lease, thresholds, ct);

        public Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct)
        {
            Interlocked.Increment(ref _commits);
            return commit.Complete && Interlocked.Exchange(ref _contentions, 0) == 1
                ? Task.FromException<DreamCommitResult>(new StoreContentionException())
                : inner.Dreams.CommitAsync(lease, request, commit, ct);
        }

        public Task<DreamCancelResult> CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct) =>
            inner.Dreams.CancelAsync(lease, reason, ct);

        public Task<Page<DreamRunRecord>> ListRunsAsync(
            string workspaceName, string observerName, string observedName, PageRequest page, CancellationToken ct) =>
            inner.Dreams.ListRunsAsync(workspaceName, observerName, observedName, page, ct);

        public Task<DreamRunDetail?> GetRunAsync(string workspaceName, string runId, CancellationToken ct) =>
            inner.Dreams.GetRunAsync(workspaceName, runId, ct);

        public Task<IReadOnlyList<long>> ListDeadLetteredDeletionRefreshesAsync(int limit, CancellationToken ct) =>
            inner.Dreams.ListDeadLetteredDeletionRefreshesAsync(limit, ct);

        public Task<DreamCardClearing?> SettleDeadLetteredDeletionRefreshAsync(long workItemId, CancellationToken ct) =>
            inner.Dreams.SettleDeadLetteredDeletionRefreshAsync(workItemId, ct);

        public Task<int> PruneRunsAsync(TimeSpan retention, CancellationToken ct) =>
            inner.Dreams.PruneRunsAsync(retention, ct);
    }

    private sealed class StoreContentionException()
        : Exception("Transaction was deadlocked on lock resources with another process and has been chosen as the deadlock victim.");
}
