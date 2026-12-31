using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.ML.Tokenizers;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Worker;
using Shouldly;

namespace Nachos.Core.Tests.Worker;

public sealed class ReconcilerTests
{
    private const string Workspace = WorkerFixture.WorkspaceId;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task EmbedsPending()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings();
        var created = await InsertAsync(fixture.Store, "alice likes tea", "alice owns a cat");
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(2);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).ShouldBeEmpty();
        var match = (await QueryAsync(fixture.Store, "alice likes tea"))[0];
        match.Conclusion.PublicId.ShouldBe(created[0].PublicId);
        match.Distance.ShouldBe(0, 1e-6);
    }

    [Fact]
    public async Task EmbedsPendingChunks()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings();
        await AppendAsync(fixture.Store, [["first chunk", "second chunk"], ["third chunk"]]);
        (await fixture.Store.Embeddings.CountPendingAsync(PendingEmbeddingKind.MessageChunk, Ct)).ShouldBe(3);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).ShouldBeEmpty();
        generator.Calls.Single().ShouldBe(["first chunk", "second chunk", "third chunk"], ignoreOrder: true);
    }

    [Fact]
    public async Task BacklogGauges_SplitConclusionsFromMessageChunks()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        await InsertAsync(fixture.Store, "pending conclusion");
        await AppendAsync(fixture.Store, [["one", "two"]]);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        Gauge(fixture.Metrics, "nachos.conclusions.embedding_pending").ShouldBe([1]);
        Gauge(fixture.Metrics, "nachos.messages.embedding_pending").ShouldBe([2]);
    }

    [Fact]
    public async Task BackfillsChunksForUnchunkedMessages()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var chunker = SmallChunker();
        var longContent = string.Join(' ', Enumerable.Range(0, 120).Select(i => $"word{i}"));
        await AppendUnchunkedAsync(fixture.Store, "short message", longContent, "   ");
        (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).Count.ShouldBe(2);

        // No generator: the chunks stay pending, where they can be inspected.
        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null, chunker: chunker);
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).Count == 0, Interval);

        (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).ShouldBeEmpty();
        var pending = await fixture.Store.Embeddings.ListPendingAsync(100, Ct);
        var expected = chunker.Chunk(longContent);
        expected.Count.ShouldBeGreaterThan(1);
        pending.Where(p => p.Content == "short message").ShouldHaveSingleItem().ChunkIndex.ShouldBe(0);
        pending.Where(p => p.Content != "short message").OrderBy(p => p.ChunkIndex).Select(p => p.Content).ShouldBe(expected);
    }

    [Fact]
    public async Task FailingBackfill_DoesNotStopTheOtherSteps()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        await AppendUnchunkedAsync(fixture.Store, "one");
        fixture.Store.FailBackfill = true;

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null, chunker: SmallChunker());
        // A count is an idempotency purge, the step just before the backfill, so at two counts the first tick has run every
        // step, its backfill included.
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        Gauge(fixture.Metrics, "nachos.queue.eligible_units").ShouldNotBeEmpty();
        fixture.Logs.At(LogLevel.Error).ShouldContain(m => m.StartsWith("Chunking unchunked messages failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stopping_EndsTheBackfillBeforeItsNextMessageIsTokenized()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        await AppendUnchunkedAsync(fixture.Store, "one", "two");
        var tokenizer = new StoppingTokenizer();
        var chunker = new MessageChunker(new EmbeddingChunking(tokenizer, 512), 512);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null, chunker: chunker);
        tokenizer.StopWith(() => reconciler.DisposeAsync().AsTask());
        await Pump.UntilAsync(fixture.Clock, () => tokenizer.Stopped is { IsCompleted: true }, Interval);
        // A stop that failed, or a loop that ended faulted, fails the test.
        await tokenizer.Stopped!;

        tokenizer.Calls.ShouldBe(1);
        (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).Count.ShouldBe(2);
    }

    private sealed class StoppingTokenizer : Tokenizer
    {
        // The first tick can reach the tokenizer before the test has the reconciler to stop.
        private readonly TaskCompletionSource<Func<Task>> _stop = new();

        public void StopWith(Func<Task> stop) => _stop.SetResult(stop);

        public Task? Stopped { get; private set; }

        public int Calls { get; private set; }

        protected override EncodeResults<EncodedToken> EncodeToTokens(string? text, ReadOnlySpan<char> textSpan, EncodeSettings settings)
        {
            Calls++;
            Stopped ??= _stop.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult().Invoke();
            return new EncodeResults<EncodedToken> { Tokens = [], NormalizedText = null, CharsConsumed = 0 };
        }

        public override OperationStatus Decode(IEnumerable<int> ids, Span<char> destination, out int idsConsumed, out int charsWritten) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task BackfillIsBoundedPerTick_AndIdempotent()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        await AppendUnchunkedAsync(fixture.Store, "one", "two", "three");

        await using var reconciler = await StartAsync(
            fixture, fixture.Store, generator: null, options => options.BackfillBatch = 2, SmallChunker());
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).Count < 3, Interval / 10);
        (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).Count.ShouldBe(1);

        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 4, Interval);

        (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).ShouldBeEmpty();
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["one", "two", "three"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task RejectedConclusion_AloneInTheBacklog_IsMarkedFailedAfterTheAllowedTicks(HttpStatusCode status)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "poison" }, RejectedStatus = status };
        await InsertAsync(fixture.Store, "alice likes tea", "poison");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 3);
        // Tick 1 saves the tea, so the rejection counts. Later ticks hold the poison alone: the generator embeds the
        // probe, so those rejections count too.
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);

        generator.Calls.Take(2).ShouldBe([["alice likes tea", "poison"], ["alice likes tea"]]);
        generator.Calls.Count(call => call is ["poison"]).ShouldBe(3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task RejectedRowsAtTheHead_DoNotHoldBackTheRows_BehindThem(int batchSize)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        string[] bad = [.. Enumerable.Range(0, 64).Select(i => $"poison {i}")];
        var generator = new SelectiveEmbeddings();
        foreach (var content in bad)
        {
            generator.Rejected.Add(content);
        }

        await InsertAsync(fixture.Store, bad);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Store.Workspaces.GetOrCreateAsync("other", null, null, Ct);
        await fixture.Store.Peers.GetOrCreateAsync("other", "alice", null, null, Ct);
        await fixture.Store.Conclusions.InsertAsync(
            "other", [new NewConclusion("alice", "alice", null, ConclusionLevel.Explicit, "alice likes tea", null, [], null)], Ct);

        await using var reconciler = await StartAsync(
            fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = batchSize);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        generator.Calls.ShouldContain(call => call.SequenceEqual(new[] { "alice likes tea" }));
        (await fixture.Store.Embeddings.ListPendingAsync(100, Ct)).Count.ShouldBe(64);

        // The generator works, so the rejections count and the rows leave the backlog as failed.
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(100, Ct)).Count == 0, Interval);
    }

    /// <summary>The refused items fill the first batch, so the good one is only reached by reading past them in the same tick.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task AFullBatchOfRejectedItems_IsReadPastInTheSameTick(HttpStatusCode status)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "poison 0", "poison 1" }, RejectedStatus = status };
        await InsertAsync(fixture.Store, "poison 0", "poison 1");
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await InsertAsync(fixture.Store, "alice likes tea");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["poison 0", "poison 1"], ignoreOrder: true);
    }

    [Fact]
    public async Task EveryInputRejected_MarksNothingFailed()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        // As when a setting the model does not support (RequestDimensions) makes every request a 400.
        var generator = new SelectiveEmbeddings { IsDown = true, DownStatus = HttpStatusCode.BadRequest };
        await InsertAsync(fixture.Store, "a", "b", "c");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 1);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 3, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("wrong shape")]
    [InlineData("404")]
    [InlineData("403")]
    public async Task MisconfiguredGenerator_IsNotRetriedOneByOne_AndCountsNothing(string failure)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = failure switch
        {
            "wrong shape" => new SelectiveEmbeddings { ReturnsNothing = true },
            "404" => new SelectiveEmbeddings { IsDown = true, DownStatus = HttpStatusCode.NotFound },
            _ => new SelectiveEmbeddings { IsDown = true, DownStatus = HttpStatusCode.Forbidden },
        };
        await InsertAsync(fixture.Store, "a", "b", "c");

        await using var reconciler = await StartAsync(
            fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 1);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        generator.Calls.ShouldAllBe(call => call.Length == 3);
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task AllFail_AdvancesNoCounts()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { IsDown = true };
        await InsertAsync(fixture.Store, "alice likes tea", "alice owns a cat");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 6, Interval);

        // An outage: nothing succeeded in any tick, so nothing was marked failed and the backlog is intact.
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(2);
        generator.IsDown = false;
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);
        (await QueryAsync(fixture.Store, "alice owns a cat")).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ServiceThatStartsFailingEverything_AfterASuccess_CostsOneBatch()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        string[] failing = [.. Enumerable.Range(0, 80).Select(i => $"flaky {i}")];
        var generator = new SelectiveEmbeddings();
        foreach (var content in failing)
        {
            generator.Erroring.Add(content);
        }

        await InsertAsync(fixture.Store, "one", "two", "three", "four");
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await InsertAsync(fixture.Store, failing);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options =>
        {
            options.EmbeddingBatchSize = 4;
            options.EmbeddingMaxAttempts = 1;
        });
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        // The four that embedded and the one batch of four that failed have left the backlog.
        (await fixture.Store.Embeddings.ListPendingAsync(100, Ct)).Count.ShouldBe(76);
    }

    [Fact]
    public async Task ServerErrorFailure_CountsOnlyInTicksWhereAnotherEmbeddingSucceeded()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        // A 500, unlike a 503, can be provoked by one input, so the batch is retried one by one.
        var generator = new SelectiveEmbeddings { Erroring = { "flaky" } };
        await InsertAsync(fixture.Store, "alice likes tea", "flaky");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 2);
        // Tick 1 counts (tea succeeded); the ticks after, with flaky alone, do not.
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 6, Interval);
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Single().Content.ShouldBe("flaky");

        // With another conclusion embedded in the same tick, the second failure counts and marks it failed.
        await InsertAsync(fixture.Store, "alice owns a cat");
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);
        (await QueryAsync(fixture.Store, "flaky")).ShouldNotContain(m => m.Conclusion.Content == "flaky");
    }

    [Fact]
    public async Task AnItemThatIsEmbedded_StartsItsFailuresAgain()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Erroring = { "flaky" } };
        await InsertAsync(fixture.Store, "alice likes tea", "flaky");
        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);
        generator.Erroring.Clear();
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);

        // Both are pending again, and the item fails once more beside one that embeds, so the failure counts.
        generator.Erroring.Add("flaky");
        var space = new EmbeddingSpace("another", VectorSpace.Dimensions);
        await fixture.Store.Embeddings.ResetSpaceAsync(space, 100, Ct);
        var ticks = fixture.Store.Ticks;
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= ticks + 4, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Single().Content.ShouldBe("flaky");
    }

    [Fact]
    public async Task PurgesOldTombstonesOnly()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var created = await InsertAsync(fixture.Store, "old", "young", "live");
        await fixture.Store.Conclusions.TombstoneAsync(Workspace, created[0].PublicId, Ct);
        fixture.Clock.Advance(TimeSpan.FromHours(23));
        await fixture.Store.Conclusions.TombstoneAsync(Workspace, created[1].PublicId, Ct);
        fixture.Clock.Advance(TimeSpan.FromHours(2));

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, TimeSpan.Zero);

        // Only the young tombstone is left to purge; the live conclusion is untouched.
        (await fixture.Inner.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct)).ShouldBe(1);
        (await fixture.Store.Conclusions.GetAsync(Workspace, created[2].PublicId, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task PrunesOldCompletedWorkAndExpiredIdempotencyRecords()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        await fixture.Store.Messages.AppendAsync(
            Workspace,
            WorkerFixture.SessionId,
            [new NewMessage("alice", "one", 5, null, null)],
            new IdempotencyWrite("key", new string('a', 64), 201, _ => "{}", TimeSpan.FromMinutes(10)),
            [DeriveIntent.Derive],
            Ct);
        await fixture.Store.WorkQueue.CompleteAsync((await fixture.CompeteAsync()).ShouldNotBeNull(), Ct);
        fixture.Clock.Advance(TimeSpan.FromDays(7));

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, TimeSpan.Zero);

        (await fixture.QueueAsync()).Total.ShouldBe(0);
        (await fixture.Inner.Idempotency.PurgeExpiredAsync(Ct)).ShouldBe(0);
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutGenerator_LeavesPendingAndStillPurges()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var created = await InsertAsync(fixture.Store, "pending", "deleted");
        await fixture.Store.Conclusions.TombstoneAsync(Workspace, created[1].PublicId, Ct);

        await using var reconciler = await StartAsync(
            fixture, fixture.Store, generator: null, options => options.TombstoneRetention = TimeSpan.Zero);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, TimeSpan.Zero);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Single().SourceId.ShouldBe(created[0].PublicId);
        (await fixture.Inner.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task SingleReplicaUnderLease()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var first = new ObservedStore(fixture.Inner);
        var second = new ObservedStore(fixture.Inner);
        // A renewal is due every 10 minutes and the lease lasts 30, so a renewal would have to lag 20 minutes of pumped
        // clock (40 steps) for the lease to lapse: a slow continuation cannot hand the follower a tick.
        var leaseDuration = TimeSpan.FromMinutes(30);
        void Configure(ReconcilerOptions options) => options.LeaseDuration = leaseDuration;

        var leader = await StartAsync(fixture, first, generator: null, Configure);
        await Pump.UntilAsync(fixture.Clock, () => first.Ticks >= 1, TimeSpan.Zero);
        await using var follower = await StartAsync(fixture, second, generator: null, Configure);

        // Past several lease durations: the leader keeps renewing, so the follower never runs a tick.
        await Pump.UntilAsync(fixture.Clock, () => first.Renewals >= 4, Interval);
        second.Ticks.ShouldBe(0);

        // Stopping releases the lease, and the follower takes over at its next attempt.
        await leader.DisposeAsync();
        var ticks = first.Ticks;
        var stoppedAt = fixture.Clock.GetUtcNow();
        await Pump.UntilAsync(fixture.Clock, () => second.Ticks >= 1, Interval / 6);
        (fixture.Clock.GetUtcNow() - stoppedAt).ShouldBeLessThan(leaseDuration, "taken over before the lease could expire");
        first.Ticks.ShouldBe(ticks);
    }

    [Fact]
    public async Task BacklogGauges_ReportTheLastTick_AndClearWhenATickFails()
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("one");
        await InsertAsync(fixture.Store, "pending conclusion");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);
        Gauge(fixture.Metrics, "nachos.queue.eligible_units").ShouldBe([1]);
        Gauge(fixture.Metrics, "nachos.conclusions.embedding_pending").ShouldBe([1]);
        Gauge(fixture.Metrics, "nachos.queue.oldest_age").ShouldHaveSingleItem().ShouldBeGreaterThanOrEqualTo(0);

        fixture.Store.FailBacklog = true;
        await Pump.UntilAsync(fixture.Clock, () => Gauge(fixture.Metrics, "nachos.queue.eligible_units").Count == 0, Interval);
        Gauge(fixture.Metrics, "nachos.conclusions.embedding_pending").ShouldBeEmpty();
        Gauge(fixture.Metrics, "nachos.queue.oldest_age").ShouldBeEmpty();

        fixture.Store.FailBacklog = false;
        await Pump.UntilAsync(fixture.Clock, () => Gauge(fixture.Metrics, "nachos.queue.eligible_units").Count == 1, Interval);
    }

    /// <summary>The steps after the failed one run in the same tick, the failure is logged by its step, and the next tick is delayed.</summary>
    [Theory]
    [InlineData("tombstone purge")]
    [InlineData("dream run pruning")]
    public async Task AStepThatFails_DoesNotStopTheLaterOnes(string step)
    {
        await using var fixture = new WorkerFixture();
        await fixture.SeedAsync();
        await fixture.SayAsync("done");
        await fixture.Store.WorkQueue.CompleteAsync((await fixture.CompeteAsync()).ShouldNotBeNull(), Ct);
        fixture.Clock.Advance(TimeSpan.FromDays(8));
        await fixture.SayAsync("waiting");
        var failure = new InvalidOperationException("The rows are locked.");
        if (step == "tombstone purge")
        {
            fixture.Store.ConclusionsOverride = FailingCall<IConclusionStore>.Create(
                fixture.Inner.Conclusions, nameof(IConclusionStore.PurgeTombstonesAsync), failure);
        }
        else
        {
            fixture.Store.DreamsOverride = FailingCall<IDreamStore>.Create(
                fixture.Inner.Dreams, nameof(IDreamStore.PruneRunsAsync), failure);
        }

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, TimeSpan.Zero);

        (await fixture.QueueAsync()).Completed.ShouldBe(0, "the completed item was pruned");
        Gauge(fixture.Metrics, "nachos.queue.eligible_units").ShouldBe([1]);
        var logged = fixture.Logs.At(LogLevel.Error).ShouldHaveSingleItem();
        logged.ShouldContain($"failed in its {step} step");
        logged.ShouldNotContain(failure.Message);

        fixture.Clock.Advance(Interval);
        await Task.Delay(100);
        fixture.Store.Ticks.ShouldBe(1, "the next tick is delayed");
    }

    [Fact]
    public async Task DrainsTheBacklogInFullBatches()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings();
        await InsertAsync(fixture.Store, "a", "b", "c", "d", "e");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        generator.Calls.Select(call => call.Length).ShouldBe([2, 2, 1]);
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASaveThatDoesNotTake_EndsTheTicksEmbeddingInsteadOfRepeatingTheBatch()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings();
        await InsertAsync(fixture.Store, "a", "b", "c");
        fixture.Store.DropEmbeddingSaves = true;

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        // The second listing returned the same batch, so the step stopped rather than embed it again.
        generator.Calls.ShouldBe([["a", "b"]]);
    }

    [Fact]
    public async Task ASaveThatDoesNotTake_DoesNotCountARejectedRowTwiceInATick()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "poison" } };
        await InsertAsync(fixture.Store, "a", "poison");
        fixture.Store.DropEmbeddingSaves = true;

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options =>
        {
            options.EmbeddingBatchSize = 2;
            options.EmbeddingMaxAttempts = 2;
        });
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(2);
    }

    /// <summary>Every request a 400, or full batches of 500: nothing is worth reading past, so nothing further is sent.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GeneratorFailingEverything_IsNotSentTheNextBatch(HttpStatusCode status)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { IsDown = true, DownStatus = status };
        await InsertAsync(fixture.Store, "a", "b", "c");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = 1);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        generator.Calls.ShouldNotContain(call => call.SequenceEqual(new[] { "b" }));
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task ABatchThatEmbedsSomething_IsReadPast()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Erroring = { "flaky" } };
        await InsertAsync(fixture.Store, "tea", "flaky", "cat");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["flaky"]);
    }

    [Fact]
    public async Task TheProbe_IsSentOnceATick()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "p1", "p2" } };
        await InsertAsync(fixture.Store, "p1", "p2");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingBatchSize = 1);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        generator.Calls.Take(4).ShouldBe([["p1"], ["embedding health check"], ["p2"], ["p1"]]);
    }

    [Fact]
    public async Task WithNothingEmbedded_OnlyTheRejectionCounts_NotAServerErrorBesideIt()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "poison" }, Erroring = { "flaky" } };
        await InsertAsync(fixture.Store, "poison", "flaky");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 1);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["flaky"]);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public async Task AProbeVectorThatIsNotFinite_DoesNotShowThatTheGeneratorWorks(float component)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "poison" }, LastComponent = { [EmbeddingRequests.ProbeText] = component } };
        await InsertAsync(fixture.Store, "poison");

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options =>
        {
            options.EmbeddingMaxAttempts = 1;
            options.FailedEmbeddingTicksBeforeError = 1;
        });
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        generator.Calls.ShouldContain(call => call.SequenceEqual(new[] { EmbeddingRequests.ProbeText }));
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["poison"]);
        Escalations(fixture).ShouldNotBeEmpty();
    }

    public static TheoryData<PendingEmbeddingKind, int, string, float> VectorsThatAreNotFinite()
    {
        var cases = new TheoryData<PendingEmbeddingKind, int, string, float>();
        foreach (var kind in Enum.GetValues<PendingEmbeddingKind>())
        {
            foreach (var batchSize in (int[])[1, 16])
            {
                foreach (var backlog in (string[])["odd,b,c", "a,odd,c", "a,b,odd", "odd"])
                {
                    foreach (var component in (float[])[float.NaN, float.PositiveInfinity])
                    {
                        cases.Add(kind, batchSize, backlog, component);
                    }
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(VectorsThatAreNotFinite))]
    public async Task AVectorThatIsNotFinite_FailsItsItemAlone_WhichLeavesTheBacklogAfterTheAllowedTicks(
        PendingEmbeddingKind kind, int batchSize, string backlog, float component)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { LastComponent = { ["odd"] = component } };
        await AddPendingAsync(fixture, kind, backlog.Split(','));

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options =>
        {
            options.EmbeddingBatchSize = batchSize;
            options.EmbeddingMaxAttempts = 3;
        });
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, TimeSpan.Zero);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["odd"]);
        fixture.Logs.At(LogLevel.Warning).ShouldContain(message =>
            message.StartsWith($"Embedding {kind} ", StringComparison.Ordinal) && message.Contains("reason: embedding_not_finite."));

        await Pump.UntilAsync(
            fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);

        generator.Calls.Count(call => call.Contains("odd")).ShouldBe(3);
        fixture.Logs.At(LogLevel.Error).ShouldHaveSingleItem().ShouldContain("failed to embed 3 times; marked failed");
    }

    /// <summary>The refusal makes the reconciler embed the batch's items one by one.</summary>
    [Fact]
    public async Task AVectorThatIsNotFinite_BesideARefusedItem_FailsItsItemAlone()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Rejected = { "poison" }, LastComponent = { ["odd"] = float.NaN } };
        await AddPendingAsync(fixture, PendingEmbeddingKind.Conclusion, ["poison", "odd", "good"]);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options => options.EmbeddingMaxAttempts = 2);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, TimeSpan.Zero);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["poison", "odd"]);
        await Pump.UntilAsync(
            fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);
    }

    /// <summary>The generator is at fault then, whatever the item, so no item leaves the backlog for it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task AGeneratorWhoseEveryVectorIsNotFinite_MarksNothingFailed(int batchSize)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings();
        foreach (var text in (string[])["a", "b", "c", EmbeddingRequests.ProbeText])
        {
            generator.LastComponent[text] = float.NaN;
        }

        await AddPendingAsync(fixture, PendingEmbeddingKind.Conclusion, ["a", "b"]);
        await AddPendingAsync(fixture, PendingEmbeddingKind.MessageChunk, ["c"]);

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, options =>
        {
            options.EmbeddingBatchSize = batchSize;
            options.EmbeddingMaxAttempts = 1;
            options.FailedEmbeddingTicksBeforeError = 1;
        });
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 3, Interval);

        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count.ShouldBe(3);
        Escalations(fixture).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task AVectorThatIsNotFinite_DoesNotStopTheOtherStepsOfTheTick()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        await AppendUnchunkedAsync(fixture.Store, "not yet chunked");
        await fixture.Store.Messages.AppendAsync(
            Workspace,
            WorkerFixture.SessionId,
            [new NewMessage("alice", "one", 5, null, null)],
            new IdempotencyWrite("key", new string('a', 64), 201, _ => "{}", TimeSpan.FromMinutes(10)),
            [DeriveIntent.Derive],
            Ct);
        await fixture.Store.WorkQueue.CompleteAsync((await fixture.CompeteAsync()).ShouldNotBeNull(), Ct);
        var created = await InsertAsync(fixture.Store, "odd", "deleted");
        await fixture.Store.Conclusions.TombstoneAsync(Workspace, created[1].PublicId, Ct);
        fixture.Clock.Advance(TimeSpan.FromDays(7));
        var generator = new SelectiveEmbeddings { LastComponent = { ["odd"] = float.NaN } };

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator, chunker: SmallChunker());
        await Pump.UntilAsync(
            fixture.Clock, async () => (await fixture.Store.Embeddings.ListUnchunkedMessagesAsync(10, Ct)).Count == 0, TimeSpan.Zero);

        fixture.Store.Ticks.ShouldBe(1);
        (await fixture.Inner.Conclusions.PurgeTombstonesAsync(TimeSpan.Zero, Ct)).ShouldBe(0);
        (await fixture.Inner.Idempotency.PurgeExpiredAsync(Ct)).ShouldBe(0);
        // What is left is the refresh of the collection that the deletion above enqueued.
        (await fixture.QueueAsync()).Completed.ShouldBe(0);
        Gauge(fixture.Metrics, "nachos.conclusions.embedding_pending").ShouldBe([1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RejectionsAlone_EscalateOnlyWhenTheProbeFailsToo(bool everythingRejected, bool escalates)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { IsDown = everythingRejected, DownStatus = HttpStatusCode.BadRequest };
        generator.Rejected.Add("poison");
        await InsertAsync(fixture.Store, "poison");

        await using var reconciler = await StartAsync(
            fixture, fixture.Store, generator, options => options.FailedEmbeddingTicksBeforeError = 1);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);

        (Escalations(fixture).Count > 0).ShouldBe(escalates);
    }

    [Fact]
    public async Task ServiceFailureOfABatch_EndsTheStep_WithoutOneByOneRetries_AndCountsNothing()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { Unavailable = { "d" } };
        await InsertAsync(fixture.Store, "a", "b", "c", "d", "e");

        await using var reconciler = await StartAsync(
            fixture,
            fixture.Store,
            generator,
            options =>
            {
                options.EmbeddingBatchSize = 2;
                options.EmbeddingMaxAttempts = 1;
            });
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        // A 503 is a failure of the service: no retry one by one, and although "a" and "b" were embedded this tick, the
        // failures do not count, so with one attempt allowed neither conclusion was marked failed.
        generator.Calls.ShouldBe([["a", "b"], ["c", "d"]]);
        (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Select(p => p.Content).ShouldBe(["c", "d", "e"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "has been unavailable or throttling")]
    [InlineData(HttpStatusCode.NotFound, "likely a misconfiguration")]
    public async Task TicksThatOnlyFail_EscalateToErrorAtTheThreshold(HttpStatusCode status, string wording)
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var generator = new SelectiveEmbeddings { IsDown = true, DownStatus = status };
        await InsertAsync(fixture.Store, "alice likes tea");

        await using var reconciler = await StartAsync(
            fixture, fixture.Store, generator, options => options.FailedEmbeddingTicksBeforeError = 3);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 2, Interval);
        Escalations(fixture).ShouldBeEmpty();
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 4, Interval);

        // Ticks 3 and 4, at and past the threshold.
        var escalations = Escalations(fixture);
        escalations.Count.ShouldBe(2);
        escalations.ShouldAllBe(message => message.Contains(wording));

        // A tick that embeds something resets the run.
        generator.IsDown = false;
        await Pump.UntilAsync(fixture.Clock, async () => (await fixture.Store.Embeddings.ListPendingAsync(10, Ct)).Count == 0, Interval);
        generator.IsDown = true;
        await InsertAsync(fixture.Store, "alice owns a cat");
        var ticks = fixture.Store.Ticks;
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= ticks + 2, Interval);
        Escalations(fixture).Count.ShouldBe(2);
    }

    [Fact]
    public async Task LeaseAttemptFailing_KeepsTheServiceRunning()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        fixture.Store.FailLease = true;

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.LeaseAttempts >= 1, Interval);
        fixture.Store.FailLease = false;
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        reconciler.IsRunning.ShouldBeTrue();
    }

    [Fact]
    public async Task LostLeadership_StopsTicking_UntilTheLeaseIsTakenBack()
    {
        await using var fixture = new WorkerFixture(handlerType: null);
        await fixture.SeedAsync();
        var leaseDuration = new ReconcilerOptions().LeaseDuration;

        await using var reconciler = await StartAsync(fixture, fixture.Store, generator: null);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks >= 1, Interval);

        // Renewals fail until the lease expires and another replica takes it.
        fixture.Store.RenewalFailure = _ => new InvalidOperationException("The store is briefly unavailable.");
        WorkLease? other = null;
        await Pump.UntilAsync(
            fixture.Clock,
            async () => (other = await fixture.Inner.WorkQueue.TryLeaseAsync(WorkUnitKeys.Reconciler, "other", leaseDuration, Ct)) is not null,
            Interval / 6);
        fixture.Store.RenewalFailure = null;

        // The next renewal finds the lease lost, and the service goes back to trying to take it.
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.LeaseAttempts >= 2, Interval / 6);
        var ticks = fixture.Store.Ticks;
        var attempts = fixture.Store.LeaseAttempts;
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.LeaseAttempts >= attempts + 2, Interval / 6);
        fixture.Store.Ticks.ShouldBe(ticks);

        // Once the other replica lets go, it leads again.
        await fixture.Inner.WorkQueue.CompleteAsync(other!, Ct);
        await Pump.UntilAsync(fixture.Clock, () => fixture.Store.Ticks > ticks, Interval);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public async Task DirectConstructionRejectsNonPositiveInterval(string interval)
    {
        await using var fixture = new WorkerFixture(handlerType: null);

        var failure = Should.Throw<ArgumentOutOfRangeException>(() => Build(fixture, new() { Interval = TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture) }));

        failure.ParamName.ShouldBe(nameof(ReconcilerOptions.Interval));
    }

    [Fact]
    public async Task DirectConstructionRejectsMaxIntervalBelowInterval()
    {
        await using var fixture = new WorkerFixture(handlerType: null);

        var failure = Should.Throw<ArgumentOutOfRangeException>(() => Build(
            fixture, new() { Interval = TimeSpan.FromSeconds(30), MaxInterval = TimeSpan.FromSeconds(29) }));

        failure.ParamName.ShouldBe(nameof(ReconcilerOptions.MaxInterval));
    }

    [Theory]
    [InlineData(30, 600)]
    [InlineData(30, 30)]
    [InlineData(30, 45)]
    [InlineData(1, 1)]
    public void BackoffDelayIsNeverNonPositive(int intervalSeconds, int maxIntervalSeconds)
    {
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var max = TimeSpan.FromSeconds(maxIntervalSeconds);

        for (var step = 1; step <= 100; step++)
        {
            // Jitter moves a delay up to 20% past the cap, so the cap bounds the delay before jitter only.
            Backoff.Delay(interval * 2, max, step).ShouldBeInRange(TimeSpan.FromTicks(1), max * (1 + Backoff.Jitter));
        }
    }

    private static ReconcilerService Build(WorkerFixture fixture, ReconcilerOptions options) =>
        new(
            fixture.Store,
            fixture.Clock,
            Options.Create(options),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Metrics,
            new RecordingLogger<ReconcilerService>(fixture.Logs));

    private static List<string> Escalations(WorkerFixture fixture) =>
        [.. fixture.Logs.At(LogLevel.Error).Where(message => message.Contains("reconciler ticks in a row"))];

    /// <summary>The values an observable gauge of <paramref name="metrics"/> reports right now.</summary>
    private static List<double> Gauge(WorkerMetrics metrics, string instrument)
    {
        var values = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, l) =>
        {
            if (ReferenceEquals(published.Meter.Scope, metrics) && published.Name == instrument)
            {
                l.EnableMeasurementEvents(published);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => values.Add(value));
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => values.Add(value));
        listener.Start();
        listener.RecordObservableInstruments();
        return values;
    }

    private static async Task<Running> StartAsync(
        WorkerFixture fixture,
        IMemoryStore store,
        IEmbeddingGenerator<string, Embedding<float>>? generator,
        Action<ReconcilerOptions>? configure = null,
        MessageChunker? chunker = null)
    {
        var options = new ReconcilerOptions { Interval = Interval };
        configure?.Invoke(options);
        var service = new ReconcilerService(
            store,
            fixture.Clock,
            Options.Create(options),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Metrics,
            new RecordingLogger<ReconcilerService>(fixture.Logs),
            generator,
            chunker);
        await service.StartAsync(Ct);
        return new Running(service);
    }

    private static MessageChunker SmallChunker() => new(EmbeddingChunking.Cl100kBase(), chunkTokens: 40);

    /// <summary>Appends one message per entry of <paramref name="chunks"/>, each with those chunks.</summary>
    private static Task<IReadOnlyList<MessageRecord>> AppendAsync(ObservedStore store, IReadOnlyList<IReadOnlyList<string>> chunks) =>
        store.Messages.AppendAsync(
            Workspace,
            WorkerFixture.SessionId,
            new MessageAppend([.. chunks.Select((_, i) => new NewMessage("alice", $"message {i}", 2, null, null))], Chunks: chunks),
            Ct);

    /// <summary>Adds an item of <paramref name="kind"/> per entry of <paramref name="contents"/>, oldest first.</summary>
    private static async Task AddPendingAsync(WorkerFixture fixture, PendingEmbeddingKind kind, string[] contents)
    {
        foreach (var content in contents)
        {
            if (kind == PendingEmbeddingKind.Conclusion)
            {
                await InsertAsync(fixture.Store, content);
            }
            else
            {
                await AppendAsync(fixture.Store, [[content]]);
            }

            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Appends messages with no chunks, as before chunking existed.</summary>
    private static Task<IReadOnlyList<MessageRecord>> AppendUnchunkedAsync(ObservedStore store, params string[] contents) =>
        store.Messages.AppendAsync(
            Workspace,
            WorkerFixture.SessionId,
            new MessageAppend([.. contents.Select(content => new NewMessage("alice", content, 2, null, null))]),
            Ct);

    private static Task<IReadOnlyList<ConclusionRecord>> InsertAsync(ObservedStore store, params string[] contents) =>
        store.Conclusions.InsertAsync(
            Workspace,
            [.. contents.Select(content => new NewConclusion("alice", "alice", null, ConclusionLevel.Explicit, content, null, [], null))],
            Ct);

    private static async Task<IReadOnlyList<ConclusionMatch>> QueryAsync(ObservedStore store, string text)
    {
        using var generator = new DeterministicEmbeddingGenerator();
        var vector = (await generator.GenerateAsync([text], cancellationToken: Ct))[0].Vector;
        return await store.Conclusions.QueryAsync(Workspace, vector, 10, null, null, Ct);
    }

    private sealed class Running(ReconcilerService service) : IAsyncDisposable
    {
        private bool _disposed;

        public bool IsRunning => service.ExecuteTask is { IsCompleted: false };

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await service.StopAsync(Ct);
            service.ExecuteTask.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
            service.Dispose();
        }
    }

    /// <summary>
    /// Deterministic embeddings that fail any call containing a <see cref="Rejected"/> text with <see cref="RejectedStatus"/>, an
    /// <see cref="Erroring"/> text with HTTP 500, or an <see cref="Unavailable"/> text with HTTP 503, and every call with
    /// <see cref="DownStatus"/> while <see cref="IsDown"/>.
    /// </summary>
    private sealed class SelectiveEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly DeterministicEmbeddingGenerator _inner = new();

        public HashSet<string> Rejected { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Erroring { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Unavailable { get; } = new(StringComparer.Ordinal);

        /// <summary>The value of the last component of these texts' vectors.</summary>
        public Dictionary<string, float> LastComponent { get; } = new(StringComparer.Ordinal);

        public HttpStatusCode RejectedStatus { get; init; } = HttpStatusCode.BadRequest;

        public volatile bool IsDown;

        public HttpStatusCode DownStatus { get; set; } = HttpStatusCode.ServiceUnavailable;

        /// <summary>While set, every call succeeds with no embeddings at all, as a misconfigured generator might.</summary>
        public volatile bool ReturnsNothing;

        public ConcurrentQueue<string[]> Calls { get; } = new();

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var texts = values.ToArray();
            Calls.Enqueue(texts);
            if (texts.Any(Rejected.Contains))
            {
                throw new HttpRequestException("input rejected", null, RejectedStatus);
            }

            if (texts.Any(Erroring.Contains))
            {
                throw new HttpRequestException("server error", null, HttpStatusCode.InternalServerError);
            }

            if (IsDown)
            {
                throw new HttpRequestException("service down", null, DownStatus);
            }

            if (ReturnsNothing)
            {
                return [];
            }

            if (texts.Any(Unavailable.Contains))
            {
                throw new HttpRequestException("service unavailable", null, HttpStatusCode.ServiceUnavailable);
            }

            var vectors = await _inner.GenerateAsync(texts, options, cancellationToken);
            return
            [
                .. texts.Zip(vectors, (text, vector) => LastComponent.TryGetValue(text, out var component)
                    ? new Embedding<float>((float[])[.. vector.Vector[..^1].Span, component])
                    : vector),
            ];
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

        public void Dispose() => _inner.Dispose();
    }
}
