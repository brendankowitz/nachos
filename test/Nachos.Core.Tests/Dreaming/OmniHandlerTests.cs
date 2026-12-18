using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Core.Tests.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// <see cref="OmniDream"/> through <see cref="DreamHandler"/> (spec §11.10, plan D22, D23, D43): Deduction then Induction, one
/// fenced commit each, committed phases never rerun, and the outcome the final commit persisted.
/// </summary>
public sealed class OmniHandlerTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RunsDeductionThenInductionInOrder()
    {
        await using var host = new DreamHost();
        var (tea, _) = await ArrangeAsync(host);
        host.Chat
            .EnqueueToolCall(DreamToolNames.CreateDeductiveConclusions, Deduce("alice drinks tea every morning", tea.PublicId))
            .EnqueueText("recorded one deduction")
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, [])
            .EnqueueText("no pattern yet");

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe(
            [DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent, DreamAgentLoop.InductionAgent]);
        var deduced = (await host.ConclusionsAsync()).Single(c => c.Level == ConclusionLevel.Deductive);
        deduced.Content.ShouldBe("alice drinks tea every morning");
        deduced.SourceIds.ShouldBe([tea.PublicId]);
        // Induction reads what deduction committed.
        var read = host.Chat.Requests[3].Messages[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem();
        ((string)read.Result!).ShouldContain(deduced.PublicId);
        host.Item().PhasesDone.ShouldBe([DreamPhase.Deduction, DreamPhase.Induction]);
    }

    [Fact]
    public async Task BothPhasesUpdateCardWithoutConflict()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Card("IDENTITY: Alice"))
            .EnqueueText("added her name")
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Card("IDENTITY: Alice", "ATTRIBUTE: Drinks tea"))
            .EnqueueText("added an attribute");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe(
            [DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent, DreamAgentLoop.InductionAgent]);
        PeerCardOf(host.Chat.Requests[2]).ShouldBe(["IDENTITY: Alice"], "induction starts from the card deduction committed");
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Alice", "ATTRIBUTE: Drinks tea"]);
        host.Item().Error.ShouldBeNull();
        probe.Outcomes.ShouldBe([("omni", "succeeded")]);
    }

    [Fact]
    public async Task OneSpecialistFailingIsPartiallySucceeded()
    {
        await using var host = new DreamHost();
        var (tea, _) = await ArrangeAsync(host);
        host.Chat
            .EnqueueToolCall(DreamToolNames.CreateDeductiveConclusions, Deduce("alice drinks tea every morning", tea.PublicId))
            .EnqueueText(" ")
            .EnqueueText("no pattern yet");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe("partially_succeeded:deduction_failed");
        item.PhasesDone.ShouldBe([DreamPhase.Induction], "a failed phase is not recorded as done");
        (await host.ConclusionsAsync()).ShouldNotContain(c => c.Level == ConclusionLevel.Deductive, "a failed phase commits nothing");
        probe.Outcomes.ShouldBe([("omni", "partially_succeeded")]);
    }

    [Fact]
    public async Task RoundCapReasonIsRecorded()
    {
        await using var host = new DreamHost(dream: options => options.MaxToolRounds = 1);
        await ArrangeAsync(host);
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, [])
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, [])
            .EnqueueText("no pattern yet");

        await host.HandleAsync(await host.LeaseAsync());

        host.Item().Error.ShouldBe("partially_succeeded:deduction_failed,tool_round_cap");
    }

    [Fact]
    public async Task BothSpecialistsFailingFailsTheItem()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        host.Chat.EnqueueText(" ").EnqueueText(" ");
        var lease = await host.LeaseAsync();
        using var probe = TelemetryProbe.Start();

        var failure = await Should.ThrowAsync<AggregateException>(() => host.HandleAsync(lease));

        failure.InnerExceptions.Select(e => e.GetType()).ShouldBe([typeof(DreamSpecialistException), typeof(DreamSpecialistException)]);
        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Open, "the queue applies its retry and dead-letter policy");
        item.PhasesDone.ShouldBeEmpty();
        item.PartialReasons.ShouldBeEmpty("specialist failures are not persisted; both phases rerun on retry");
        probe.Outcomes.ShouldBeEmpty();
        (await host.CollectionAsync()).NewExplicitCount.ShouldBe(2);
    }

    [Fact]
    public async Task CardConflictIsPartiallySucceeded()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        host.Model.BeforeCall = call => call == 1 ? WriteCardAsync(host, "IDENTITY: Al") : Task.CompletedTask;
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Card("IDENTITY: Alice"))
            .EnqueueText("added her name")
            .EnqueueText("no pattern yet");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe(["IDENTITY: Al"], "the stale card write is dropped");
        PeerCardOf(host.Chat.Requests[2]).ShouldBe(["IDENTITY: Al"], "induction starts from the live card");
        host.Item().Error.ShouldBe("partially_succeeded:card_conflict");
        probe.Outcomes.ShouldBe([("omni", "partially_succeeded")]);
    }

    [Fact]
    public async Task OmniSetsLastDreamAtAndSubtractsSnapshot()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        await host.DeriveAsync("alice reads novels");
        // Two more explicit conclusions arrive while the dream runs: the dream subtracts only the three it started from.
        host.Model.BeforeCall = async call =>
        {
            if (call == 1)
            {
                await host.DeriveAsync("alice reads poetry");
                await host.DeriveAsync("alice reads essays");
                host.Clock.Advance(TimeSpan.FromMinutes(3));
            }
        };
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        var collection = await host.CollectionAsync();
        collection.NewExplicitCount.ShouldBe(2);
        collection.LastDreamAt.ShouldBe(host.Clock.GetUtcNow());
    }

    [Fact]
    public async Task TransientProviderFailureReleasesWithoutCharge()
    {
        // One attempt allowed: a failure that charged it would dead-letter the dream.
        await using var host = new DreamHost(maxAttempts: 1);
        await ArrangeAsync(host);
        host.Chat
            .EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable))
            .EnqueueText("nothing to deduce")
            .EnqueueText("nothing to induce");

        await host.Fixture.StartConsumerAsync();
        await Pump.UntilAsync(host.Clock, () => host.Item().State != DreamItemState.Open, Step);

        host.Item().State.ShouldBe(DreamItemState.Succeeded);
        host.Store.Releases.ShouldHaveSingleItem().Items.ShouldHaveSingleItem().Attempts.ShouldBe(1);
        host.Store.Failures.ShouldBeEmpty();
        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
    }

    [Fact]
    public async Task RetryAfterLeaseLossSkipsCommittedDeduction()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        WorkLease? competitor = null;
        host.Model.BeforeCall = async call =>
        {
            if (call == 2)
            {
                competitor = await host.StealAsync();
            }
        };
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");

        await Should.ThrowAsync<LeaseLostException>(async () => await host.HandleAsync(await host.LeaseAsync()));
        host.Item().PhasesDone.ShouldBe([DreamPhase.Deduction], "the deduction commit landed before the lease was lost");

        host.Chat.EnqueueText("nothing to induce");
        await host.HandleAsync(competitor.ShouldNotBeNull());

        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent, DreamAgentLoop.InductionAgent]);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.PhasesDone.ShouldBe([DreamPhase.Deduction, DreamPhase.Induction]);
    }

    [Fact]
    public async Task TransientFailureInInductionDoesNotRerunDeduction()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        var busy = new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests);
        host.Chat.EnqueueText("nothing to deduce").EnqueueFailure(busy).EnqueueText("nothing to induce");
        var lease = await host.LeaseAsync();

        (await Should.ThrowAsync<HttpRequestException>(() => host.HandleAsync(lease))).ShouldBeSameAs(busy);
        await host.Store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, CancellationToken.None);
        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent, DreamAgentLoop.InductionAgent]);
        host.Item().State.ShouldBe(DreamItemState.Succeeded);
    }

    [Fact]
    public async Task DeductionConflictSurvivesRetryIntoTheFinalError()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        host.Model.BeforeCall = call => call == 1 ? WriteCardAsync(host, "IDENTITY: Al") : Task.CompletedTask;
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, Card("IDENTITY: Alice"))
            .EnqueueText("added her name")
            .EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable))
            .EnqueueText("nothing to induce");
        var lease = await host.LeaseAsync();

        await Should.ThrowAsync<HttpRequestException>(() => host.HandleAsync(lease));
        host.Item().PartialReasons.ShouldBe([DreamPartialReason.CardConflict], "the conflict is persisted with the deduction commit");
        await host.Store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, CancellationToken.None);
        await host.HandleAsync(await host.LeaseAsync());

        host.Item().Error.ShouldBe("partially_succeeded:card_conflict");
    }

    [Fact]
    public async Task AlreadyCompletedPhasesFinalizeWithoutCallingModel()
    {
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        var first = await host.LeaseAsync();
        var begin = await host.Store.Dreams.BeginAsync(first, new DreamOptions().ToThresholds(), CancellationToken.None);
        foreach (var phase in new[] { DreamPhase.Deduction, DreamPhase.Induction })
        {
            await host.Store.Dreams.CommitAsync(first, begin.Request, new DreamCommit([], [], null, null, phase, [], false), CancellationToken.None);
        }

        await host.Store.WorkQueue.ReleaseAsync(first, TimeSpan.Zero, CancellationToken.None);
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        await host.HandleAsync(await host.LeaseAsync());

        host.Chat.Requests.ShouldBeEmpty();
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull();
        var collection = await host.CollectionAsync();
        collection.LastDreamAt.ShouldBe(host.Clock.GetUtcNow());
        collection.NewExplicitCount.ShouldBe(0);
    }

    [Fact]
    public async Task FinalAnswerIncompleteRecordsThePhaseFailure()
    {
        // A final answer the provider cut short (DreamSpecialistException.FinalAnswerIncomplete) adds no reason of its own:
        // only the failed phase.
        foreach (var (cutCall, reason) in new[] { (1, "deduction_failed"), (2, "induction_failed") })
        {
            await using var host = new DreamHost();
            await ArrangeAsync(host);
            host.Model.AfterCall = (call, response) =>
            {
                if (call == cutCall)
                {
                    response.FinishReason = call == 1 ? ChatFinishReason.Length : ChatFinishReason.ContentFilter;
                }

                return response;
            };
            host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");

            await host.HandleAsync(await host.LeaseAsync());

            host.Item().Error.ShouldBe($"partially_succeeded:{reason}");
        }
    }

    /// <summary>Two explicit conclusions of bob about alice, then a manual omni dream of the pair.</summary>
    private static async Task<(ConclusionRecord Tea, ConclusionRecord Coffee)> ArrangeAsync(DreamHost host)
    {
        await host.SeedAsync();
        var tea = await host.DeriveAsync("alice likes tea");
        var coffee = await host.DeriveAsync("alice dislikes coffee");
        await host.ScheduleAsync(DreamHost.Omni());
        return (tea, coffee);
    }

    private static async Task WriteCardAsync(DreamHost host, params string[] entries) =>
        await host.Store.PeerCards.SetAsync(DreamHost.W, DreamHost.Observer, DreamHost.Observed, entries, PeerCardAuthor.Api, CancellationToken.None);

    private static JsonObject Deduce(string content, params string[] sources) => new()
    {
        ["items"] = new JsonArray(new JsonObject
        {
            ["content"] = content,
            ["source_ids"] = new JsonArray([.. sources.Select(id => JsonValue.Create(id))]),
            ["kind"] = "deductive",
        }),
    };

    private static JsonObject Card(params string[] entries) =>
        new() { ["entries"] = new JsonArray([.. entries.Select(entry => JsonValue.Create(entry))]) };

    /// <summary>The <c>peer_card</c> a specialist was given in its first user message.</summary>
    private static string[]? PeerCardOf(ChatRequest request) =>
        JsonNode.Parse(request.Messages[1].Text)!["peer_card"]?.AsArray().Select(entry => (string)entry!).ToArray();
}
