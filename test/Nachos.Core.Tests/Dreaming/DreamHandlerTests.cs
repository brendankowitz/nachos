using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Configuration;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Tests.Deriver;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// <see cref="DreamHandler"/> (spec §10.4, plan D5, D12, D29, D33, D43): begin first, re-check enabled, dispatch to the
/// keyed run, and report exactly the outcome the store persisted.
/// </summary>
public sealed class DreamHandlerTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task BeginIsTheFirstStoreCall()
    {
        var run = new FakeRun();
        await using var host = new DreamHost(omni: run);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        var lease = await host.LeaseAsync();

        var calls = await host.HandleRecordedAsync(lease);

        calls.ShouldBe(["IDreamStore.BeginAsync", "IWorkspaceStore.GetAsync"], "Begin, then the enabled re-check, then the run");
        run.Calls.ShouldHaveSingleItem();

        // A dream the store ends at Begin reads nothing else.
        await using var deleting = new DreamHost(omni: run);
        await deleting.SeedAsync();
        await deleting.ScheduleAsync(DreamHost.Omni());
        var ended = await deleting.LeaseAsync();
        await deleting.BeginDeletingWorkspaceAsync();

        (await deleting.HandleRecordedAsync(ended)).ShouldBe(["IDreamStore.BeginAsync"]);
        run.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ADreamOfAScopeThatExistsAnyway_EndsWithoutAModelCall()
    {
        var run = new FakeRun();
        await using var host = new DreamHost(omni: run);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        var lease = await host.LeaseAsync();

        var scope = host.Services.CreateAsyncScope();
        await using (scope)
        {
            var store = new DreamSchedulerTests.DreamingStore(host.Store, ScopeObserverDreams.Over(host.Store.Dreams));
            await ActivatorUtilities.CreateInstance<DreamHandler>(scope.ServiceProvider, (IMemoryStore)store)
                .HandleAsync(lease, CancellationToken.None);
        }

        host.Item().Error.ShouldBe("cancelled_scope");
        run.Calls.ShouldBeEmpty();
        host.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CancelledIdleDreamCallsNoModel()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.DeriveAsync("alice likes tea");
        host.Clock.Advance(TimeSpan.FromMinutes(61));
        await host.ScheduleAsync(DreamHost.Omni(DreamTrigger.Idle));
        // New activity after the dream was enqueued.
        await host.DeriveAsync("alice likes green tea");
        var lease = await host.LeaseAsync();
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(lease);

        host.Chat.Requests.ShouldBeEmpty();
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(DreamOutcomes.CancelledNewActivity);
        probe.Outcomes.ShouldBe([("omni", "cancelled")]);
        host.Logs.At(LogLevel.Warning).ShouldContain(m => m.Contains("was cancelled", StringComparison.Ordinal));
        (await host.CollectionAsync()).NewExplicitCount.ShouldBe(2, "a cancelled dream consumes no count");
    }

    [Fact]
    public async Task PendingDerivationBlocksRecheck()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.DeriveAsync("alice likes tea");
        host.Clock.Advance(TimeSpan.FromMinutes(61));
        await host.ScheduleAsync(DreamHost.Omni(DreamTrigger.Idle));
        // A message from alice that bob observes, not yet derived.
        await host.Fixture.SayAsync("I moved to Lisbon");
        var lease = await host.LeaseAsync();

        await host.HandleAsync(lease);

        host.Chat.Requests.ShouldBeEmpty();
        host.Item().Error.ShouldBe(DreamOutcomes.CancelledNewActivity);
        var collection = await host.CollectionAsync();
        collection.NewExplicitCount.ShouldBe(1);
        collection.LastDreamAt.ShouldBeNull();
    }

    [Fact]
    public async Task ManualDreamIsNotCancelledByActivity()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.DeriveAsync("alice likes tea");
        await host.ScheduleAsync(DreamHost.Omni());
        await host.DeriveAsync("alice likes green tea");
        await host.Fixture.SayAsync("still deriving");
        var lease = await host.LeaseAsync();
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");

        await host.HandleAsync(lease);

        host.Agents().ShouldBe([DreamAgentLoop.DeductionAgent, DreamAgentLoop.InductionAgent]);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBeNull();
        (await host.CollectionAsync()).LastDreamAt.ShouldBe(host.Clock.GetUtcNow());
    }

    [Fact]
    public async Task PromotedRebuildIsHonouredEvenIfLeasedPayloadWasStale()
    {
        var refresh = new FakeRun();
        await using var host = new DreamHost(cardRefresh: refresh);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Deletion));
        var lease = await host.LeaseAsync();
        (await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual, rebuild: true))).ShouldBe(DreamScheduleResult.Promoted);
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(lease);

        var leased = lease.Items.ShouldHaveSingleItem().Payload;
        ((bool?)leased["rebuild"]).ShouldBe(false, "the leased payload predates the promotion");
        ((string?)leased["trigger"]).ShouldBe("deletion");
        var context = refresh.Calls.ShouldHaveSingleItem();
        context.Request.Rebuild.ShouldBeTrue();
        context.Request.Trigger.ShouldBe(DreamTrigger.Manual);
        context.Lease.ShouldBeSameAs(lease);
        probe.Spans.ShouldHaveSingleItem().GetTagItem("trigger").ShouldBe("manual");
    }

    [Fact]
    public async Task LeaseLostStopsSilently()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        var lease = await host.LeaseAsync();
        WorkLease? competitor = null;
        host.Model.BeforeCall = async _ => competitor ??= await host.StealAsync();
        host.Chat.EnqueueText("nothing to deduce");
        using var probe = TelemetryProbe.Start();

        await Should.ThrowAsync<LeaseLostException>(() => host.HandleAsync(lease));

        probe.Outcomes.ShouldBeEmpty();
        host.Logs.Entries.Where(e => e.Level >= LogLevel.Warning).ShouldBeEmpty();
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Open);
        item.PhasesDone.ShouldBeEmpty("the deduction commit under the lost lease wrote nothing");

        // The new owner runs the dream from the start.
        host.Model.BeforeCall = null;
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");
        await host.HandleAsync(competitor.ShouldNotBeNull());
        host.Item().State.ShouldBe(DreamItemState.Succeeded);
        probe.Outcomes.ShouldBe([("omni", "succeeded")]);
    }

    [Fact]
    public async Task DeletingResourceEndsWithResourceDeleted()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni(session: DreamHost.S));
        var lease = await host.LeaseAsync();
        await host.Store.Deletion.BeginDeleteSessionAsync(DreamHost.W, DreamHost.S, CancellationToken.None);
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(lease);

        host.Chat.Requests.ShouldBeEmpty();
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe(DreamOutcomes.ResourceDeleted);
        probe.Outcomes.ShouldBe([("omni", "deleted")]);
    }

    [Fact]
    public async Task UnregisteredDreamTypeUsesNormalFailurePolicy()
    {
        // No run is registered for card_refresh: the handler fails the way any handler does, and the queue retries and
        // dead-letters it under its usual policy (three attempts here), with no transient release.
        await using var host = new DreamHost(services: services => services.RemoveAllKeyed<IDreamRun>(DreamType.CardRefresh));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetKeyedService<IDreamRun>(DreamType.CardRefresh).ShouldBeNull("the premise: no card refresh run");
        }

        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual));
        using var probe = TelemetryProbe.Start();

        var consumer = await host.Fixture.StartConsumerAsync();
        await Pump.UntilAsync(host.Clock, async () => (await host.Fixture.QueueAsync()).DeadLettered == 1, Step);
        // Stopping waits for the loop to finish the unit, dead-letter hook included.
        await consumer.StopAsync(CancellationToken.None);

        host.Store.Failures.Count.ShouldBe(3);
        host.Store.Releases.ShouldBeEmpty();
        var item = host.Item(DreamType.CardRefresh);
        item.State.ShouldBe(DreamItemState.DeadLettered);
        item.Error.ShouldBe($"handler_failed: {typeof(InvalidOperationException).FullName}");
        probe.Outcomes.ShouldBe([("card_refresh", "failed")]);
        host.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CardRefreshDispatchesToTheKeyedRun()
    {
        var omni = new FakeRun();
        var refresh = new FakeRun();
        await using var host = new DreamHost(omni: omni, cardRefresh: refresh);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Manual));
        var lease = await host.LeaseAsync();
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(lease);

        omni.Calls.ShouldBeEmpty();
        var context = refresh.Calls.ShouldHaveSingleItem();
        context.Lease.ShouldBeSameAs(lease);
        context.Request.ShouldBe(DreamHost.Refresh(DreamTrigger.Manual));
        context.Snapshot.PhasesDone.ShouldBeEmpty();
        probe.Outcomes.ShouldBe([("card_refresh", "succeeded")]);
    }

    [Fact]
    public async Task DisabledConfigCancelsWithoutModelForEveryTrigger()
    {
        (DreamRequest Request, string Section)[] cases =
        [
            (DreamHost.Omni(DreamTrigger.Manual), "dream"),
            (DreamHost.Omni(DreamTrigger.Idle), "reasoning"),
            (DreamHost.Refresh(DreamTrigger.Deletion), "dream"),
            (DreamHost.Refresh(DreamTrigger.Manual, rebuild: true), "reasoning"),
        ];
        foreach (var (request, section) in cases)
        {
            var runs = new FakeRun();
            await using var host = new DreamHost(omni: runs, cardRefresh: runs);
            await host.SeedAsync();
            await host.DeriveAsync("alice likes tea");
            host.Clock.Advance(TimeSpan.FromMinutes(61));
            await host.DisableAsync(section);
            await host.ScheduleAsync(request);
            var lease = await host.LeaseAsync();
            using var probe = TelemetryProbe.Start();

            await host.HandleAsync(lease);

            var label = $"{request.Type} {request.Trigger}, {section} disabled";
            runs.Calls.ShouldBeEmpty(label);
            host.Chat.Requests.ShouldBeEmpty(label);
            host.Item(request.Type).Error.ShouldBe(DreamOutcomes.CancelledDisabled, label);
            probe.Outcomes.ShouldBe([(request.Type == DreamType.Omni ? "omni" : "card_refresh", "cancelled")], label);
            host.Logs.At(LogLevel.Warning).ShouldContain(m => m.Contains("was cancelled", StringComparison.Ordinal), label);
        }
    }

    [Fact]
    public async Task DisabledConfigConsumesNoCounts()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.DeriveAsync("alice likes tea");
        await host.DeriveAsync("alice likes green tea");
        host.Clock.Advance(TimeSpan.FromMinutes(61));
        await host.ScheduleAsync(DreamHost.Omni(DreamTrigger.Idle));
        await host.DisableAsync("reasoning");
        var lease = await host.LeaseAsync();

        await host.HandleAsync(lease);

        host.Item().Error.ShouldBe(DreamOutcomes.CancelledDisabled);
        var collection = await host.CollectionAsync();
        collection.NewExplicitCount.ShouldBe(2);
        collection.LastDreamAt.ShouldBeNull();
    }

    [Fact]
    public async Task SessionScopeComesFromTheBegunRequest()
    {
        var omni = new FakeRun();
        await using var host = new DreamHost(omni: omni);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni(session: DreamHost.S));
        var lease = await host.LeaseAsync();
        // An unscoped manual request clears the scope of the unstarted item (D29).
        (await host.ScheduleAsync(DreamHost.Omni())).ShouldBe(DreamScheduleResult.Promoted);

        await host.HandleAsync(lease);

        ((string?)lease.Items.ShouldHaveSingleItem().Payload["session_id"]).ShouldBe(DreamHost.S);
        omni.Calls.ShouldHaveSingleItem().Request.SessionName.ShouldBeNull();
    }

    [Fact]
    public async Task EverySucceededPartialCancelledAndDeletedOutcomeIsCountedOnce()
    {
        using var probe = TelemetryProbe.Start();

        await using (var succeeded = new DreamHost())
        {
            await succeeded.SeedAsync();
            await succeeded.ScheduleAsync(DreamHost.Omni());
            succeeded.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");
            await succeeded.HandleAsync(await succeeded.LeaseAsync());
        }

        await using (var partial = new DreamHost())
        {
            await partial.SeedAsync();
            await partial.ScheduleAsync(DreamHost.Omni());
            partial.Chat.EnqueueText(" ").EnqueueText("nothing to induce");
            await partial.HandleAsync(await partial.LeaseAsync());
        }

        await using (var cancelled = new DreamHost())
        {
            await cancelled.SeedAsync();
            await cancelled.DisableAsync("dream");
            await cancelled.ScheduleAsync(DreamHost.Omni());
            await cancelled.HandleAsync(await cancelled.LeaseAsync());
        }

        await using (var deleted = new DreamHost())
        {
            await deleted.SeedAsync();
            await deleted.ScheduleAsync(DreamHost.Omni());
            var lease = await deleted.LeaseAsync();
            await deleted.BeginDeletingWorkspaceAsync();
            await deleted.HandleAsync(lease);
        }

        probe.Outcomes.ShouldBe([("omni", "succeeded"), ("omni", "partially_succeeded"), ("omni", "cancelled"), ("omni", "deleted")]);
    }

    [Fact]
    public async Task OneSpanPerHandledLeaseWithTypeAndTriggerTags()
    {
        await using var host = new DreamHost(cardRefresh: new FakeRun());
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        await host.ScheduleAsync(DreamHost.Refresh(DreamTrigger.Deletion));
        host.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(await host.LeaseAsync());
        await host.HandleAsync(await host.LeaseAsync());

        probe.Spans.Select(span => (span.OperationName, (string?)span.GetTagItem("type"), (string?)span.GetTagItem("trigger")))
            .ShouldBe(
                [(DreamTelemetry.DreamSpanName, "omni", "manual"), (DreamTelemetry.DreamSpanName, "card_refresh", "deletion")],
                ignoreOrder: true);
    }

    [Fact]
    public async Task OutcomeComesFromTheTerminalCommitResult()
    {
        // The run reports each outcome without completing anything, so the stored row says the item is still open: the
        // handler counts what the run returned and never reads or classifies the row.
        var omni = new FakeRun();
        await using var host = new DreamHost(omni: omni);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        DreamOutcome[] outcomes = [DreamOutcome.Succeeded, DreamOutcome.PartiallySucceeded, DreamOutcome.Cancelled, DreamOutcome.Deleted];
        using var probe = TelemetryProbe.Start();

        foreach (var outcome in outcomes)
        {
            omni.Outcomes.Enqueue(outcome);
            var lease = await host.LeaseAsync();
            await host.HandleAsync(lease);
            await host.Store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, CancellationToken.None);
        }

        probe.Outcomes.ShouldBe(
            [("omni", "succeeded"), ("omni", "partially_succeeded"), ("omni", "cancelled"), ("omni", "deleted")]);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Open);
        item.Error.ShouldBeNull();
    }

    [Fact]
    public async Task RetryAllDoneShortcutReportsItsTerminalOutcome()
    {
        // Both phases committed under an earlier lease, which was lost before the completing commit: the retry completes the
        // item with an empty fenced commit and reports that commit's terminal outcome, without a model call.
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        var first = await host.LeaseAsync();
        var begin = await host.Store.Dreams.BeginAsync(first, new DreamOptions().ToThresholds(), CancellationToken.None);
        await host.Store.Dreams.CommitAsync(first, begin.Request,
            new DreamCommit([], [], null, null, DreamPhase.Deduction, [DreamPartialReason.CardConflict], false), CancellationToken.None);
        await host.Store.Dreams.CommitAsync(first, begin.Request,
            new DreamCommit([], [], null, null, DreamPhase.Induction, [], false), CancellationToken.None);
        await host.Store.WorkQueue.ReleaseAsync(first, TimeSpan.Zero, CancellationToken.None);
        var retry = await host.LeaseAsync();
        using var probe = TelemetryProbe.Start();

        await host.HandleAsync(retry);

        host.Chat.Requests.ShouldBeEmpty();
        probe.Outcomes.ShouldBe([("omni", "partially_succeeded")]);
        var item = host.Item();
        item.State.ShouldBe(DreamItemState.Succeeded);
        item.Error.ShouldBe("partially_succeeded:card_conflict");
    }

    [Fact]
    public async Task LeaseLostEmitsNothing()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        var lease = await host.LeaseAsync();
        await host.StealAsync();
        using var probe = TelemetryProbe.Start();

        // Lost before Begin: nothing was handled.
        await Should.ThrowAsync<LeaseLostException>(() => host.HandleAsync(lease));
        probe.Outcomes.ShouldBeEmpty();
        probe.Ended.ShouldBeEmpty();

        // Lost during the run: the span is not recorded and nothing is counted; the new owner reports the dream.
        await using var during = new DreamHost();
        await during.SeedAsync();
        await during.ScheduleAsync(DreamHost.Omni());
        var running = await during.LeaseAsync();
        during.Model.BeforeCall = async _ => { await during.StealAsync(); };
        during.Chat.EnqueueText("nothing to deduce");

        await Should.ThrowAsync<LeaseLostException>(() => during.HandleAsync(running));
        probe.Outcomes.ShouldBeEmpty();
        var span = probe.Ended.ShouldHaveSingleItem();
        span.Recorded.ShouldBeFalse();
        span.Status.ShouldBe(ActivityStatusCode.Unset, "a lost lease is not an error");
        span.GetTagItem("error.type").ShouldBeNull();
    }

    [Fact]
    public async Task CancelledHandlerEmitsNothing()
    {
        // The lease keeper cancels the handler's token when a renewal finds the lease lost, and shutdown cancels it too: the
        // run's OperationCanceledException then ends the dream as a lost lease does.
        var omni = new FakeRun();
        await using var host = new DreamHost(omni: omni);
        await host.SeedAsync();
        await host.ScheduleAsync(DreamHost.Omni());
        using var cancel = new CancellationTokenSource();
        omni.OnRun = ct =>
        {
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
        };
        using var probe = TelemetryProbe.Start();

        await Should.ThrowAsync<OperationCanceledException>(async () => await host.HandleAsync(await host.LeaseAsync(), cancel.Token));

        probe.Outcomes.ShouldBeEmpty();
        var span = probe.Ended.ShouldHaveSingleItem();
        span.Recorded.ShouldBeFalse();
        span.Status.ShouldBe(ActivityStatusCode.Unset, "a cancelled handler is not an error");
        span.GetTagItem("error.type").ShouldBeNull();

        // Guard: a cancellation the handler was not asked for (a timeout, say) is a failure like any other.
        await using var timedOut = new DreamHost(omni: omni);
        await timedOut.SeedAsync();
        await timedOut.ScheduleAsync(DreamHost.Omni());
        omni.OnRun = _ => throw new OperationCanceledException();

        await Should.ThrowAsync<OperationCanceledException>(async () => await timedOut.HandleAsync(await timedOut.LeaseAsync()));

        probe.Outcomes.ShouldBeEmpty();
        var failed = probe.Spans.ShouldHaveSingleItem();
        failed.Status.ShouldBe(ActivityStatusCode.Error);
        failed.GetTagItem("error.type").ShouldBe(typeof(OperationCanceledException).FullName);
    }

    [Fact]
    public async Task RunReturningFailedOrUnknownIsAFailure()
    {
        // A run reports only a completion; failing is the queue's job, and unknown is never reported (D12, D43).
        DreamOutcome[] invalid = [DreamOutcome.Failed, DreamOutcome.Unknown];
        foreach (var outcome in invalid)
        {
            var omni = new FakeRun();
            omni.Outcomes.Enqueue(outcome);
            await using var host = new DreamHost(omni: omni);
            await host.SeedAsync();
            await host.ScheduleAsync(DreamHost.Omni());
            using var probe = TelemetryProbe.Start();

            var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await host.HandleAsync(await host.LeaseAsync()));

            ex.Message.ShouldContain(outcome.ToString(), Case.Sensitive, outcome.ToString());
            probe.Outcomes.ShouldBeEmpty(outcome.ToString());
            probe.Spans.ShouldHaveSingleItem(outcome.ToString()).Status.ShouldBe(ActivityStatusCode.Error, outcome.ToString());
        }
    }

    [Fact]
    public async Task PartialAndCancelledCompletionsLogWarnings()
    {
        static bool FromHandler(string message) =>
            message.StartsWith("Dream Omni of W (bob, alice)", StringComparison.Ordinal);

        await using (var succeeded = new DreamHost())
        {
            await succeeded.SeedAsync();
            await succeeded.ScheduleAsync(DreamHost.Omni());
            succeeded.Chat.EnqueueText("nothing to deduce").EnqueueText("nothing to induce");
            await succeeded.HandleAsync(await succeeded.LeaseAsync());
            succeeded.Item().State.ShouldBe(DreamItemState.Succeeded);
            succeeded.Logs.At(LogLevel.Warning).ShouldBeEmpty("a dream that succeeded warns of nothing");
        }

        await using (var partial = new DreamHost())
        {
            await partial.SeedAsync();
            await partial.ScheduleAsync(DreamHost.Omni());
            partial.Chat.EnqueueText("nothing to deduce").EnqueueText(" ");
            await partial.HandleAsync(await partial.LeaseAsync());
            partial.Logs.At(LogLevel.Warning).Where(FromHandler)
                .ShouldBe(["Dream Omni of W (bob, alice) partially succeeded; its item records why."]);
        }

        await using (var cancelled = new DreamHost())
        {
            await cancelled.SeedAsync();
            await cancelled.DisableAsync("dream");
            await cancelled.ScheduleAsync(DreamHost.Omni());
            await cancelled.HandleAsync(await cancelled.LeaseAsync());
            cancelled.Logs.At(LogLevel.Warning).Where(FromHandler)
                .ShouldBe(["Dream Omni of W (bob, alice) was cancelled before it ran."]);
        }
    }
}

/// <summary>
/// A worker host (<see cref="WorkerFixture"/>) that runs dreams: the dreamer registered, a scripted chat client behind a hook,
/// an offline embedding generator, and workspace W where bob dreams about alice (both observe others in session S).
/// </summary>
internal sealed class DreamHost : IAsyncDisposable
{
    public const string W = WorkerFixture.WorkspaceId;
    public const string S = WorkerFixture.SessionId;
    public const string Observer = "bob";
    public const string Observed = "alice";

    private static readonly Dictionary<WorkTaskType, WorkBatchPolicy> DreamPolicy = new() { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate };

    /// <param name="omni">Replaces the omni run when set.</param>
    /// <param name="cardRefresh">Registers a card refresh run when set.</param>
    /// <param name="services">Changes the registrations last, after the dreamer and the runs above.</param>
    /// <param name="nachos">Changes the deployment options, whose configuration is every workspace's default.</param>
    public DreamHost(
        IDreamRun? omni = null,
        IDreamRun? cardRefresh = null,
        Action<DreamOptions>? dream = null,
        int maxAttempts = 3,
        Action<IServiceCollection>? services = null,
        Action<NachosOptions>? nachos = null)
    {
        Model = new HookedChat(Chat);
        Fixture = new WorkerFixture(handlerType: null, configureNachos: options =>
        {
            options.Deriver.MaxAttempts = maxAttempts;
            nachos?.Invoke(options);
        }, configure: builder =>
        {
            builder.UseChatClient((_, _) => Model);
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new FlakyEmbeddingGenerator());
            builder.AddDreamer();
            builder.Services.Configure<DreamOptions>(options =>
            {
                options.MinNewExplicit = 1;
                options.IdleMinutes = 60;
                options.MinIntervalHours = 8;
                dream?.Invoke(options);
            });
            if (omni is not null)
            {
                builder.Services.AddKeyedSingleton<IDreamRun>(DreamType.Omni, omni);
            }

            if (cardRefresh is not null)
            {
                builder.Services.AddKeyedSingleton<IDreamRun>(DreamType.CardRefresh, cardRefresh);
            }

            services?.Invoke(builder.Services);
        });
    }

    public WorkerFixture Fixture { get; }

    public ScriptedChatClient Chat { get; } = new();

    /// <summary>What the dream agents call: <see cref="Chat"/>, behind hooks that run around each call.</summary>
    public HookedChat Model { get; }

    public ObservedStore Store => Fixture.Store;

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock => Fixture.Clock;

    public RecordingLogs Logs => Fixture.Logs;

    public IServiceProvider Services => Fixture.Services;

    private static CancellationToken Ct => CancellationToken.None;

    public static DreamRequest Omni(DreamTrigger trigger = DreamTrigger.Manual, string? session = null) =>
        new(W, DreamType.Omni, Observer, Observed, false, session, trigger);

    public static DreamRequest Refresh(DreamTrigger trigger, bool rebuild = false) =>
        new(W, DreamType.CardRefresh, Observer, Observed, rebuild, null, trigger);

    public Task SeedAsync() => Fixture.SeedAsync();

    /// <summary>Stores an explicit conclusion of bob about alice as the Deriver does, so it counts towards the dream gates.</summary>
    public async Task<ConclusionRecord> DeriveAsync(string content)
    {
        await Fixture.SayAsync(content);
        var policy = new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = WorkBatchPolicy.Immediate };
        var lease = (await Store.WorkQueue.TryAcquireAsync("deriver", policy, WorkerFixture.Lease, Ct)).ShouldNotBeNull();
        await Store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(W,
            [new NewConclusion(Observer, Observed, S, ConclusionLevel.Explicit, content, null, [], null)], [], []), Ct);
        return (await ConclusionsAsync()).Last(c => c.Content == content);
    }

    /// <summary>Every live conclusion of bob about alice, oldest first.</summary>
    public async Task<IReadOnlyList<ConclusionRecord>> ConclusionsAsync() =>
        [.. (await Store.Conclusions.ListAsync(W, null, ConclusionOrder.CreatedAt, new PageRequest(Size: 100), Ct)).Items
            .Where(c => c.ObserverName == Observer && c.ObservedName == Observed)];

    public Task<DreamScheduleResult> ScheduleAsync(DreamRequest request) =>
        Store.Dreams.ScheduleAsync(request, Clock.GetUtcNow(), Ct);

    /// <summary>Sets <c>{section}.enabled = false</c> on workspace W.</summary>
    public Task DisableAsync(string section) =>
        Store.Workspaces.UpdateAsync(W, null, new JsonObject { [section] = new JsonObject { ["enabled"] = false } }, Ct);

    /// <summary>Starts deleting workspace W, which first needs its session deleted.</summary>
    public async Task BeginDeletingWorkspaceAsync()
    {
        await Store.Deletion.BeginDeleteSessionAsync(W, S, Ct);
        await Store.Deletion.BeginDeleteWorkspaceAsync(W, Ct);
    }

    public async Task<WorkLease> LeaseAsync(string owner = "worker") =>
        (await Store.WorkQueue.TryAcquireAsync(owner, DreamPolicy, WorkerFixture.Lease, Ct)).ShouldNotBeNull();

    /// <summary>Lets the current lease expire and leases the item as another worker.</summary>
    public async Task<WorkLease> StealAsync()
    {
        Clock.Advance(WorkerFixture.Lease + TimeSpan.FromSeconds(1));
        return (await Fixture.Inner.WorkQueue.TryAcquireAsync("competitor", DreamPolicy, WorkerFixture.Lease, Ct)).ShouldNotBeNull();
    }

    /// <summary>Runs the registered dream handler on <paramref name="lease"/>, in a scope of its own, as a worker would.</summary>
    public Task HandleAsync(WorkLease lease) => HandleAsync(lease, Ct);

    /// <inheritdoc cref="HandleAsync(WorkLease)"/>
    public async Task HandleAsync(WorkLease lease, CancellationToken cancellationToken)
    {
        var scope = Services.CreateAsyncScope();
        await using (scope)
        {
            await Handler(scope.ServiceProvider).HandleAsync(lease, cancellationToken);
        }
    }

    /// <summary>Runs a dream handler whose own store calls are recorded, and returns them in order.</summary>
    public async Task<IReadOnlyList<string>> HandleRecordedAsync(WorkLease lease)
    {
        var calls = new ConcurrentQueue<string>();
        var scope = Services.CreateAsyncScope();
        await using (scope)
        {
            var recorded = RecordingStoreProxy.Create<IMemoryStore>(Store, calls);
            var handler = ActivatorUtilities.CreateInstance<DreamHandler>(scope.ServiceProvider, recorded);
            await handler.HandleAsync(lease, Ct);
        }

        return [.. calls];
    }

    /// <summary>The newest stored item of the pair's <paramref name="type"/> unit.</summary>
    public DreamItemSnapshot Item(DreamType type = DreamType.Omni)
    {
        var key = WorkUnitKeys.Dream(type, W, Observer, Observed);
        var row = Fixture.Inner.ReadDreamItems().Last(r => r.WorkUnitKey == key);
        var state = row.Status switch
        {
            2 => DreamItemState.Succeeded,
            3 => DreamItemState.DeadLettered,
            _ => DreamItemState.Open,
        };
        return DreamItemSnapshot.Parse(row.WorkUnitKey, JsonNode.Parse(row.Payload)!.AsObject(), state, row.Error, row.AvailableAt, row.SessionName);
    }

    public async Task<CollectionRecord> CollectionAsync() =>
        (await Store.Conclusions.GetCollectionAsync(W, Observer, Observed, Ct)).ShouldNotBeNull();

    public Task<PeerCardRecord?> CardAsync() => Store.PeerCards.GetAsync(W, Observer, Observed, Ct);

    /// <summary>The agent of every model call so far, in order.</summary>
    public IReadOnlyList<string> Agents() =>
        [.. Chat.Requests.Select(request => (string)request.Options!.AdditionalProperties![AgentCallTags.AgentTag]!)];

    public static DreamHandler Handler(IServiceProvider services) =>
        services.GetServices<IWorkHandler>().OfType<DreamHandler>().ShouldHaveSingleItem();

    public ValueTask DisposeAsync() => Fixture.DisposeAsync();
}

/// <summary>A keyed dream run that records its calls and returns the queued outcomes (then <see cref="DreamOutcome.Succeeded"/>).</summary>
internal sealed class FakeRun : IDreamRun
{
    private readonly ConcurrentQueue<DreamRunContext> _calls = new();

    public ConcurrentQueue<DreamOutcome> Outcomes { get; } = new();

    /// <summary>Runs, with the handler's token, after the call is recorded and before an outcome is returned.</summary>
    public Action<CancellationToken>? OnRun { get; set; }

    public IReadOnlyList<DreamRunContext> Calls => [.. _calls];

    public Task<DreamOutcome> RunAsync(DreamRunContext context, CancellationToken ct)
    {
        _calls.Enqueue(context);
        OnRun?.Invoke(ct);
        return Task.FromResult(Outcomes.TryDequeue(out var outcome) ? outcome : DreamOutcome.Succeeded);
    }
}

/// <summary>A chat client that runs hooks before and after each call of the one it wraps; calls are numbered from 1.</summary>
internal sealed class HookedChat(IChatClient inner) : DelegatingChatClient(inner)
{
    private int _calls;

    public Func<int, Task>? BeforeCall { get; set; }

    public Func<int, ChatResponse, ChatResponse>? AfterCall { get; set; }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _calls);
        if (BeforeCall is { } before)
        {
            await before(call);
        }

        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        return AfterCall is { } after ? after(call, response) : response;
    }
}

/// <summary>
/// The <c>Nachos.Dream</c> spans and outcome counts recorded in the execution context that started the probe, so tests
/// running in parallel never see each other's.
/// </summary>
internal sealed class TelemetryProbe : IDisposable
{
    private static readonly AsyncLocal<TelemetryProbe?> Current = new();

    private readonly ActivityListener _activities;
    private readonly MeterListener _meters = new();
    private readonly List<Activity> _spans = [];
    private readonly List<(string Type, string Outcome)> _outcomes = [];

    private TelemetryProbe()
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DreamTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (ReferenceEquals(Current.Value, this))
                {
                    lock (_spans)
                    {
                        _spans.Add(activity);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(_activities);
        _meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == DreamTelemetry.SourceName && instrument.Name == DreamTelemetry.OutcomeCounterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _meters.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (!ReferenceEquals(Current.Value, this))
            {
                return;
            }

            var copied = tags.ToArray();
            string Tag(string key) => copied.Where(tag => tag.Key == key).Select(tag => (string)tag.Value!).Single();
            lock (_outcomes)
            {
                for (var i = 0; i < value; i++)
                {
                    _outcomes.Add((Tag("type"), Tag("outcome")));
                }
            }
        });
        _meters.Start();
    }

    /// <summary>The recorded <c>nachos.dream</c> spans, in the order they ended.</summary>
    public IReadOnlyList<Activity> Spans => [.. Ended.Where(span => span.Recorded)];

    /// <summary>Every <c>nachos.dream</c> span that ended, recorded or not, in the order they ended.</summary>
    public IReadOnlyList<Activity> Ended
    {
        get
        {
            lock (_spans)
            {
                return [.. _spans];
            }
        }
    }

    /// <summary>Every <c>nachos.dream.outcome</c> count, one entry per unit counted, in order.</summary>
    public IReadOnlyList<(string Type, string Outcome)> Outcomes
    {
        get
        {
            lock (_outcomes)
            {
                return [.. _outcomes];
            }
        }
    }

    /// <summary>Starts recording what the calling test, and the work it starts from now on, emits.</summary>
    public static TelemetryProbe Start()
    {
        var probe = new TelemetryProbe();
        Current.Value = probe;
        return probe;
    }

    public void Dispose()
    {
        _activities.Dispose();
        _meters.Dispose();
    }
}

/// <summary>A dream store whose items read as a scope observer's, as one queued for a scope would.</summary>
/// <remarks>Public and unsealed because <see cref="DispatchProxy"/> generates a subclass of it.</remarks>
public class ScopeObserverDreams : DispatchProxy
{
    private IDreamStore _inner = null!;

    internal static IDreamStore Over(IDreamStore inner)
    {
        var proxy = Create<IDreamStore, ScopeObserverDreams>();
        ((ScopeObserverDreams)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var result = targetMethod.Invoke(_inner, args);
        return result is Task<DreamBegin> begin ? RenameAsync(begin) : result;
    }

    private static async Task<DreamBegin> RenameAsync(Task<DreamBegin> begin)
    {
        var begun = await begin;
        return begun with { Request = begun.Request with { ObserverName = ScopeRecord.ObserverName("team") } };
    }
}

/// <summary>Records each method called on a store, through any of its sub-stores, as <c>{interface}.{method}</c>.</summary>
/// <remarks>Public and unsealed because <see cref="DispatchProxy"/> generates a subclass of it.</remarks>
public class RecordingStoreProxy : DispatchProxy
{
    private object _target = null!;
    private ConcurrentQueue<string> _calls = null!;

    internal static T Create<T>(T target, ConcurrentQueue<string> calls)
        where T : class => (T)(object)Wrap(typeof(T), target, calls);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var subStore = targetMethod.IsSpecialName && targetMethod.Name.StartsWith("get_", StringComparison.Ordinal)
            && targetMethod.ReturnType.IsInterface;
        if (!subStore)
        {
            _calls.Enqueue($"{targetMethod.DeclaringType!.Name}.{targetMethod.Name}");
        }

        object? result;
        try
        {
            result = targetMethod.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        return subStore && result is not null ? Wrap(targetMethod.ReturnType, result, _calls) : result;
    }

    private static RecordingStoreProxy Wrap(Type contract, object target, ConcurrentQueue<string> calls)
    {
        var proxy = (RecordingStoreProxy)Create(contract, typeof(RecordingStoreProxy));
        proxy._target = target;
        proxy._calls = calls;
        return proxy;
    }
}
