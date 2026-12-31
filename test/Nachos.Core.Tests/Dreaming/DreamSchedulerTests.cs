using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Dreaming;
using Nachos.Core.Tests.Worker;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// The scheduler over a scripted <see cref="IDreamStore"/>. Its clock records the wait of every timer it creates, which is how
/// a test sees that a scan has finished (the scheduler then waits for the next one) and how long it waits.
/// </summary>
public sealed class DreamSchedulerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Scan = TimeSpan.FromSeconds(60);
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task DueCandidateIsScheduledOnce()
    {
        await using var harness = await Harness.StartAsync(dreams => dreams.Pages = OnePage(Candidate("alice")));

        await harness.ScansFinishedAsync(1);
        await Task.Delay(50);

        harness.Dreams.Schedules.ShouldHaveSingleItem()
            .ShouldBe((new DreamRequest("ws", DreamType.Omni, "alice", "bob", false, null, DreamTrigger.Idle), Start));
        harness.Dreams.Lists.Count.ShouldBe(1, "no scan without a poke or the scan interval");
    }

    [Fact]
    public async Task PendingDerivationBlocksDue()
    {
        await using var harness = await Harness.StartAsync(dreams =>
            dreams.Pages = OnePage(Candidate("alice") with { HasPendingDerivation = true }, Candidate("carol")));

        await harness.ScansFinishedAsync(1);

        harness.Dreams.Schedules.Select(s => s.Request.ObserverName).ShouldBe(["carol"]);
    }

    [Fact]
    public async Task DisabledWorkspaceIsSkipped()
    {
        await using var harness = await Harness.StartAsync(
            dreams => dreams.Pages = OnePage(Candidate("alice", "no-dream"), Candidate("alice", "no-reasoning"), Candidate("alice", "on")),
            async store =>
            {
                await store.Workspaces.GetOrCreateAsync("no-dream", null, Disabled("dream"), Ct);
                await store.Workspaces.GetOrCreateAsync("no-reasoning", null, Disabled("reasoning"), Ct);
                await store.Workspaces.GetOrCreateAsync("on", null, null, Ct);
            });

        await harness.ScansFinishedAsync(1);

        harness.Dreams.Schedules.Select(s => s.Request.WorkspaceName).ShouldBe(["on"]);
    }

    [Fact]
    public async Task AllPagesAreScanned()
    {
        await using var harness = await Harness.StartAsync(
            dreams => dreams.Pages = (after, _) => Task.FromResult(after switch
            {
                0 => new DreamCandidatePage([Candidate("a"), Candidate("b")], 7),
                7 => new DreamCandidatePage([Candidate("c"), Candidate("d")], 19),
                19 => new DreamCandidatePage([Candidate("e")], null),
                _ => throw new InvalidOperationException($"Unexpected cursor {after}."),
            }),
            configure: options => options.CandidateBatchSize = 2);

        await harness.ScansFinishedAsync(1);

        harness.Dreams.Lists.ShouldBe([(50, 0L, 2), (50, 7L, 2), (50, 19L, 2)]);
        harness.Dreams.Schedules.Select(s => s.Request.ObserverName).ShouldBe(["a", "b", "c", "d", "e"]);
    }

    [Fact]
    public async Task PokeTriggersAnExtraScan()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedDreamStore? store = null;
        await using var harness = await Harness.StartAsync(dreams =>
        {
            store = dreams;
            dreams.Pages = async (_, _) =>
            {
                if (store!.Lists.Count == 3)
                {
                    await release.Task;
                }

                return new DreamCandidatePage([], null);
            };
        });
        await harness.ScansFinishedAsync(1);

        harness.Scheduler.Poke();
        await harness.ScansFinishedAsync(2);
        harness.Dreams.Lists.Count.ShouldBe(2, "a poke starts a scan without waiting for the interval");

        harness.Scheduler.Poke();
        await EventuallyAsync(() => harness.Dreams.Lists.Count == 3, "the third scan should start");
        harness.Scheduler.Poke();
        harness.Scheduler.Poke();
        harness.Scheduler.Poke();
        release.SetResult();
        await harness.ScansFinishedAsync(4);
        await Task.Delay(100);

        harness.Dreams.Lists.Count.ShouldBe(4, "pokes during a scan coalesce into one more scan");
        harness.Clock.Waits.Count.ShouldBe(4);
        harness.Clock.GetUtcNow().ShouldBe(Start);
    }

    [Fact]
    public async Task OneBadCandidateDoesNotStopTheScan()
    {
        await using var harness = await Harness.StartAsync(dreams =>
        {
            dreams.Pages = OnePage(Candidate("a"), Candidate("b"), Candidate("c"));
            dreams.OnSchedule = request => request.ObserverName == "b"
                ? throw new InvalidOperationException("boom")
                : DreamScheduleResult.Scheduled;
        });

        await harness.ScansFinishedAsync(1);

        harness.Dreams.Schedules.Select(s => s.Request.ObserverName).ShouldBe(["a", "b", "c"]);
        harness.Logs.At(LogLevel.Warning).ShouldHaveSingleItem().ShouldContain("(b, bob)");
        harness.Logs.At(LogLevel.Error).ShouldBeEmpty();
        harness.Clock.Waits[0].ShouldBe(Scan, "a candidate's failure is not a failed tick");
    }

    [Fact]
    public async Task TickFailureIsLoggedAndBackedOff()
    {
        await using var harness = await Harness.StartAsync(dreams =>
            dreams.Pages = (_, _) => throw new InvalidOperationException("store down"));

        await harness.RunTicksAsync(5);

        harness.Clock.Waits.Take(5).ShouldBe([Scan, Scan * 2, Scan * 4, Scan * 8, Scan * 8]);
        var errors = harness.Logs.At(LogLevel.Error);
        errors.Count.ShouldBeGreaterThanOrEqualTo(5);
        errors.ShouldAllBe(message => message.StartsWith("Dream scan failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TickFailureWaitsAreNeverBelowScanInterval()
    {
        await using var harness = await Harness.StartAsync(dreams =>
            dreams.Pages = (_, _) => throw new InvalidOperationException("store down"));

        for (var tick = 1; tick <= 8; tick++)
        {
            await harness.ScansFinishedAsync(tick);
            // A poke must not cut a failure wait short.
            harness.Scheduler.Poke();
            await Task.Delay(20);
            harness.Dreams.Lists.Count.ShouldBe(tick);
            harness.Clock.Advance(harness.Clock.Waits[tick - 1]);
        }

        var waits = harness.Clock.Waits.Take(8).ToList();
        waits[0].ShouldBe(Scan);
        waits.ShouldAllBe(wait => wait >= Scan && wait <= Scan * DreamDefaults.MaxTickBackoffFactor);
    }

    [Fact]
    public async Task BackoffResetsAfterSuccess()
    {
        ScriptedDreamStore? store = null;
        await using var harness = await Harness.StartAsync(dreams =>
        {
            store = dreams;
            dreams.Pages = (_, _) => store!.Lists.Count is 1 or 2 or 3 or 6
                ? throw new InvalidOperationException("store down")
                : Task.FromResult(new DreamCandidatePage([], null));
        });

        await harness.RunTicksAsync(7);

        harness.Clock.Waits.Take(7).ShouldBe([Scan, Scan * 2, Scan * 4, Scan, Scan, Scan, Scan]);
        harness.Logs.At(LogLevel.Error).Count.ShouldBe(4);
    }

    [Fact]
    public async Task CancellationStopsCleanly()
    {
        ScriptedDreamStore? store = null;
        await using var harness = await Harness.StartAsync(dreams =>
        {
            store = dreams;
            dreams.Pages = async (_, ct) =>
            {
                if (store!.Lists.Count == 2)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }

                return new DreamCandidatePage([], null);
            };
        });
        await harness.ScansFinishedAsync(1);
        harness.Clock.Advance(Scan);
        await EventuallyAsync(() => harness.Dreams.Lists.Count == 2, "the second scan should start");

        await harness.Scheduler.StopAsync(Ct);

        var execution = harness.Scheduler.ExecuteTask.ShouldNotBeNull();
        execution.IsCompletedSuccessfully.ShouldBeTrue();
        harness.Logs.At(LogLevel.Error).ShouldBeEmpty();
        harness.Logs.At(LogLevel.Warning).ShouldBeEmpty();
    }

    /// <summary>
    /// (guard) The gates belong to the scheduler, not the store: a manual request through the store is scheduled even for a
    /// pair that is not due, while the running scheduler schedules nothing for it.
    /// </summary>
    [Fact]
    public async Task ManualDreamBypassesGates()
    {
        await using var harness = await Harness.StartAsync(
            dreams =>
            {
                dreams.Pages = OnePage(Candidate("alice") with { NewExplicitCount = 1, LastActivityAt = Start, LastDreamAt = Start });
                dreams.ForwardSchedules = true;
            },
            async store => await store.Sessions.GetOrCreateAsync(
                "ws", "s", null, null,
                new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveOthers: true), ["bob"] = new() },
                Ct));
        await harness.ScansFinishedAsync(1);
        harness.Dreams.Schedules.ShouldBeEmpty();

        var manual = new DreamRequest("ws", DreamType.Omni, "alice", "bob", false, null, DreamTrigger.Manual);
        await using (var scope = harness.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IMemoryStore>().Dreams.ScheduleAsync(manual, Start, Ct))
                .ShouldBe(DreamScheduleResult.Scheduled);
        }

        harness.Dreams.Schedules.ShouldHaveSingleItem().ShouldBe((manual, Start));
        var lease = (await harness.Inner.WorkQueue.TryAcquireAsync(
            "worker", new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate }, TimeSpan.FromMinutes(5), Ct))
            .ShouldNotBeNull();
        lease.WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.Omni, "ws", "alice", "bob"));
    }

    /// <summary>A wait the test clock reports already has its timer, so advancing the clock by it fires the timer.</summary>
    [Fact]
    public async Task RecordedWaitHasItsTimerRegistered()
    {
        var clock = new RecordingClock(Start);
        var fired = 0;
        var creating = Task.Run(() =>
            clock.CreateTimer(_ => Interlocked.Exchange(ref fired, 1), null, Scan, Timeout.InfiniteTimeSpan));

        await EventuallyAsync(() => clock.Waits.Count == 1, "the timer's wait should be recorded");
        clock.Advance(Scan);
        using var timer = await creating;

        Volatile.Read(ref fired).ShouldBe(1, "advancing by the recorded wait should fire its timer");
    }

    /// <summary>A scheduler built without <c>AddDreamer</c> still refuses a scan interval its longest failure wait cannot use.</summary>
    [Fact]
    public void ConstructionRejectsAScanIntervalBeyondTheTimer()
    {
        var failure = Should.Throw<ArgumentOutOfRangeException>(() => Construct(536_871));

        failure.ParamName.ShouldBe(nameof(DreamOptions.ScanIntervalSeconds));
        Should.Throw<ArgumentOutOfRangeException>(() => Construct(int.MaxValue))
            .ParamName.ShouldBe(nameof(DreamOptions.ScanIntervalSeconds));
    }

    [Fact]
    public void ConstructionAcceptsTheLargestScanInterval()
    {
        using var scheduler = Construct(536_870);
    }

    /// <summary>At the largest scan interval the scheduler reaches its longest failure wait and keeps running.</summary>
    [Fact]
    public async Task LongestFailureWaitAtTheLargestScanIntervalFitsTheTimer()
    {
        var scan = TimeSpan.FromSeconds(536_870);
        await using var harness = await Harness.StartAsync(
            dreams => dreams.Pages = (_, _) => throw new InvalidOperationException("store down"),
            configure: options => options.ScanIntervalSeconds = (int)scan.TotalSeconds);

        await harness.RunTicksAsync(5);

        harness.Clock.Waits.Take(5).ShouldBe([scan, scan * 2, scan * 4, scan * 8, scan * 8]);
        harness.Scheduler.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
    }

    private static DreamScheduler Construct(int scanIntervalSeconds) =>
        new(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            Options.Create(new DreamOptions { ScanIntervalSeconds = scanIntervalSeconds }),
            NullLogger<DreamScheduler>.Instance);

    /// <summary>A candidate of (<paramref name="observer"/>, bob) that every gate lets through at <see cref="Start"/>.</summary>
    private static DreamCandidate Candidate(string observer, string workspace = "ws") =>
        new(workspace, observer, "bob", 60, Start - TimeSpan.FromHours(2), null, null, false);

    private static Func<long, CancellationToken, Task<DreamCandidatePage>> OnePage(params DreamCandidate[] candidates) =>
        (_, _) => Task.FromResult(new DreamCandidatePage(candidates, null));

    private static JsonObject Disabled(string section) => new() { [section] = new JsonObject { ["enabled"] = false } };

    private static async Task EventuallyAsync(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), what);
            await Task.Delay(5);
        }
    }

    /// <summary>A started scheduler over the scripted store and a real in-memory store for everything else.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        private Harness(Action<DreamOptions>? configure)
        {
            Inner = new InMemoryMemoryStore(Clock);
            Dreams = new ScriptedDreamStore(Inner.Dreams);
            var services = new ServiceCollection();
            services.AddSingleton(Logs);
            services.AddSingleton(typeof(ILogger<>), typeof(RecordingLogger<>));
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddNachos(builder => builder.UseInMemory());
            services.Replace(ServiceDescriptor.Singleton<IMemoryStore>(new DreamingStore(Inner, Dreams)));
            services.Configure<DreamOptions>(options =>
            {
                options.MinNewExplicit = 50;
                options.IdleMinutes = 60;
                options.MinIntervalHours = 8;
                options.ScanIntervalSeconds = (int)Scan.TotalSeconds;
                options.CandidateBatchSize = 200;
                configure?.Invoke(options);
            });
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            Scheduler = ActivatorUtilities.CreateInstance<DreamScheduler>(_provider);
        }

        public RecordingClock Clock { get; } = new(Start);

        public RecordingLogs Logs { get; } = new();

        public InMemoryMemoryStore Inner { get; }

        public ScriptedDreamStore Dreams { get; }

        public DreamScheduler Scheduler { get; }

        public IServiceProvider Services => _provider;

        public static async Task<Harness> StartAsync(
            Action<ScriptedDreamStore> script, Func<IMemoryStore, Task>? seed = null, Action<DreamOptions>? configure = null)
        {
            var harness = new Harness(configure);
            await harness.Inner.Workspaces.GetOrCreateAsync("ws", null, null, Ct);
            if (seed is not null)
            {
                await seed(harness.Inner);
            }

            script(harness.Dreams);
            await harness.Scheduler.StartAsync(Ct);
            return harness;
        }

        /// <summary>Waits until <paramref name="scans"/> scans have finished: the scheduler then waits for the next.</summary>
        public Task ScansFinishedAsync(int scans) =>
            EventuallyAsync(() => Clock.Waits.Count >= scans, $"the scheduler should finish {scans} scan(s)");

        /// <summary>Lets <paramref name="ticks"/> scans run, each after the full wait the scheduler chose.</summary>
        public async Task RunTicksAsync(int ticks)
        {
            for (var tick = 1; tick <= ticks; tick++)
            {
                await ScansFinishedAsync(tick);
                Clock.Advance(Clock.Waits[tick - 1]);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Scheduler.StopAsync(Ct);
            Scheduler.Dispose();
            await _provider.DisposeAsync();
        }
    }

    /// <summary>A fake clock that records the due time of every timer created from it.</summary>
    private sealed class RecordingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly ConcurrentQueue<TimeSpan> _waits = new();

        public IReadOnlyList<TimeSpan> Waits => [.. _waits];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Registered before it is published: a test that sees the wait and advances the clock must fire this timer.
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _waits.Enqueue(dueTime);
            return timer;
        }
    }

    /// <summary>Candidates and schedule results from the test; begin, commit and cancel go to the real store.</summary>
    private sealed class ScriptedDreamStore(IDreamStore real) : IDreamStore
    {
        private readonly ConcurrentQueue<(int MinNewExplicit, long After, int Limit)> _lists = new();
        private readonly ConcurrentQueue<(DreamRequest Request, DateTimeOffset AvailableAt)> _schedules = new();

        public IReadOnlyList<(int MinNewExplicit, long After, int Limit)> Lists => [.. _lists];

        public IReadOnlyList<(DreamRequest Request, DateTimeOffset AvailableAt)> Schedules => [.. _schedules];

        public Func<long, CancellationToken, Task<DreamCandidatePage>> Pages { get; set; } =
            (_, _) => Task.FromResult(new DreamCandidatePage([], null));

        public Func<DreamRequest, DreamScheduleResult> OnSchedule { get; set; } = _ => DreamScheduleResult.Scheduled;

        /// <summary>Schedules through the real store instead of <see cref="OnSchedule"/>.</summary>
        public bool ForwardSchedules { get; set; }

        public Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct)
        {
            _lists.Enqueue((minNewExplicit, after, limit));
            return Pages(after, ct);
        }

        public Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct)
        {
            _schedules.Enqueue((request, availableAt));
            return ForwardSchedules ? real.ScheduleAsync(request, availableAt, ct) : Task.FromResult(OnSchedule(request));
        }

        public Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct) =>
            real.BeginAsync(lease, thresholds, ct);

        public Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct) =>
            real.CommitAsync(lease, request, commit, ct);

        public Task<DreamCancelResult> CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct) =>
            real.CancelAsync(lease, reason, ct);

        public Task<Page<DreamRunRecord>> ListRunsAsync(
            string workspaceName, string observerName, string observedName, PageRequest page, CancellationToken ct) =>
            real.ListRunsAsync(workspaceName, observerName, observedName, page, ct);

        public Task<DreamRunDetail?> GetRunAsync(string workspaceName, string runId, CancellationToken ct) =>
            real.GetRunAsync(workspaceName, runId, ct);

        public Task<IReadOnlyList<long>> ListDeadLetteredDeletionRefreshesAsync(int limit, CancellationToken ct) =>
            real.ListDeadLetteredDeletionRefreshesAsync(limit, ct);

        public Task<DreamCardClearing?> SettleDeadLetteredDeletionRefreshAsync(long workItemId, CancellationToken ct) =>
            real.SettleDeadLetteredDeletionRefreshAsync(workItemId, ct);

        public Task<int> PruneRunsAsync(TimeSpan retention, CancellationToken ct) =>
            real.PruneRunsAsync(retention, ct);
    }

    /// <summary>The in-memory store with its dream store replaced.</summary>
    internal sealed class DreamingStore(IMemoryStore inner, IDreamStore dreams) : IMemoryStore
    {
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
        public IDreamStore Dreams => dreams;

        public bool IsTransientFailure(Exception exception) => inner.IsTransientFailure(exception);

        public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);
    }
}
