using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming;
using Nachos.Core.Tokens;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Worker;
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
        var (tea, _) = await ArrangeAsync(host);
        var name = await host.DeriveAsync("alice is called Alice");
        // Induction keeps the entry deduction committed without citing it again: it is unchanged from its starting card.
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(name.PublicId, "IDENTITY: Alice"))
            .EnqueueText("added her name")
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard,
                DreamArgs.Card(DreamArgs.Unsourced("IDENTITY: Alice"), DreamArgs.Entry("ATTRIBUTE: Drinks tea", tea.PublicId)))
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

    /// <summary>
    /// Each specialist has an input budget of its own: a budget that either run fits, but not both together, is enough.
    /// </summary>
    [Fact]
    public async Task EachSpecialistHasAnInputBudgetOfItsOwn()
    {
        // What each specialist puts in its transcript, under a budget that does not bind.
        var (deduction, induction) = await TranscriptTokensAsync(maxInputTokens: 1_000_000);
        var budget = Math.Max(deduction, induction) * 3 / 2;
        (deduction + induction).ShouldBeGreaterThan(budget, "one budget for both would not be enough");

        var bounded = await TranscriptTokensAsync(budget);

        // Each run sends what it sent unbounded: nothing was cut. Generated ids shift a count by a few tokens.
        bounded.Deduction.ShouldBeInRange(deduction - 20, deduction + 20);
        bounded.Induction.ShouldBeInRange(induction - 20, induction + 20);
    }

    /// <summary>Runs an omni dream in which each specialist reads once, and counts what each sent last.</summary>
    private static async Task<(int Deduction, int Induction)> TranscriptTokensAsync(int maxInputTokens)
    {
        await using var host = new DreamHost(dream: options => options.MaxInputTokens = maxInputTokens);
        await ArrangeAsync(host);
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, [])
            .EnqueueText("nothing to deduce")
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, [])
            .EnqueueText("nothing to induce");

        await host.HandleAsync(await host.LeaseAsync());

        host.Item().Error.ShouldBeNull();
        var counter = host.Services.GetRequiredService<ITokenCounter>();
        int Tokens(int request) => ModelInputRendering.Count(
            counter, host.Chat.Requests[request].Messages, host.Chat.Requests[request].Options!.Tools);
        return (Tokens(1), Tokens(3));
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
        var (tea, _) = await ArrangeAsync(host);
        host.Model.BeforeCall = call => call == 1 ? WriteCardAsync(host, "IDENTITY: Al") : Task.CompletedTask;
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(tea.PublicId, "ATTRIBUTE: Likes tea"))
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
        var (tea, _) = await ArrangeAsync(host);
        host.Model.BeforeCall = call => call == 1 ? WriteCardAsync(host, "IDENTITY: Al") : Task.CompletedTask;
        host.Chat
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(tea.PublicId, "ATTRIBUTE: Likes tea"))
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

    [Fact]
    public async Task DeletionMidRunEndsBeforeInduction()
    {
        // (guard) The resource starts being deleted while deduction runs: the store discards the deduction commit and ends
        // the item Deleted, and the run returns that outcome without running induction.
        await using var host = new DreamHost();
        await ArrangeAsync(host);
        host.Model.BeforeCall = call => call == 1 ? host.BeginDeletingWorkspaceAsync() : Task.CompletedTask;
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());

        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent], "no induction model call");
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(DreamOutcomes.ResourceDeleted);
        item.PhasesDone.ShouldBeEmpty("the discarded commit recorded no phase");
        probe.Outcomes.ShouldBe([("omni", "deleted")]);
    }

    [Fact]
    public async Task StoreContentionInCommitIsReleasedNotFailed()
    {
        // (guard) D-21: contention the store reports from the deduction commit reaches the consumer unchanged and is released;
        // one attempt allowed, so a charged failure would dead-letter the dream.
        await using var host = new DreamHost(maxAttempts: 1, services: services => ContendedStore.Register(services, ContendedCall.DeductionCommit));
        var (tea, _) = await ArrangeAsync(host);
        var deduce = Deduce("alice drinks tea every morning", tea.PublicId);
        host.Chat
            .EnqueueToolCall(DreamToolNames.CreateDeductiveConclusions, deduce)
            .EnqueueText("recorded one deduction")
            .EnqueueToolCall(DreamToolNames.CreateDeductiveConclusions, deduce)
            .EnqueueText("recorded one deduction")
            .EnqueueText("no pattern yet");
        using var probe = TelemetryProbe.Start();

        await ConsumeThroughContentionAsync(host, probe, atRelease: () =>
        {
            host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent]);
            host.Item().PhasesDone.ShouldBeEmpty("the contended commit persisted nothing");
        });

        AssertSucceededOnceWithoutCharge(host, probe);
        host.Agents().ShouldBe([
            DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent,
            DreamAgentLoop.DeductionAgent, DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
        (await host.ConclusionsAsync()).Count(c => c.Level == ConclusionLevel.Deductive).ShouldBe(1);
    }

    [Fact]
    public async Task StoreContentionInBeginIsReleasedNotFailed()
    {
        // (guard) D-21: contention the store reports from Begin reaches the consumer unchanged and is released, before any
        // model call; one attempt allowed, so a charged failure would dead-letter the dream.
        await using var host = new DreamHost(maxAttempts: 1, services: services => ContendedStore.Register(services, ContendedCall.Begin));
        await ArrangeAsync(host);
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");
        using var probe = TelemetryProbe.Start();

        await ConsumeThroughContentionAsync(host, probe, atRelease: () => host.Chat.Requests.ShouldBeEmpty());

        AssertSucceededOnceWithoutCharge(host, probe);
        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
    }

    /// <summary>
    /// Runs a consumer on the host's <see cref="ContendedStore"/> until its first release, checks that the contended attempt
    /// failed nothing and counted nothing, then runs it until the dream ends, and stops it, so every count is in.
    /// </summary>
    private static async Task ConsumeThroughContentionAsync(DreamHost host, TelemetryProbe probe, Action atRelease)
    {
        // The consumer, the handler and the run share the contended store, as they share the database store in production.
        var store = host.Services.GetRequiredService<ContendedStore>();
        var consumer = ActivatorUtilities.CreateInstance<QueueConsumerService>(host.Services, store);
        await consumer.StartAsync(CancellationToken.None);
        try
        {
            // Stops on whatever ends the contended attempt: a release, a failure, or a dream that ended without either.
            await Pump.UntilAsync(
                host.Clock,
                () => !host.Store.Releases.IsEmpty || !host.Store.Failures.IsEmpty || host.Item().State != DreamItemState.Open,
                Step);
            host.Store.Failures.ShouldBeEmpty("contention is transient: released, not failed");
            host.Item().State.ShouldBe(DreamItemState.Open, "the contended attempt ends nothing; the item is released");
            probe.Outcomes.ShouldBeEmpty("a released dream has no outcome yet");
            atRelease();

            await Pump.UntilAsync(host.Clock, () => host.Item().State != DreamItemState.Open, Step);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    private static void AssertSucceededOnceWithoutCharge(DreamHost host, TelemetryProbe probe)
    {
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull("contention is no partial reason");
        item.PhasesDone.ShouldBe([DreamPhase.Deduction, DreamPhase.Induction]);
        host.Store.Releases.ShouldHaveSingleItem().Items.ShouldHaveSingleItem().Attempts.ShouldBe(1);
        host.Services.GetRequiredService<ContendedStore>().Begins.Select(lease => lease.Items.Single().Attempts)
            .ShouldBe([1, 1], "the released attempt was given back");
        host.Store.Failures.ShouldBeEmpty();
        probe.Outcomes.ShouldBe([("omni", "succeeded")], "counted once, by the run that completed; never failed");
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

    /// <summary>The <c>peer_card</c> a specialist was given in its first user message.</summary>
    private static string[]? PeerCardOf(ChatRequest request) =>
        JsonNode.Parse(request.Messages[1].Text)!["peer_card"]?.AsArray().Select(entry => (string)entry!).ToArray();

    private enum ContendedCall
    {
        Begin,
        DeductionCommit,
    }

    /// <summary>
    /// A store whose dream store fails once with <see cref="StoreContentionException"/>, from Begin or from the deduction
    /// commit, and which reports that failure as transient, as the SQL store reports a deadlock (1205) or a
    /// <c>DreamEnqueueContentionException</c>; both are internal to the data layer, so this test type stands in for them.
    /// </summary>
    private sealed class ContendedStore(IMemoryStore inner, ContendedCall call) : IMemoryStore, IDreamStore
    {
        private int _contentions = 1;

        /// <summary>The lease of every <see cref="BeginAsync"/> call, the contended one included.</summary>
        public ConcurrentQueue<WorkLease> Begins { get; } = new();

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
        /// Registers the store over the registered one, and the dream handler and the omni run on it; the test's consumer
        /// uses it too (<see cref="ConsumeThroughContentionAsync"/>).
        /// </summary>
        public static void Register(IServiceCollection services, ContendedCall call)
        {
            services.AddSingleton(provider => new ContendedStore(provider.GetRequiredService<IMemoryStore>(), call));
            services.Remove(services.Single(d => d.ServiceType == typeof(IWorkHandler) && d.ImplementationType == typeof(DreamHandler)));
            services.AddScoped<IWorkHandler>(provider =>
                ActivatorUtilities.CreateInstance<DreamHandler>(provider, provider.GetRequiredService<ContendedStore>()));
            services.AddKeyedScoped<IDreamRun>(DreamType.Omni, (provider, _) =>
                ActivatorUtilities.CreateInstance<OmniDream>(provider, provider.GetRequiredService<ContendedStore>()));
        }

        public bool IsTransientFailure(Exception exception) =>
            exception is StoreContentionException || inner.IsTransientFailure(exception);

        public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

        public Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct) =>
            inner.Dreams.ScheduleAsync(request, availableAt, ct);

        public Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct) =>
            inner.Dreams.ListCandidatesAsync(minNewExplicit, after, limit, ct);

        public Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct)
        {
            Begins.Enqueue(lease);
            return call == ContendedCall.Begin && Contend()
                ? Task.FromException<DreamBegin>(new StoreContentionException())
                : inner.Dreams.BeginAsync(lease, thresholds, ct);
        }

        public Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct) =>
            call == ContendedCall.DeductionCommit && commit.Phase == DreamPhase.Deduction && Contend()
                ? Task.FromException<DreamCommitResult>(new StoreContentionException())
                : inner.Dreams.CommitAsync(lease, request, commit, ct);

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

        private bool Contend() => Interlocked.Exchange(ref _contentions, 0) == 1;
    }

    private sealed class StoreContentionException()
        : Exception("Transaction was deadlocked on lock resources with another process and has been chosen as the deadlock victim.");
}
