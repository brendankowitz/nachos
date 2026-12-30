using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dreaming;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// The dream history through the services that use it: the dreams keep what they delete for
/// <see cref="ReconcilerOptions.DreamHistoryRetention"/>, the reconciler purges and prunes it, and a deletion's card refresh that
/// was cancelled or dead-lettered leaves no entry resting on the deleted fact.
/// </summary>
public sealed class DreamHistoryTests
{
    private const string Lost = "ATTRIBUTE: Likes Porto";
    private const string Kept = "IDENTITY: Alice";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(7)]
    public async Task ADreamKeepsWhatItDeletesForTheConfiguredRetention(int? days)
    {
        await using var host = new DreamHost(services: services =>
        {
            if (days is { } set)
            {
                services.Configure<ReconcilerOptions>(options => options.DreamHistoryRetention = TimeSpan.FromDays(set));
            }
        });
        await host.SeedAsync();
        var old = await host.DeriveAsync("alice lives in Porto");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var current = await host.DeriveAsync("alice moved to Lisbon");
        host.Chat
            .EnqueueToolCall(DreamToolNames.GetRecentConclusions, [])
            .EnqueueToolCall(DreamToolNames.DeleteConclusions, DreamArgs.Deletions(DreamArgs.Deletion(old.PublicId, current.PublicId)))
            .EnqueueToolCall(DreamToolNames.UpdatePeerCard, DreamArgs.CardCiting(current.PublicId, "ATTRIBUTE: Lives in Lisbon"))
            .EnqueueText("done")
            .EnqueueText("nothing to induce");
        await host.ScheduleAsync(DreamHost.Omni());

        await host.HandleAsync(await host.LeaseAsync());

        var row = host.Fixture.Inner.ReadStoredConclusions(DreamHost.W).Single(c => c.Id == old.PublicId);
        row.DeletedAt.ShouldNotBeNull();
        row.RestorableUntil.ShouldBe(days == 0 ? null : row.DeletedAt.Value + TimeSpan.FromDays(days ?? 30));
        var run = (await host.Store.Dreams.ListRunsAsync(DreamHost.W, DreamHost.Observer, DreamHost.Observed, new PageRequest(), Ct))
            .Items.ShouldHaveSingleItem();
        run.Card.AfterUpdatedAt.ShouldNotBeNull();
        (run.Card.After is null).ShouldBe(days == 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACardRefreshCancelledAsDisabledDropsLostEntriesAndSaysSo(bool dreaming)
    {
        await using var host = new DreamHost();
        await ArrangeLostEntryAsync(host);
        await host.Store.Workspaces.UpdateAsync(
            DreamHost.W,
            null,
            dreaming
                ? new JsonObject { ["peer_card"] = new JsonObject { ["create"] = false } }
                : new JsonObject { ["dream"] = new JsonObject { ["enabled"] = false } },
            Ct);

        await host.HandleAsync(await host.LeaseAsync());

        host.Chat.Requests.ShouldBeEmpty();
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe([Kept]);
        host.Logs.At(LogLevel.Error).ShouldHaveSingleItem().ShouldContain(DreamHost.Observer);
        ShouldLogNoMemoryText(host);

        // The fresh refresh is cancelled too, and finds nothing to drop: it does not repeat.
        host.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
        await host.HandleAsync(await host.LeaseAsync());
        host.Item(DreamType.CardRefresh).State.ShouldBe(DreamItemState.Succeeded);
        host.Logs.At(LogLevel.Error).Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheReconcilerCleansTheCardAfterADeadLetteredDeletionRefresh()
    {
        await using var host = new DreamHost();
        await ArrangeLostEntryAsync(host);
        var lease = await host.LeaseAsync();
        await host.Store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe([Lost, Kept]);

        await RunTicksAsync(host, host.Store);

        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe([Kept]);
        host.Item(DreamType.CardRefresh).State.ShouldBe(DreamItemState.Open, "one fresh refresh");
        host.Logs.At(LogLevel.Error).ShouldHaveSingleItem()
            .ShouldContain($"card refresh {lease.Items[0].Id} ", customMessage: "logged once, by id");
        ShouldLogNoMemoryText(host);
    }

    /// <summary>One item that cannot be settled stops neither the next one nor the rest of the tick.</summary>
    [Fact]
    public async Task AnItemThatCannotBeSettledIsLoggedAndTheRestGoesOn()
    {
        await using var host = new DreamHost();
        await ArrangeLostEntryAsync(host);
        var lease = await host.LeaseAsync();
        await host.Store.WorkQueue.FailAsync(lease, "llm down", TimeSpan.Zero, 1, Ct);
        var item = lease.Items[0].Id;
        host.Store.DreamsOverride = PoisonedDreams.Create(host.Fixture.Inner.Dreams, poisoned: item - 1_000, real: item);

        await RunTicksAsync(host, host.Store);

        (await host.CardAsync()).ShouldNotBeNull().Entries.ShouldBe([Kept]);
        host.Logs.At(LogLevel.Error).ShouldContain(m => m.Contains($"card refresh {item - 1_000} failed", StringComparison.Ordinal));
        host.Logs.At(LogLevel.Error).ShouldNotContain(m => m.Contains("tick failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheReconcilerPrunesTheHistoryOnceItsRetentionEnds()
    {
        await using var host = new DreamHost();
        await host.SeedAsync();
        var old = await host.DeriveAsync("alice lives in Porto");
        var current = await host.DeriveAsync("alice moved to Lisbon");
        await CommitAsync(host, new DreamCommit(
            [], [new DreamTombstone(old.PublicId, current.PublicId, "alice lives in Porto")], null, null, DreamPhase.Induction, [], Complete: true)
        {
            HistoryRetention = TimeSpan.FromDays(30),
        });
        host.Clock.Advance(TimeSpan.FromDays(29));

        await RunTicksAsync(host, host.Store);
        host.Fixture.Inner.ReadStoredConclusions(DreamHost.W).ShouldContain(c => c.Id == old.PublicId);
        (await RunCountAsync(host)).ShouldBe(1);
        host.Clock.Advance(TimeSpan.FromDays(1));
        await RunTicksAsync(host, host.Store);

        host.Fixture.Inner.ReadStoredConclusions(DreamHost.W).ShouldNotContain(c => c.Id == old.PublicId);
        (await RunCountAsync(host)).ShouldBe(0);
    }

    /// <summary>A card with an entry resting on a conclusion the user then deleted, and the refresh of that deletion due.</summary>
    private static async Task ArrangeLostEntryAsync(DreamHost host)
    {
        await host.SeedAsync();
        var gone = await host.DeriveAsync("alice likes Porto");
        var name = await host.DeriveAsync("alice is called Alice");
        await CommitAsync(host, new DreamCommit([], [], [Lost, Kept], null, DreamPhase.Induction, [], Complete: true)
        {
            CardSourceIds = [gone.PublicId, name.PublicId],
            CardEntrySources = new Dictionary<string, IReadOnlyList<string>> { [Lost] = [gone.PublicId], [Kept] = [name.PublicId] },
        });
        await host.Store.Conclusions.TombstoneAsync(DreamHost.W, gone.PublicId, Ct);
        host.Clock.Advance(DreamDefaults.DeletionRefreshDelay);
    }

    private static async Task CommitAsync(DreamHost host, DreamCommit commit)
    {
        await host.ScheduleAsync(DreamHost.Omni());
        var lease = await host.LeaseAsync();
        await host.Store.Dreams.BeginAsync(lease, new DreamOptions().ToThresholds(), Ct);
        await host.Store.Dreams.CommitAsync(lease, DreamHost.Omni(), commit, Ct);
    }

    private static async Task<int> RunCountAsync(DreamHost host) =>
        (await host.Store.Dreams.ListRunsAsync(DreamHost.W, DreamHost.Observer, DreamHost.Observed, new PageRequest(), Ct)).Items.Count;

    /// <summary>Runs a reconciler for at least one whole tick, then stops it.</summary>
    private static async Task RunTicksAsync(DreamHost host, ObservedStore store)
    {
        using var reconciler = new ReconcilerService(
            store,
            host.Clock,
            Options.Create(new ReconcilerOptions { Interval = Interval }),
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            host.Fixture.Metrics,
            new RecordingLogger<ReconcilerService>(host.Logs));
        var ticks = store.Ticks;
        await reconciler.StartAsync(Ct);
        await Pump.UntilAsync(host.Clock, () => store.Ticks > ticks, TimeSpan.Zero);
        await reconciler.StopAsync(Ct);
    }

    private static void ShouldLogNoMemoryText(DreamHost host) =>
        host.Logs.Entries.ShouldNotContain(e => e.Message.Contains("Porto", StringComparison.Ordinal));

    /// <summary>A dream store that lists one more dead letter first, which fails to settle.</summary>
    public class PoisonedDreams : DispatchProxy
    {
        private IDreamStore _inner = null!;
        private long _poisoned;
        private long _real;

        internal static IDreamStore Create(IDreamStore inner, long poisoned, long real)
        {
            var proxy = Create<IDreamStore, PoisonedDreams>();
            var self = (PoisonedDreams)(object)proxy;
            (self._inner, self._poisoned, self._real) = (inner, poisoned, real);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            nameof(IDreamStore.ListDeadLetteredDeletionRefreshesAsync) => Task.FromResult<IReadOnlyList<long>>([_poisoned, _real]),
            nameof(IDreamStore.SettleDeadLetteredDeletionRefreshAsync) when (long)args![0]! == _poisoned =>
                Task.FromException<DreamCardClearing?>(new InvalidOperationException("poisoned")),
            _ => targetMethod.Invoke(_inner, args),
        };
    }
}
