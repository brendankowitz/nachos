using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.SqlServer.Schema;
using Nachos.DataLayer.SqlServer.Search;
using Nachos.DataLayer.SqlServer.Storage;
using Nachos.DataLayer.SqlServer.Stores;
using Nachos.Testing;
using Shouldly;
using Xunit.Abstractions;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// The dream store's SQL races (plan D26, D28, D38). Each race either runs over many iterations against an invariant, or is
/// made deterministic by a test transaction that holds the unit's application lock (<see cref="DreamEnqueue.LockResource"/>)
/// or a row lock, releasing it only once the database shows the other side waiting. Each race has a sequential twin that
/// pins the same outcome without concurrency.
/// </summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamConcurrencyTests(SqlServerFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private const int Iterations = 20;

    /// <summary>The schedule-and-claim race closes a cycle only on a narrow interleaving, so it runs more often.</summary>
    private const int RaceIterations = 50;

    /// <summary>
    /// How much of an application lock's name to match in <c>sys.dm_tran_locks.resource_description</c>, which shows a
    /// truncated name: the 13-character prefix and 11 hexadecimal digits of the key's hash.
    /// </summary>
    private const int ResourcePrefixLength = 24;

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    /// <summary>One new explicit conclusion, an hour idle, eight hours between dreams.</summary>
    private static readonly DreamGateThresholds Gates = new(1, TimeSpan.FromHours(1), TimeSpan.FromHours(8));

    /// <summary>Thresholds no idle dream can meet, so an idle item that begins first is cancelled.</summary>
    private static readonly DreamGateThresholds Unreachable = new(int.MaxValue, TimeSpan.FromDays(3650), TimeSpan.FromDays(3650));

    private SqlTestDatabase? _database;

    private static CancellationToken Ct => CancellationToken.None;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    public async Task InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "dream-concurrency");
        await Database.ResetQueueAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------------------------------------------------------------- manual request racing Begin (D5, D29)

    /// <summary>
    /// A manual request racing the begin of a leased idle item is never lost: either it promoted the item first, which then
    /// begins as manual, or the idle item began first and was cancelled by its gates, leaving a new pending manual item.
    /// </summary>
    [Fact]
    public async Task RacingScheduleAndBeginNeverLosesAManualRequest()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var workspace = await ArrangeAsync(store);
            await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
            var lease = await LeaseDreamAsync(store);

            var schedule = Task.Run(() => store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct));
            var begin = Task.Run(() => store.Dreams.BeginAsync(lease, Unreachable, Ct));
            await Task.WhenAll(schedule, begin);

            await ShouldKeepTheManualRequestAsync(workspace, await schedule, await begin);
        }
    }

    [Fact]
    public async Task ManualRequestBeforeBeginIsBegunAsManual()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
        var lease = await LeaseDreamAsync(store);

        var scheduled = await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var begun = await store.Dreams.BeginAsync(lease, Unreachable, Ct);

        scheduled.ShouldBe(DreamScheduleResult.Promoted);
        begun.Ended.ShouldBeNull();
        await ShouldKeepTheManualRequestAsync(workspace, scheduled, begun);
    }

    [Fact]
    public async Task BeginBeforeManualRequestLeavesAPendingManualItem()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
        var lease = await LeaseDreamAsync(store);

        var begun = await store.Dreams.BeginAsync(lease, Unreachable, Ct);
        var scheduled = await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);

        begun.Ended.ShouldBe(DreamOutcome.Cancelled);
        scheduled.ShouldBe(DreamScheduleResult.Scheduled);
        await ShouldKeepTheManualRequestAsync(workspace, scheduled, begun);
    }

    /// <summary>
    /// Begin locks the lease's item by its clustered row alone, as a claim does and before any unit-index key (spec §13.1, D26):
    /// a producer locks the unit's rows clustered-first in ascending id and touches index keys only under a row it holds,
    /// so a worker holding an index key while waiting on a row would close a cycle with it. Here a blocker holds the row:
    /// Begin, waiting on it, holds no key of the unit index.
    /// </summary>
    [Fact]
    public async Task BeginLocksTheItemRowBeforeAnyUnitIndexKey()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Idle), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        await using var blocker = await OpenAsync();
        var blockerSession = await SessionIdAsync(blocker);
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            "SELECT Id FROM dbo.WorkItems WITH (UPDLOCK, ROWLOCK, INDEX(PK_WorkItems), FORCESEEK) WHERE Id = @id",
            ("@id", lease.Items[0].Id.ToString(CultureInfo.InvariantCulture)));

        var begin = Task.Run(() => store.Dreams.BeginAsync(lease, Unreachable, Ct));
        var held = await HeldRowLocksAsync(await WaitForRowLockWaiterAsync("WorkItems", blockerSession));
        await blocking.RollbackAsync();

        (await begin.WaitAsync(TimeSpan.FromSeconds(30))).Ended.ShouldBe(DreamOutcome.Cancelled);
        held.ShouldNotContain("WorkItems.IX_WorkItems_Status_WorkUnitKey_Id");
    }

    /// <summary>
    /// A producer locks the unit's open items clustered row first, in ascending id, as a claim does (D26): held up at the
    /// second item's row, it holds the first item's row and no key of the unit index. A producer seeking the unit index
    /// under its update locks would hold an index key where a claim holds the first row and wants that key.
    /// </summary>
    [Fact]
    public async Task ProducerLocksTheUnitsItemRowsBeforeAnyUnitIndexKey()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        var (_, successor) = await ArrangeStartedRefreshWithSuccessorAsync(store, workspace);
        await using var blocker = await OpenAsync();
        var blockerSession = await SessionIdAsync(blocker);
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            "SELECT Id FROM dbo.WorkItems WITH (UPDLOCK, ROWLOCK, INDEX(PK_WorkItems), FORCESEEK) WHERE Id = @id",
            ("@id", successor.ToString(CultureInfo.InvariantCulture)));

        var schedule = Task.Run(() => store.Dreams.ScheduleAsync(ManualRebuild(workspace), Start, Ct));
        var waiting = WaitForRowLockWaiterAsync("WorkItems", blockerSession);
        if (await Task.WhenAny(waiting, schedule) == schedule)
        {
            await blocking.RollbackAsync();
            throw new ShouldAssertException($"The schedule ended without waiting on the successor's row: {schedule.Status} {schedule.Exception}");
        }

        var held = await HeldRowLocksAsync(await waiting);
        await blocking.RollbackAsync();

        (await schedule.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(DreamScheduleResult.Promoted);
        held.ShouldContain("WorkItems.PK_WorkItems");
        held.ShouldNotContain("WorkItems.IX_WorkItems_Status_WorkUnitKey_Id");
    }

    // ---------------------------------------------------------------- schedule racing a claim (D26)

    /// <summary>
    /// A schedule promoting a unit's second item never deadlocks with a claim of that unit: both take the unit's first open
    /// row before anything else of it. The producer runs a single attempt in its own transaction, so a deadlock surfaces as
    /// error 1205 rather than being retried away; the claim logs and skips a unit whose claim was a deadlock victim, so the
    /// capturing logger catches one there. The claim either leases the unit, or (passing over a row the producer holds)
    /// returns nothing and leases it on a retry.
    /// </summary>
    [Fact]
    public async Task ScheduleRacingClaimNeverSurfacesADeadlock()
    {
        var logger = new DeadlockLog();
        var store = new SqlMemoryStore(Database.Options, Database.Gate, new FullTextIndexState(), new FakeTimeProvider(Start), logger);
        for (var iteration = 0; iteration < RaceIterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var workspace = await ArrangeAsync(store);
            var (lease, _) = await ArrangeStartedRefreshWithSuccessorAsync(store, workspace);
            await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);

            var schedule = Task.Run(() => ScheduleOnceAsync(workspace));
            var claim = Task.Run(() => AcquireAsync(store, WorkTaskType.Dream));
            await Task.WhenAll(schedule, claim);

            await ShouldPromoteAndLeaseAsync(store, workspace, await schedule, await claim, $"iteration {iteration}");
            logger.Deadlocks.ShouldBeEmpty($"iteration {iteration}");
        }
    }

    [Theory]
    [InlineData("schedule first")]
    [InlineData("claim first")]
    public async Task ScheduleAndClaimInEitherOrder(string order)
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        var (lease, _) = await ArrangeStartedRefreshWithSuccessorAsync(store, workspace);
        await store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct);

        DreamScheduleResult scheduled;
        WorkLease? claimed;
        if (order == "schedule first")
        {
            scheduled = await ScheduleOnceAsync(workspace);
            claimed = await AcquireAsync(store, WorkTaskType.Dream);
        }
        else
        {
            claimed = await AcquireAsync(store, WorkTaskType.Dream);
            scheduled = await ScheduleOnceAsync(workspace);
        }

        claimed.ShouldNotBeNull();
        await ShouldPromoteAndLeaseAsync(store, workspace, scheduled, claimed, order);
    }

    // ---------------------------------------------------------------- schedule and workspace deletion (D26)

    /// <summary>
    /// Schedule and workspace deletion acceptance serialize on the workspace row: a schedule behind an accepted deletion is
    /// refused and inserts nothing; a deletion behind a schedule holding its S lock waits for its commit.
    /// </summary>
    [Theory]
    [InlineData("acceptance first")]
    [InlineData("schedule first")]
    public async Task ScheduleAndWorkspaceDeletionAcceptanceSerialize(string order)
    {
        var pause = new Pause();
        var (store, paused) = Stores(pause);
        var workspace = await ArrangeWithoutSessionsAsync(store);

        if (order == "acceptance first")
        {
            var acceptance = paused.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
            await pause.Reached;
            var refused = store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
            await WaitForLockWaitersAsync(1);
            pause.Release();

            (await acceptance).AlreadyDeleting.ShouldBeFalse();
            (await Should.ThrowAsync<ConflictException>(refused)).Message.ShouldBe("workspace is being deleted");
            (await ItemsAsync(workspace)).ShouldBeEmpty();
            return;
        }

        // The schedule takes its workspace S lock, then waits on the unit's application lock this transaction holds.
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        (await GetAppLockAsync(blocker, blocking, OmniKey(workspace))).ShouldBe(0);
        var scheduled = store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        await WaitForLockWaitersAsync(1);
        var accepted = store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        await WaitForLockWaitersAsync(2);
        await blocking.RollbackAsync();

        (await scheduled).ShouldBe(DreamScheduleResult.Scheduled);
        (await accepted).AlreadyDeleting.ShouldBeFalse();
        (await store.Workspaces.GetAsync(workspace, Ct)).ShouldNotBeNull().State.ShouldBe(LifecycleState.Deleting);
        (await ItemsAsync(workspace)).ShouldHaveSingleItem().Trigger.ShouldBe(DreamTrigger.Manual);
    }

    [Fact]
    public async Task ScheduleAfterAcceptanceIsRefused()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeWithoutSessionsAsync(store);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        (await Should.ThrowAsync<ConflictException>(() => store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct)))
            .Message.ShouldBe("workspace is being deleted");
        (await ItemsAsync(workspace)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- bounded retry (D26)

    /// <summary>
    /// A test transaction (deadlock priority high) holds the unit's application lock, then asks for the workspace X lock
    /// while the producer holds the workspace S lock and waits for the application lock: the producer is the victim. Two
    /// blocker connections alternate so the next one queues for the application lock before the previous one releases it,
    /// and every producer attempt meets a fresh deadlock. After the third the producer surfaces the error; a fourth
    /// attempt would wait on the last blocker's X lock and never finish.
    /// </summary>
    [Fact]
    public async Task ProducerDeadlockIsRetriedBoundedTimes()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        var resource = DreamEnqueue.LockResource(OmniKey(workspace));
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();
        int[] blockers = [await SessionIdAsync(first), await SessionIdAsync(second)];
        foreach (var connection in new[] { first, second })
        {
            await using var priority = new SqlCommand("SET DEADLOCK_PRIORITY HIGH;", connection);
            await priority.ExecuteNonQueryAsync();
        }

        // Every blocker transaction is disposed (rolled back if still open) and the producer is drained even when an assertion
        // fails, so no lock of this test outlives it in the database the class shares.
        var transactions = new List<SqlTransaction>();
        var holder = (Connection: first, Transaction: await BeginAsync(first, transactions));
        var producer = Task.FromResult(DreamScheduleResult.Scheduled);
        try
        {
            (await GetAppLockAsync(holder.Connection, holder.Transaction, OmniKey(workspace))).ShouldBe(0);
            producer = Task.Run(() => store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct));

            for (var cycle = 1; cycle <= DeadlockRetry.MaxAttempts; cycle++)
            {
                // A producer that ended instead of waiting surfaces its outcome rather than the waiter's timeout.
                var waiting = WaitForAppLockWaiterAsync(resource, session => !blockers.Contains(session));
                if (await Task.WhenAny(waiting, producer) == producer)
                {
                    throw new ShouldAssertException($"cycle {cycle}: the producer ended before waiting: {producer.Status} {producer.Exception}");
                }

                await waiting;

                // By clustered key: admission holds S on the row there, and a Name seek would lock only the covering index key.
                await ExecuteAsync(
                    holder.Connection,
                    holder.Transaction,
                    """
                    DECLARE @id bigint = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace);
                    SELECT Id FROM dbo.Workspaces WITH (XLOCK, ROWLOCK, INDEX(PK_Workspaces), FORCESEEK) WHERE Id = @id;
                    """,
                    ("@workspace", workspace));
                if (cycle == DeadlockRetry.MaxAttempts)
                {
                    break;
                }

                var next = holder.Connection == first ? second : first;
                var nextSession = blockers[next == first ? 0 : 1];
                var nextTransaction = await BeginAsync(next, transactions);
                var queued = GetAppLockAsync(next, nextTransaction, OmniKey(workspace));
                await WaitForAppLockWaiterAsync(resource, session => session == nextSession);
                await holder.Transaction.RollbackAsync();

                // 1, not 0: sp_getapplock grants it after waiting, and the next blocker was seen waiting before the release.
                (await queued).ShouldBe(1);
                holder = (next, nextTransaction);
            }

            var failure = await Should.ThrowAsync<Exception>(producer.WaitAsync(TimeSpan.FromSeconds(30)));
            (SqlErrors.IsDeadlockVictim(failure) || failure is DreamEnqueueContentionException).ShouldBeTrue(failure.ToString());
            await holder.Transaction.RollbackAsync();
            (await ItemsAsync(workspace)).ShouldBeEmpty();
        }
        finally
        {
            foreach (var transaction in transactions)
            {
                await transaction.DisposeAsync();
            }

            await Task.WhenAny(producer, Task.Delay(TimeSpan.FromSeconds(30)));
        }

        static async Task<SqlTransaction> BeginAsync(SqlConnection connection, List<SqlTransaction> transactions)
        {
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            transactions.Add(transaction);
            return transaction;
        }
    }

    /// <summary>
    /// A test transaction holds the unit's application lock past the producer's bounded wait: every attempt meets a real
    /// timeout. Each attempt waits in its own transaction, so the distinct waiting transactions count the attempts. The
    /// sequential twin is <see cref="DeadlockRetryTests"/>.
    /// </summary>
    [Fact]
    public async Task ApplicationLockTimeoutIsRetriedExactlyThreeTotalAttempts()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        var resource = DreamEnqueue.LockResource(OmniKey(workspace));
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        (await GetAppLockAsync(blocker, blocking, OmniKey(workspace))).ShouldBe(0);

        var producer = Task.Run(() => store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct));
        var attempts = new HashSet<long>();
        await using (var monitor = await OpenAsync())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (!producer.IsCompleted)
            {
                await using var command = new SqlCommand(
                    """
                    SELECT request_owner_id FROM sys.dm_tran_locks
                    WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_description LIKE N'%' + @resource + N'%'
                    """,
                    monitor);
                command.Parameters.AddWithValue("@resource", resource[..ResourcePrefixLength]);
                await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
                {
                    while (await reader.ReadAsync(timeout.Token))
                    {
                        attempts.Add(reader.GetInt64(0));
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }

        await Should.ThrowAsync<DreamEnqueueContentionException>(producer);
        attempts.Count.ShouldBe(DeadlockRetry.MaxAttempts);
        await blocking.RollbackAsync();
        (await ItemsAsync(workspace)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- worker transitions and the producer lock (D26)

    /// <summary>Only producers take the application lock: a held one delays neither Begin nor Commit.</summary>
    [Fact]
    public async Task BeginAndCommitDoNotWaitForTheProducerLock()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        (await GetAppLockAsync(blocker, blocking, OmniKey(workspace))).ShouldBe(0);

        (await store.Dreams.BeginAsync(lease, Gates, Ct).WaitAsync(TimeSpan.FromSeconds(30))).Ended.ShouldBeNull();
        (await store.Dreams.CommitAsync(lease, Omni(workspace, DreamTrigger.Manual), Finish(), Ct).WaitAsync(TimeSpan.FromSeconds(30)))
            .Terminal.ShouldBe(DreamOutcome.Succeeded);

        await blocking.RollbackAsync();
        (await ItemsAsync(workspace)).ShouldHaveSingleItem().State.ShouldBe(DreamItemState.Succeeded);
    }

    [Fact]
    public async Task BeginAndCommitWithoutAHeldProducerLock()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var lease = await LeaseDreamAsync(store);

        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        (await store.Dreams.CommitAsync(lease, Omni(workspace, DreamTrigger.Manual), Finish(), Ct)).Terminal.ShouldBe(DreamOutcome.Succeeded);

        (await ItemsAsync(workspace)).ShouldHaveSingleItem().State.ShouldBe(DreamItemState.Succeeded);
    }

    /// <summary>
    /// A card refresh's commit may enqueue its successor, so it takes the producer lock as a producer does: before its
    /// item's row lock. A producer holding the lock can therefore still lock the item while the commit waits.
    /// </summary>
    [Fact]
    public async Task CardRefreshCommitTakesTheProducerLockBeforeItsItem()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion, rebuild: false), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        var key = RefreshKey(workspace, Alice, Bob);
        await using var blocker = await OpenAsync();
        var blockerSession = await SessionIdAsync(blocker);
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        (await GetAppLockAsync(blocker, blocking, key)).ShouldBe(0);

        var commit = Task.Run(() => store.Dreams.CommitAsync(
            lease, Refresh(workspace, DreamTrigger.Deletion, rebuild: false), new DreamCommit([], [], null, null, null, [], Complete: true), Ct));
        await WaitForAppLockWaiterAsync(DreamEnqueue.LockResource(key), session => session != blockerSession);
        await ExecuteAsync(
            blocker,
            blocking,
            "SELECT Id FROM dbo.WorkItems WITH (UPDLOCK, ROWLOCK, NOWAIT, INDEX(PK_WorkItems), FORCESEEK) WHERE Id = CAST(@id AS bigint);",
            ("@id", lease.Items[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await blocking.RollbackAsync();

        (await commit.WaitAsync(TimeSpan.FromSeconds(60))).Terminal.ShouldBe(DreamOutcome.Succeeded);
    }

    [Fact]
    public async Task DerivationWhoseReplacedConclusionIsTombstonedAfterItWasReadWritesNothing()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, session) = await ArrangeSessionAsync(store);
        var target = (await SeedAsync(store, workspace, session, "old"))["old"];
        await AppendFromBobAsync(store, workspace, session);
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();

        // Holding the collection row stops the commit between reading its targets and updating them.
        await using var blocker = await OpenAsync();
        var blockerSession = await SessionIdAsync(blocker);
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            "SELECT c.Id FROM dbo.Collections AS c WITH (UPDLOCK, ROWLOCK) JOIN dbo.Conclusions AS x ON x.CollectionId = c.Id WHERE x.PublicId = @id;",
            ("@id", target));
        var commit = Task.Run(() => store.Conclusions.CommitDerivationAsync(
            lease,
            new DerivationChanges(workspace, [Told("another", session)], [], [new ConclusionReplacement(target, "newer text", null)]),
            Ct));
        await WaitForRowLockWaiterAsync("Collections", blockerSession);
        await ExecuteAsync(blocker, blocking, "UPDATE dbo.Conclusions SET DeletedAt = SYSDATETIMEOFFSET() WHERE PublicId = @id;", ("@id", target));
        await blocking.CommitAsync();

        await Should.ThrowAsync<ConflictException>(() => commit.WaitAsync(TimeSpan.FromSeconds(60)));
        (await LiveContentsAsync(store, workspace)).ShouldBeEmpty();
        await store.WorkQueue.FailAsync(lease, "conflict", TimeSpan.Zero, 5, Ct);
        (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ConflictingRefreshCommitRacingProducersKeepsOneWaitingRefresh()
    {
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var store = Database.CreateStore(new FakeTimeProvider(Start));
            var (workspace, session) = await ArrangeSessionAsync(store);
            var source = (await SeedAsync(store, workspace, session, "source"))["source"];
            var request = Refresh(workspace, DreamTrigger.Deletion, rebuild: false);
            await store.Dreams.ScheduleAsync(request, Start, Ct);
            var lease = await LeaseDreamAsync(store);
            (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
            var card = await store.PeerCards.SetAsync(workspace, Alice, Bob, ["IDENTITY: written meanwhile"], PeerCardAuthor.Api, Ct);

            var commit = Task.Run(() => store.Dreams.CommitAsync(
                lease, request, new DreamCommit([], [], ["IDENTITY: stale"], card.UpdatedAt.AddTicks(-1), null, [], Complete: true), Ct));
            var manual = Task.Run(() => store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Manual, rebuild: false), Start, Ct));
            var tombstone = Task.Run(() => store.Conclusions.TombstoneAsync(workspace, source, Ct));
            await Task.WhenAll(commit, manual, tombstone).WaitAsync(TimeSpan.FromSeconds(60));

            (await commit).CardConflict.ShouldBeTrue();
            (await RefreshIdsAsync(workspace)).Count.ShouldBe(1, $"iteration {iteration}");

            // The database is shared by the iterations: the waiting refresh must not be the next one's claim.
            await using var cleaner = await OpenAsync();
            await using var cleaning = (SqlTransaction)await cleaner.BeginTransactionAsync();
            await ExecuteAsync(cleaner, cleaning, "DELETE FROM dbo.WorkItems WHERE WorkUnitKey = @key;", ("@key", RefreshKey(workspace, Alice, Bob)));
            await cleaning.CommitAsync();
        }
    }

    // ---------------------------------------------------------------- multi-pair enqueue (D26, D28)

    /// <summary>
    /// An already-admitted multi-pair enqueue takes the units' application locks in sorted ordinal key order, whatever the
    /// order of its requests: while it waits on the later key, it already holds the earlier one.
    /// </summary>
    [Fact]
    public async Task MultiPairWritesLockInSortedKeyOrder()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        var (earlier, later) = (RefreshKey(workspace, Alice, Bob), RefreshKey(workspace, Bob, Alice));
        string.CompareOrdinal(earlier, later).ShouldBeLessThan(0);
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        (await GetAppLockAsync(blocker, blocking, later)).ShouldBe(0);

        await using var db = Context();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
        var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspace, Ct);
        var enqueue = DreamEnqueue.EnqueueAdmittedAsync(db, workspaceId, DeletionRefreshes(workspace), Start, Start, Ct);
        await WaitForAppLockWaiterAsync(DreamEnqueue.LockResource(later), _ => true);

        (await TestAppLockAsync(blocker, blocking, earlier)).ShouldBe(0);
        await blocking.RollbackAsync();
        await enqueue;
        await transaction.CommitAsync(Ct);
        (await ItemsAsync(workspace)).Select(item => item.WorkUnitKey).ShouldBe([earlier, later]);
    }

    [Fact]
    public async Task MultiPairWritesInsertInSortedKeyOrder()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);

        await using (var db = Context())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
            var workspaceId = await WriteAdmission.AdmitWorkspaceAsync(db, workspace, Ct);
            await DreamEnqueue.EnqueueAdmittedAsync(db, workspaceId, DeletionRefreshes(workspace), Start, Start, Ct);
            await transaction.CommitAsync(Ct);
        }

        var items = await ItemsAsync(workspace);
        items.Select(item => item.WorkUnitKey).ShouldBe([RefreshKey(workspace, Alice, Bob), RefreshKey(workspace, Bob, Alice)]);
        items.ShouldAllBe(item => item.Trigger == DreamTrigger.Deletion && item.SessionName == null && item.State == DreamItemState.Open);
    }

    /// <summary>The already-admitted entry never fails its caller over the workspace's own deletion: it enqueues nothing (D28).</summary>
    [Fact]
    public async Task AlreadyAdmittedEnqueueSkipsADeletingWorkspace()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeWithoutSessionsAsync(store);
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);

        await using (var db = Context())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
            var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspace, Ct);
            await DreamEnqueue.EnqueueAdmittedAsync(db, workspaceId, DeletionRefreshes(workspace), Start, Start, Ct);
            await transaction.CommitAsync(Ct);
        }

        (await ItemsAsync(workspace)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AlreadyAdmittedEnqueueRequiresATransaction()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var workspace = await ArrangeAsync(store);
        await using var db = Context();
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspace, Ct);

        await Should.ThrowAsync<InvalidOperationException>(
            () => DreamEnqueue.EnqueueAdmittedAsync(db, workspaceId, DeletionRefreshes(workspace), Start, Start, Ct));
        (await ItemsAsync(workspace)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- dream commit racing other conclusion writers

    /// <summary>
    /// A deriver commit and a dream commit of the same pair both lock the collection before conclusions (spec §13.1), so
    /// racing them never deadlocks.
    /// </summary>
    [Fact]
    public async Task CommitAndDeriverCommitNeverDeadlock()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var (workspace, session, seeds) = await ArrangeRaceAsync(store);
            var news = $"news {iteration}";

            var derive = Task.Run(() => store.Conclusions.CommitDerivationAsync(
                seeds.Derivation, new DerivationChanges(workspace, [Told(news, session)], [], []), Ct));
            var dream = Task.Run(() => store.Dreams.CommitAsync(seeds.Dream, Omni(workspace, DreamTrigger.Manual), seeds.Commit, Ct));
            await Task.WhenAll(derive, dream);

            (await dream).Terminal.ShouldBe(DreamOutcome.Succeeded);
            (await LiveContentsAsync(store, workspace)).ShouldBe(["kept", "deduced", news], ignoreOrder: true);
        }
    }

    [Theory]
    [InlineData("deriver first")]
    [InlineData("dream first")]
    public async Task CommitAndDeriverCommitInEitherOrder(string order)
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, session, seeds) = await ArrangeRaceAsync(store);
        Task Derive() => store.Conclusions.CommitDerivationAsync(seeds.Derivation, new DerivationChanges(workspace, [Told("news", session)], [], []), Ct);
        Task Dream() => store.Dreams.CommitAsync(seeds.Dream, Omni(workspace, DreamTrigger.Manual), seeds.Commit, Ct);

        if (order == "deriver first")
        {
            await Derive();
            await Dream();
        }
        else
        {
            await Dream();
            await Derive();
        }

        (await LiveContentsAsync(store, workspace)).ShouldBe(["kept", "deduced", "news"], ignoreOrder: true);
    }

    /// <summary>
    /// A dream commit creating a conclusion over a source races a purge step that tombstones the source and runs the support
    /// cascade: whichever commits first, no live conclusion is left whose every source is tombstoned (D38).
    /// </summary>
    [Fact]
    public async Task CommitRacingSourcePurgeNeverLeavesALiveRowOverTombstonedSources()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var (workspace, source, lease) = await ArrangePurgeRaceAsync(store);

            var commit = Task.Run(() => store.Dreams.CommitAsync(lease, Omni(workspace, DreamTrigger.Manual), OverSource(source), Ct));
            var purge = Task.Run(() => PurgeSourceAsync(workspace, source));
            await Task.WhenAll(commit, purge);

            (await UnsupportedLiveCountAsync(workspace)).ShouldBe(0);
        }
    }

    [Theory]
    [InlineData("commit first")]
    [InlineData("purge first")]
    public async Task CommitAndSourcePurgeInEitherOrder(string order)
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, source, lease) = await ArrangePurgeRaceAsync(store);

        if (order == "commit first")
        {
            (await store.Dreams.CommitAsync(lease, Omni(workspace, DreamTrigger.Manual), OverSource(source), Ct)).Created.ShouldBe(1);
            await PurgeSourceAsync(workspace, source);
        }
        else
        {
            await PurgeSourceAsync(workspace, source);
            (await store.Dreams.CommitAsync(lease, Omni(workspace, DreamTrigger.Manual), OverSource(source), Ct)).Dropped.ShouldBe(1);
        }

        (await UnsupportedLiveCountAsync(workspace)).ShouldBe(0);
        (await LiveContentsAsync(store, workspace)).ShouldBeEmpty();
    }

    /// <summary>
    /// A dream commit locks its collection's clustered row before any conclusion or source row (spec §13.1): held up there, it
    /// holds no key, page or row lock of either table yet, though it tombstones one conclusion and creates one over another,
    /// and no key of any other Collections index. The step commit writes no collection counter, so only the locking read
    /// itself can make it wait: a read through the covering candidate index (keyed on Id too) would pass the blocker by.
    /// </summary>
    [Theory]
    [InlineData("complete")]
    [InlineData("step")]
    public async Task CommitLocksTheCollectionBeforeConclusionsAndSources(string commitKind)
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, _, seeds) = await ArrangeRaceAsync(store);
        var (commitInput, terminal) = commitKind == "complete"
            ? (seeds.Commit, (DreamOutcome?)DreamOutcome.Succeeded)
            : (seeds.Commit with { Complete = false, Phase = DreamPhase.Deduction }, null);
        await using var blocker = await OpenAsync();
        var blockerSession = await SessionIdAsync(blocker);
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            """
            DECLARE @collection bigint =
                (SELECT c.Id FROM dbo.Collections AS c
                 JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
                 JOIN dbo.Peers AS observer ON observer.Id = c.ObserverPeerId
                 JOIN dbo.Peers AS observed ON observed.Id = c.ObservedPeerId
                 WHERE w.Name = @workspace AND observer.Name = @observer AND observed.Name = @observed);
            SELECT Id FROM dbo.Collections WITH (XLOCK, ROWLOCK, INDEX(PK_Collections), FORCESEEK) WHERE Id = @collection;
            """,
            ("@workspace", workspace),
            ("@observer", Alice),
            ("@observed", Bob));

        var commit = Task.Run(() => store.Dreams.CommitAsync(seeds.Dream, Omni(workspace, DreamTrigger.Manual), commitInput, Ct));
        var waiting = WaitForRowLockWaiterAsync("Collections", blockerSession);
        if (await Task.WhenAny(waiting, commit) == commit)
        {
            await blocking.RollbackAsync();
            throw new ShouldAssertException($"The commit ended without waiting on the collection's clustered row: {commit.Status} {commit.Exception}");
        }

        var waiter = await waiting;
        var locks = await ReadCollectionLockTraceAsync(blockerSession, waiter);
        var statement = await ReadWaitingStatementAsync(waiter);
        await blocking.RollbackAsync();

        (await commit.WaitAsync(TimeSpan.FromSeconds(30))).Terminal.ShouldBe(terminal);
        // The current optimizer may choose the clustered key even without the hint. Pin the
        // directive on the actual blocked statement as well as the locks that it took.
        statement.ShouldContain("INDEX(PK_Collections)");
        var key = locks.Where(l => l is { Table: "Collections", IndexId: 1, Type: "KEY", Status: "GRANT", Mode: "X" } && l.Session == blockerSession)
            .ShouldHaveSingleItem();
        locks.ShouldContain(l => l.Session == waiter && l.Table == "Collections" && l.IndexId == 1
            && l.Type == "KEY" && l.Status == "WAIT" && l.Mode == "U" && l.Resource == key.Resource);
        locks.ShouldNotContain(l => l.Session == waiter && l.Table == "Collections" && l.Type == "KEY" && l.IndexId != 1 && l.Status == "GRANT");
        locks.ShouldNotContain(l => l.Session == waiter && (l.Table == "Conclusions" || l.Table == "ConclusionSources")
            && l.Status == "GRANT" && (l.Mode == "U" || l.Mode == "X"));
        (await LiveContentsAsync(store, workspace)).ShouldBe(["kept", "deduced"], ignoreOrder: true);
    }

    /// <summary>
    /// The dream's fenced transitions take the pair's support lock after their admission and before their item (lease,
    /// admission, support, item, collection, conclusions), as a direct tombstone takes it before the card refresh items it
    /// enqueues onto. An omni commit held up on a conclusion holds the support lock; a started card refresh's begin and a
    /// direct tombstone of a dependent both wait on it, and all three complete. Before the transitions took the support
    /// lock, the begin closed a cycle with the other two: error 1205.
    /// </summary>
    [Fact]
    public async Task DreamTransitionsTakeTheSupportLockBeforeTheirItem()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, session) = await ArrangeSessionAsync(store);
        var source = (await SeedAsync(store, workspace, session, "source"))["source"];
        var dependent = (await store.Conclusions.InsertAsync(workspace, [Inferred("dependent", ConclusionLevel.Deductive, source)], Ct))
            .Single().PublicId;
        var replacement = (await SeedAsync(store, workspace, session, "replacement"))["replacement"];
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var omni = await LeaseDreamAsync(store);
        omni.WorkUnitKey.ShouldBe(OmniKey(workspace));
        (await store.Dreams.BeginAsync(omni, Gates, Ct)).Ended.ShouldBeNull();
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Manual, rebuild: false), Start, Ct);
        var refresh = await LeaseDreamAsync(store);
        refresh.WorkUnitKey.ShouldBe(RefreshKey(workspace, Alice, Bob));
        (await store.Dreams.BeginAsync(refresh, Gates, Ct)).Ended.ShouldBeNull();
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            """
            DECLARE @id bigint = (SELECT c.Id FROM dbo.Conclusions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
                                  WHERE w.Name = @workspace AND c.PublicId = @publicId);
            SELECT Id FROM dbo.Conclusions WITH (XLOCK, ROWLOCK, INDEX(1), FORCESEEK) WHERE Id = @id;
            """,
            ("@workspace", workspace),
            ("@publicId", source));

        var commit = Task.Run(() => store.Dreams.CommitAsync(
            omni, Omni(workspace, DreamTrigger.Manual), new DreamCommit([], [new(source, replacement, "source")], null, null, DreamPhase.Induction, [], Complete: true), Ct));
        await WaitForLockWaitersAsync(1);
        var begin = Task.Run(() => store.Dreams.BeginAsync(refresh, Gates, Ct));
        await WaitForLockWaitersAsync(2);
        var tombstone = Task.Run(() => store.Conclusions.TombstoneAsync(workspace, dependent, Ct));
        await WaitForLockWaitersAsync(3);
        await blocking.RollbackAsync();

        (string Name, Task Task)[] parties = [("commit", commit), ("begin", begin), ("tombstone", tombstone)];
        try
        {
            await Task.WhenAll(parties.Select(party => party.Task)).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception)
        {
            throw new ShouldAssertException(string.Join(
                "; ", parties.Select(party => $"{party.Name}: {party.Task.Status} {party.Task.Exception?.GetBaseException().Message}")));
        }

        (await commit).Terminal.ShouldBe(DreamOutcome.Succeeded);
        (await begin).Ended.ShouldBeNull();
        (await LiveContentsAsync(store, workspace)).ShouldBe(["replacement"]);
    }

    /// <summary>
    /// A direct tombstone holds the pair's support lock while it waits on a conclusion and then enqueues the pair's refresh
    /// onto its started item, so a resumed begin of that refresh waits on the support lock before it takes its item, and
    /// both complete. Taken after the item instead, the begin holds the item the tombstone enqueues onto: error 1205.
    /// </summary>
    [Fact]
    public async Task CardRefreshBeginTakesTheSupportLockBeforeItsItem()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, session) = await ArrangeSessionAsync(store);
        var source = (await SeedAsync(store, workspace, session, "source"))["source"];
        var dependent = (await store.Conclusions.InsertAsync(workspace, [Inferred("dependent", ConclusionLevel.Deductive, source)], Ct))
            .Single().PublicId;
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Manual, rebuild: false), Start, Ct);
        var refresh = await LeaseDreamAsync(store);
        refresh.WorkUnitKey.ShouldBe(RefreshKey(workspace, Alice, Bob));
        (await store.Dreams.BeginAsync(refresh, Gates, Ct)).Ended.ShouldBeNull();
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            """
            DECLARE @id bigint = (SELECT c.Id FROM dbo.Conclusions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
                                  WHERE w.Name = @workspace AND c.PublicId = @publicId);
            SELECT Id FROM dbo.Conclusions WITH (XLOCK, ROWLOCK, INDEX(1), FORCESEEK) WHERE Id = @id;
            """,
            ("@workspace", workspace),
            ("@publicId", dependent));

        var tombstone = Task.Run(() => store.Conclusions.TombstoneAsync(workspace, dependent, Ct));
        await WaitForLockWaitersAsync(1);
        var begin = Task.Run(() => store.Dreams.BeginAsync(refresh, Gates, Ct));
        await WaitForLockWaitersAsync(2);
        await blocking.RollbackAsync();

        (string Name, Task Task)[] parties = [("tombstone", tombstone), ("begin", begin)];
        try
        {
            await Task.WhenAll(parties.Select(party => party.Task)).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception)
        {
            throw new ShouldAssertException(string.Join(
                "; ", parties.Select(party => $"{party.Name}: {party.Task.Status} {party.Task.Exception?.GetBaseException().Message}")));
        }

        (await begin).Ended.ShouldBeNull();
        (await LiveContentsAsync(store, workspace)).ShouldBe(["source"]);
    }

    /// <summary>
    /// A dream commit that creates over an explicit conclusion and tombstones its deduction races the session purge step
    /// that removes the explicit conclusion, cascades and enqueues the pair's refresh. Neither retries, so a deadlock would
    /// surface as error 1205; whichever commits first, no live conclusion is left over only tombstoned sources.
    /// </summary>
    [Fact]
    public async Task CommitRacingSessionPurgeStepNeverDeadlocks()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var (workspace, lease, target) = await ArrangeSessionJobAsync(store);
            var live = (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct))
                .Items.ToDictionary(c => c.Content, c => c.PublicId);
            await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
            var dream = await LeaseDreamAsync(store);
            (await store.Dreams.BeginAsync(dream, Gates, Ct)).Ended.ShouldBeNull();
            var changes = new DreamCommit(
                [Inferred("over told", ConclusionLevel.Deductive, live["told"])], [new(live["deduced"], live["told"], "deduced")], null, null, DreamPhase.Induction, [], Complete: true);

            var commit = Task.Run(() => store.Dreams.CommitAsync(dream, Omni(workspace, DreamTrigger.Manual), changes, Ct));
            var step = Task.Run(() => store.Deletion.PurgeBatchAsync(lease, target, 500, Ct));
            await Task.WhenAll(commit, step);

            (await commit).Terminal.ShouldBeOneOf(DreamOutcome.Succeeded, DreamOutcome.PartiallySucceeded);
            (await UnsupportedLiveCountAsync(workspace)).ShouldBe(0, $"iteration {iteration}");
            (await LiveContentsAsync(store, workspace)).ShouldBeEmpty($"iteration {iteration}");
        }
    }

    /// <summary>
    /// A dream commit that creates over a source races a direct tombstone of that source, which cascades and enqueues the
    /// pair's refresh. Neither retries, so a deadlock would surface as error 1205; whichever commits first, no live
    /// conclusion is left over only tombstoned sources.
    /// </summary>
    [Fact]
    public async Task CommitRacingDirectTombstoneNeverDeadlocks()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var (workspace, source, lease) = await ArrangePurgeRaceAsync(store);

            var commit = Task.Run(() => store.Dreams.CommitAsync(lease, Omni(workspace, DreamTrigger.Manual), OverSource(source), Ct));
            var tombstone = Task.Run(() => store.Conclusions.TombstoneAsync(workspace, source, Ct));
            await Task.WhenAll(commit, tombstone);

            (await commit).Terminal.ShouldBeOneOf(DreamOutcome.Succeeded, DreamOutcome.PartiallySucceeded);
            (await UnsupportedLiveCountAsync(workspace)).ShouldBe(0, $"iteration {iteration}");
            (await LiveContentsAsync(store, workspace)).ShouldBeEmpty($"iteration {iteration}");
        }
    }

    /// <summary>A direct tombstone that loses the support lock once runs again, as the dream producers do.</summary>
    [Fact]
    public async Task DirectTombstoneRetriesSupportLockContention()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, source, _) = await ArrangePurgeRaceAsync(store);
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await using (var hold = new SqlCommand(
            """
            DECLARE @resource nvarchar(255) =
                (SELECT CONCAT(N'nachos:support:', CollectionId) FROM dbo.Conclusions WHERE PublicId = @source);
            EXEC sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            """,
            blocker,
            blocking))
        {
            hold.Parameters.AddWithValue("@source", source);
            await hold.ExecuteNonQueryAsync();
        }

        var tombstone = Task.Run(() => store.Conclusions.TombstoneAsync(workspace, source, Ct));
        var attempts = new HashSet<long>();
        await using (var monitor = await OpenAsync())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            while (!tombstone.IsCompleted && attempts.Count < 2)
            {
                await using var command = new SqlCommand(
                    """
                    SELECT request_owner_id FROM sys.dm_tran_locks
                    WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_database_id = DB_ID()
                    """,
                    monitor);
                await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
                {
                    while (await reader.ReadAsync(timeout.Token))
                    {
                        attempts.Add(reader.GetInt64(0));
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }

        await blocking.RollbackAsync();
        await tombstone;

        attempts.Count.ShouldBe(2);
        (await LiveContentsAsync(store, workspace)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A commit update-locks only the cited sources of its own collection (D27): a source of another pair's collection is
    /// dropped as unsupported without being locked, so a writer holding that row never stalls the commit.
    /// </summary>
    [Fact]
    public async Task CommitDoesNotLockACitedSourceOfAnotherCollection()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, session) = await ArrangeSessionAsync(store);
        var kept = (await SeedAsync(store, workspace, session, "kept"))["kept"];
        await AppendFromBobAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(
            derivation,
            new DerivationChanges(workspace, [new NewConclusion(Bob, Bob, session, ConclusionLevel.Explicit, "self", null, [], null)], [], []),
            Ct);
        var foreign = (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct))
            .Items.Single(c => c.Content == "self").PublicId;
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var dream = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(dream, Gates, Ct)).Ended.ShouldBeNull();
        await using var blocker = await OpenAsync();
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync();
        await ExecuteAsync(
            blocker,
            blocking,
            """
            DECLARE @id bigint = (SELECT c.Id FROM dbo.Conclusions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
                                  WHERE w.Name = @workspace AND c.PublicId = @publicId);
            SELECT Id FROM dbo.Conclusions WITH (XLOCK, ROWLOCK, INDEX(1), FORCESEEK) WHERE Id = @id;
            """,
            ("@workspace", workspace),
            ("@publicId", foreign));

        var commit = Task.Run(() => store.Dreams.CommitAsync(
            dream,
            Omni(workspace, DreamTrigger.Manual),
            new DreamCommit([Inferred("deduced", ConclusionLevel.Deductive, kept, foreign)], [], null, null, DreamPhase.Induction, [], Complete: true),
            Ct));
        var finished = await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(15))) == commit;
        await blocking.RollbackAsync();

        finished.ShouldBeTrue("The commit waited on a source of another collection.");
        var result = await commit;
        (result.Created, result.Dropped).ShouldBe((0, 1));
        (await LiveContentsAsync(store, workspace)).ShouldBe(["kept", "self"], ignoreOrder: true);
    }

    // ---------------------------------------------------------------- session purge and workspace deletion (D26, D28)

    /// <summary>
    /// A session purge step that tombstones conclusions enqueues its pair's delayed card refresh; a workspace deletion
    /// accepted afterwards removes it with the workspace's pending work.
    /// </summary>
    [Fact]
    public async Task PurgeStepThenAcceptance()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, lease, target) = await ArrangeSessionJobAsync(store);

        await store.Deletion.PurgeBatchAsync(lease, target, 500, Ct);
        (await RefreshIdsAsync(workspace)).ShouldHaveSingleItem();
        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        (await RefreshIdsAsync(workspace)).ShouldHaveSingleItem();

        await PurgeWorkspaceAsync(store, workspace);
        (await RefreshIdsAsync(workspace)).ShouldBeEmpty();
    }

    /// <summary>A session purge step under an accepted workspace deletion enqueues nothing and does not fail (D28).</summary>
    [Fact]
    public async Task AcceptanceThenPurgeStep()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, lease, target) = await ArrangeSessionJobAsync(store);

        await store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct);
        await store.Deletion.PurgeBatchAsync(lease, target, 500, Ct);

        (await RefreshIdsAsync(workspace)).ShouldBeEmpty();
        (await UnsupportedLiveCountAsync(workspace)).ShouldBe(0);
    }

    /// <summary>
    /// The session purge step and the workspace deletion acceptance serialize on the workspace row: a pending refresh exists
    /// only when the step committed first (its item precedes the workspace job's), and none survives the workspace purge.
    /// </summary>
    [Fact]
    public async Task ConcurrentSessionPurgeAndWorkspaceAcceptanceRace()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var (workspace, lease, target) = await ArrangeSessionJobAsync(store);

            var step = Task.Run(() => store.Deletion.PurgeBatchAsync(lease, target, 500, Ct));
            var acceptance = Task.Run(() => store.Deletion.BeginDeleteWorkspaceAsync(workspace, Ct));
            await Task.WhenAll(step, acceptance);

            var jobId = (await acceptance).JobId;
            (await RefreshIdsAsync(workspace)).ShouldAllBe(id => id < jobId, $"iteration {iteration}");
            (await RefreshIdsAsync(workspace)).Count.ShouldBeLessThanOrEqualTo(1, $"iteration {iteration}");
            (await UnsupportedLiveCountAsync(workspace)).ShouldBe(0, $"iteration {iteration}");

            await PurgeWorkspaceAsync(store, workspace);
            (await RefreshIdsAsync(workspace)).ShouldBeEmpty($"iteration {iteration}");
        }
    }

    /// <summary>
    /// A manual rebuild of the pair races the purge step that enqueues the pair's deletion refresh. The step takes the unit's
    /// application lock only after its conclusions and before any work item row, and runs no work item step in a batch that
    /// removed conclusions; the producer takes the lock before the unit's rows and touches no conclusion. Neither runs a
    /// retry, so a deadlock would surface as error 1205. Either order leaves one pending manual rebuild, due now.
    /// </summary>
    [Fact]
    public async Task PurgeStepAndProducerLockNeverDeadlockUnretried()
    {
        var store = Database.CreateStore(new FakeTimeProvider(Start));
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            await Database.ResetQueueAsync();
            var (workspace, lease, target) = await ArrangeSessionJobAsync(store);

            var step = Task.Run(() => store.Deletion.PurgeBatchAsync(lease, target, 500, Ct));
            var schedule = Task.Run(() => ScheduleOnceAsync(workspace));
            await Task.WhenAll(step, schedule);

            (await schedule).ShouldBeOneOf(DreamScheduleResult.Scheduled, DreamScheduleResult.Promoted);
            var item = (await ItemsAsync(workspace)).ShouldHaveSingleItem($"iteration {iteration}");
            (item.State, item.Started, item.Trigger, item.Rebuild, item.AvailableAt)
                .ShouldBe((DreamItemState.Open, false, DreamTrigger.Manual, true, Start), $"iteration {iteration}");
        }
    }
    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A session of alice and bob with one explicit conclusion and a deduction of the pair citing only it, the session's
    /// deletion accepted and its job leased past its cancel step: its next purge step tombstones the deduction.
    /// </summary>
    private static async Task<(string Workspace, WorkLease Lease, DeletionTarget Target)> ArrangeSessionJobAsync(SqlMemoryStore store)
    {
        var (workspace, session) = await ArrangeSessionAsync(store);
        var told = (await store.Conclusions.InsertAsync(workspace, [Told("told", session)], Ct)).Single();
        await store.Conclusions.InsertAsync(workspace, [Inferred("deduced", ConclusionLevel.Deductive, told.PublicId)], Ct);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);
        await store.Deletion.CancelOtherWorkAsync(lease, target, Ct);
        return (workspace, lease, target);
    }

    /// <summary>Runs the workspace's deletion job up to (not including) its removal, fencing any session job still running.</summary>
    private static async Task PurgeWorkspaceAsync(SqlMemoryStore store, string workspace)
    {
        var lease = (await AcquireAsync(store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Workspace(workspace);
        lease.WorkUnitKey.ShouldBe(target.WorkUnitKey);
        await store.Deletion.CancelOtherWorkAsync(lease, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(lease, target, 500, Ct))
        {
        }
    }

    /// <summary>The ids of the workspace's open card refresh items of (alice, bob), read straight from the table.</summary>
    private async Task<IReadOnlyList<long>> RefreshIdsAsync(string workspace)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            "SELECT Id FROM dbo.WorkItems WHERE WorkUnitKey = @key AND Status IN (0, 1) ORDER BY Id", connection);
        command.Parameters.AddWithValue("@key", RefreshKey(workspace, Alice, Bob));
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }
    private async Task ShouldKeepTheManualRequestAsync(string workspace, DreamScheduleResult scheduled, DreamBegin begun)
    {
        var items = await ItemsAsync(workspace);
        if (begun.Ended is null)
        {
            scheduled.ShouldBe(DreamScheduleResult.Promoted);
            var item = items.ShouldHaveSingleItem();
            item.Started.ShouldBeTrue();
            item.Trigger.ShouldBe(DreamTrigger.Manual);
            begun.Request.Trigger.ShouldBe(DreamTrigger.Manual);
            return;
        }

        begun.Ended.ShouldBe(DreamOutcome.Cancelled);
        scheduled.ShouldBe(DreamScheduleResult.Scheduled);
        items.Count(item => item is { State: DreamItemState.Open, Started: false, Trigger: DreamTrigger.Manual }).ShouldBe(1);
    }

    /// <summary>A workspace with one session whose members are alice (observing others) and bob.</summary>
    private static async Task<string> ArrangeAsync(SqlMemoryStore store) => (await ArrangeSessionAsync(store)).Workspace;

    private static async Task<(string Workspace, string Session)> ArrangeSessionAsync(SqlMemoryStore store)
    {
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(
            workspace,
            session,
            null,
            null,
            new Dictionary<string, SessionPeerConfig> { [Alice] = new(ObserveOthers: true), [Bob] = new() },
            Ct);
        return (workspace, session);
    }

    /// <summary>A workspace with peers alice and bob and no session, so its deletion can be accepted.</summary>
    private static async Task<string> ArrangeWithoutSessionsAsync(SqlMemoryStore store)
    {
        var workspace = Unique("ws");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, Alice, null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, Bob, null, null, Ct);
        return workspace;
    }

    /// <summary>
    /// Two seeded explicit conclusions; a begun manual dream whose commit tombstones one and deduces from the other; and a
    /// leased derivation of a new message from bob.
    /// </summary>
    private static async Task<(string Workspace, string Session, RaceSeeds Seeds)> ArrangeRaceAsync(SqlMemoryStore store)
    {
        var (workspace, session) = await ArrangeSessionAsync(store);
        var seeded = await SeedAsync(store, workspace, session, "kept", "dropped");
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var dream = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(dream, Gates, Ct)).Ended.ShouldBeNull();
        await AppendFromBobAsync(store, workspace, session);
        var derivation = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        var commit = new DreamCommit(
            [Inferred("deduced", ConclusionLevel.Deductive, seeded["kept"])], [new(seeded["dropped"], seeded["kept"], "dropped")], null, null, DreamPhase.Induction, [], Complete: true);
        return (workspace, session, new RaceSeeds(dream, derivation, commit));
    }

    /// <summary>One seeded explicit source and a begun manual dream.</summary>
    private static async Task<(string Workspace, string Source, WorkLease Lease)> ArrangePurgeRaceAsync(SqlMemoryStore store)
    {
        var (workspace, session) = await ArrangeSessionAsync(store);
        var source = (await SeedAsync(store, workspace, session, "source"))["source"];
        await store.Dreams.ScheduleAsync(Omni(workspace, DreamTrigger.Manual), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        return (workspace, source, lease);
    }

    private static DreamCommit OverSource(string source) =>
        new([Inferred("over source", ConclusionLevel.Deductive, source)], [], null, null, DreamPhase.Induction, [], Complete: true);

    /// <summary>
    /// A begun manual card refresh of alice's card of bob, and behind it a delayed deletion successor (the unit's second open
    /// item); returns the refresh's lease and the successor's id.
    /// </summary>
    private async Task<(WorkLease Lease, long Successor)> ArrangeStartedRefreshWithSuccessorAsync(SqlMemoryStore store, string workspace)
    {
        await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Manual, rebuild: false), Start, Ct);
        var lease = await LeaseDreamAsync(store);
        (await store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        (await store.Dreams.ScheduleAsync(Refresh(workspace, DreamTrigger.Deletion, rebuild: false), Start + DreamDefaults.DeletionRefreshDelay, Ct))
            .ShouldBe(DreamScheduleResult.Scheduled);
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand("SELECT MAX(Id) FROM dbo.WorkItems WHERE WorkUnitKey = @key", connection);
        command.Parameters.AddWithValue("@key", RefreshKey(workspace, Alice, Bob));
        return (lease, (long)(await command.ExecuteScalarAsync())!);
    }

    private static DreamRequest Refresh(string workspace, DreamTrigger trigger, bool rebuild) =>
        new(workspace, DreamType.CardRefresh, Alice, Bob, rebuild, null, trigger);

    private static DreamRequest ManualRebuild(string workspace) => Refresh(workspace, DreamTrigger.Manual, rebuild: true);

    /// <summary>
    /// One producer attempt of a manual rebuild in its own transaction, with no deadlock retry, so a deadlock victim surfaces
    /// as error 1205.
    /// </summary>
    private async Task<DreamScheduleResult> ScheduleOnceAsync(string workspace)
    {
        await using var db = Context();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspace, Ct);
        var result = await DreamEnqueue.ScheduleAdmittedAsync(db, workspaceId, ManualRebuild(workspace), sessionId: null, Start, Start, Ct);
        await transaction.CommitAsync(Ct);
        return result;
    }

    /// <summary>
    /// The manual rebuild promoted the successor (made manual, rebuilding and due now) beside the untouched started refresh,
    /// and the unit is leased: by the raced claim, or by a retry when that claim passed over a row the producer held.
    /// </summary>
    private async Task ShouldPromoteAndLeaseAsync(SqlMemoryStore store, string workspace, DreamScheduleResult scheduled, WorkLease? claimed, string because)
    {
        scheduled.ShouldBe(DreamScheduleResult.Promoted, because);
        var lease = claimed ?? await AcquireAsync(store, WorkTaskType.Dream);
        lease.ShouldNotBeNull(because).WorkUnitKey.ShouldBe(RefreshKey(workspace, Alice, Bob), because);
        var items = await ItemsAsync(workspace);
        items.Count.ShouldBe(2, because);
        (items[0].Started, items[0].Trigger, items[0].Rebuild).ShouldBe((true, DreamTrigger.Manual, false), because);
        (items[1].Started, items[1].Trigger, items[1].Rebuild, items[1].AvailableAt).ShouldBe((false, DreamTrigger.Manual, true, Start), because);
    }

    /// <summary>What a purge step does to a source (Task 2's caller): tombstone it, then run the cascade, in one transaction.</summary>
    private async Task PurgeSourceAsync(string workspace, string source)
    {
        await using var db = Context();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
        var workspaceId = await Lookups.RequireWorkspaceIdAsync(db, workspace, Ct);
        var ids = await db.Database
            .SqlQueryRaw<long>(
                """
                UPDATE dbo.Conclusions SET DeletedAt = @now
                OUTPUT inserted.Id AS [Value]
                WHERE WorkspaceId = @workspace AND PublicId = @publicId AND DATALENGTH(PublicId) = DATALENGTH(@publicId) AND DeletedAt IS NULL
                """,
                SqlParameters.Time("@now", Start),
                SqlParameters.Long("@workspace", workspaceId),
                SqlParameters.Text("@publicId", source))
            .ToListAsync(Ct);
        await ConclusionSupportCascade.RunAsync(db, workspaceId, ids, Start, Ct);
        await transaction.CommitAsync(Ct);
    }

    /// <summary>Live conclusions of the workspace that cite sources, none of them live.</summary>
    private async Task<int> UnsupportedLiveCountAsync(string workspace)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*) FROM dbo.Conclusions AS d JOIN dbo.Workspaces AS w ON w.Id = d.WorkspaceId
            WHERE w.Name = @workspace AND d.DeletedAt IS NULL
              AND EXISTS (SELECT 1 FROM dbo.ConclusionSources AS s WHERE s.DerivedId = d.Id)
              AND NOT EXISTS (SELECT 1 FROM dbo.ConclusionSources AS s JOIN dbo.Conclusions AS c ON c.Id = s.SourceId
                              WHERE s.DerivedId = d.Id AND c.DeletedAt IS NULL)
            """,
            connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<IReadOnlyList<string>> LiveContentsAsync(SqlMemoryStore store, string workspace) =>
        [.. (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct))
            .Items.Select(c => c.Content)];

    /// <summary>Derives one explicit conclusion of (alice, bob) per content, returning their ids by content.</summary>
    private static async Task<Dictionary<string, string>> SeedAsync(SqlMemoryStore store, string workspace, string session, params string[] contents)
    {
        await AppendFromBobAsync(store, workspace, session);
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(
            lease, new DerivationChanges(workspace, [.. contents.Select(content => Told(content, session))], [], []), Ct);
        var live = await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(Size: PageRequest.MaxSize), Ct);
        return live.Items.Where(c => contents.Contains(c.Content)).ToDictionary(c => c.Content, c => c.PublicId);
    }

    private static Task<IReadOnlyList<MessageRecord>> AppendFromBobAsync(SqlMemoryStore store, string workspace, string session) =>
        store.Messages.AppendAsync(workspace, session, [new NewMessage(Bob, "news", 5, null, null)], null, [DeriveIntent.Derive], Ct);

    private static NewConclusion Told(string content, string session) =>
        new(Alice, Bob, session, ConclusionLevel.Explicit, content, null, [], null);

    private static NewConclusion Inferred(string content, ConclusionLevel level, params string[] sources) =>
        new(Alice, Bob, null, level, content, null, sources, null);

    private static DreamCommit Finish() => new([], [], null, null, DreamPhase.Induction, [], Complete: true);

    private static DreamRequest Omni(string workspace, DreamTrigger trigger) => new(workspace, DreamType.Omni, Alice, Bob, false, null, trigger);

    private static string OmniKey(string workspace) => WorkUnitKeys.Dream(DreamType.Omni, workspace, Alice, Bob);

    private static string RefreshKey(string workspace, string observer, string observed) =>
        WorkUnitKeys.Dream(DreamType.CardRefresh, workspace, observer, observed);

    /// <summary>Deletion refreshes of both pairs, the later key first.</summary>
    private static DreamRequest[] DeletionRefreshes(string workspace) =>
    [
        new(workspace, DreamType.CardRefresh, Bob, Alice, false, null, DreamTrigger.Deletion),
        new(workspace, DreamType.CardRefresh, Alice, Bob, false, null, DreamTrigger.Deletion),
    ];

    private async Task<IReadOnlyList<DreamItemSnapshot>> ItemsAsync(string workspace) =>
        [.. (await Database.ReadDreamItemsAsync()).Where(item => item.WorkUnitKey.Contains($":{workspace}:", StringComparison.Ordinal))];

    private static async Task<WorkLease> LeaseDreamAsync(SqlMemoryStore store) =>
        (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();

    private static Task<WorkLease?> AcquireAsync(SqlMemoryStore store, WorkTaskType type) =>
        store.WorkQueue.TryAcquireAsync(
            "worker-1", new Dictionary<WorkTaskType, WorkBatchPolicy> { [type] = WorkBatchPolicy.Immediate }, Lease, Ct);

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    /// <summary>A plain store, and one over the same database whose deletion acceptance pauses at <paramref name="pause"/>.</summary>
    private (SqlMemoryStore Store, SqlMemoryStore Paused) Stores(Pause pause)
    {
        var clock = new FakeTimeProvider(Start);
        var options = new SqlServerOptions { ConnectionString = Database.ConnectionString, BeforeLifecycleTransition = pause.WaitAsync };
        return (Database.CreateStore(clock), SqlTestDatabase.CreateStore(options, Database.Gate, clock));
    }

    private NachosDbContext Context() =>
        new(new DbContextOptionsBuilder<NachosDbContext>().UseSqlServer(Database.ConnectionString).Options);

    /// <summary>Takes the unit's exclusive, transaction-owned application lock as a producer would; returns the result code.</summary>
    private static async Task<int> GetAppLockAsync(SqlConnection connection, SqlTransaction transaction, string workUnitKey)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
            SELECT @result;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@resource", DreamEnqueue.LockResource(workUnitKey));
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>1 when this transaction could take the unit's exclusive application lock now, 0 when another holds it.</summary>
    private static async Task<int> TestAppLockAsync(SqlConnection connection, SqlTransaction transaction, string workUnitKey)
    {
        await using var command = new SqlCommand("SELECT APPLOCK_TEST('public', @resource, 'Exclusive', 'Transaction');", connection, transaction);
        command.Parameters.AddWithValue("@resource", DreamEnqueue.LockResource(workUnitKey));
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<int> SessionIdAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SELECT CAST(@@SPID AS int);", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Waits until a session that <paramref name="matches"/> waits for the application lock <paramref name="resource"/>.</summary>
    private async Task WaitForAppLockWaiterAsync(string resource, Func<int, bool> matches)
    {
        await using var connection = await OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using var command = new SqlCommand(
                """
                SELECT request_session_id FROM sys.dm_tran_locks
                WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_description LIKE N'%' + @resource + N'%'
                """,
                connection);
            command.Parameters.AddWithValue("@resource", resource[..ResourcePrefixLength]);
            var sessions = new List<int>();
            await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
            {
                while (await reader.ReadAsync(timeout.Token))
                {
                    sessions.Add(reader.GetInt32(0));
                }
            }

            if (sessions.Any(matches))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> requests in this database wait on a lock. The database is this class's
    /// own, and its tests do not run in parallel.
    /// </summary>
    private async Task WaitForLockWaitersAsync(int count)
    {
        await using var connection = await OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using var command = new SqlCommand(
                "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND wait_type LIKE N'LCK[_]M[_]%'", connection);
            if ((int)(await command.ExecuteScalarAsync(timeout.Token))! >= count)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    /// <summary>
    /// The session waiting, behind <paramref name="blocker"/>, for a row lock (a key, page or heap row) of
    /// <paramref name="table"/> in this database.
    /// </summary>
    private async Task<int> WaitForRowLockWaiterAsync(string table, int blocker)
    {
        await using var connection = await OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using var command = new SqlCommand(
                """
                SELECT TOP (1) l.request_session_id FROM sys.dm_tran_locks AS l
                JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id
                WHERE l.resource_database_id = DB_ID() AND l.request_status = N'WAIT' AND l.resource_type IN (N'KEY', N'PAGE', N'RID')
                  AND p.object_id = OBJECT_ID(N'dbo.' + @table)
                  AND EXISTS (SELECT 1 FROM sys.dm_os_waiting_tasks AS w WHERE w.session_id = l.request_session_id AND w.blocking_session_id = @blocker)
                """,
                connection);
            command.Parameters.AddWithValue("@table", table);
            command.Parameters.AddWithValue("@blocker", blocker);
            if (await command.ExecuteScalarAsync(timeout.Token) is int session)
            {
                return session;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    /// <summary>The row locks (keys, pages, heap rows) <paramref name="session"/> holds in this database, as <c>Table.Index</c>.</summary>
    private async Task<IReadOnlyList<string>> HeldRowLocksAsync(int session)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT DISTINCT OBJECT_NAME(p.object_id) + N'.' + COALESCE(i.name, N'HEAP') FROM sys.dm_tran_locks AS l
            JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id
            JOIN sys.indexes AS i ON i.object_id = p.object_id AND i.index_id = p.index_id
            WHERE l.resource_database_id = DB_ID() AND l.request_session_id = @session AND l.request_status = N'GRANT'
              AND l.resource_type IN (N'KEY', N'PAGE', N'RID')
            """,
            connection);
        command.Parameters.AddWithValue("@session", session);
        var locks = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            locks.Add(reader.GetString(0));
        }

        return locks;
    }

    private async Task<string> ReadWaitingStatementAsync(int session)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT SUBSTRING(t.text, r.statement_start_offset / 2 + 1,
                (CASE r.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE r.statement_end_offset END
                    - r.statement_start_offset) / 2 + 1)
            FROM sys.dm_exec_requests AS r
            CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS t
            WHERE r.session_id = @session;
            """,
            connection);
        command.Parameters.AddWithValue("@session", session);
        return (await command.ExecuteScalarAsync()).ShouldBeOfType<string>();
    }

    private async Task<IReadOnlyList<RowLock>> ReadCollectionLockTraceAsync(int blocker, int waiter)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT l.request_session_id, l.request_status, l.request_mode, l.resource_type,
                   OBJECT_NAME(p.object_id), p.index_id, l.resource_description
            FROM sys.dm_tran_locks AS l
            JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.resource_database_id = DB_ID() AND l.request_session_id IN (@blocker, @waiter)
              AND l.resource_type IN (N'KEY', N'PAGE', N'RID')
            ORDER BY l.request_session_id, p.object_id, p.index_id, l.resource_description;
            """,
            connection);
        command.Parameters.AddWithValue("@blocker", blocker);
        command.Parameters.AddWithValue("@waiter", waiter);
        var locks = new List<RowLock>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var rowLock = new RowLock(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetString(6).TrimEnd());
            locks.Add(rowLock);
            output.WriteLine(rowLock.ToString());
        }

        return locks;
    }

    private sealed record RowLock(int Session, string Status, string Mode, string Type, string Table, int IndexId, string Resource);

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql, params (string Name, string Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private sealed record RaceSeeds(WorkLease Dream, WorkLease Derivation, DreamCommit Commit);

    /// <summary>Records every log entry whose exception is a deadlock victim (a claim logs one and skips the unit).</summary>
    private sealed class DeadlockLog : ILogger<SqlMemoryStore>
    {
        private readonly ConcurrentQueue<string> _deadlocks = new();

        public IReadOnlyCollection<string> Deadlocks => _deadlocks;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null && SqlErrors.IsDeadlockVictim(exception))
            {
                _deadlocks.Enqueue(formatter(state, exception));
            }
        }
    }

    /// <summary>A one-shot pause: the first caller of <see cref="WaitAsync"/> signals <see cref="Reached"/> and waits for <see cref="Release"/>.</summary>
    private sealed class Pause
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public async Task WaitAsync(CancellationToken ct)
        {
            if (_reached.TrySetResult())
            {
                await _released.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            }
        }

        public void Release() => _released.TrySetResult();
    }
}
