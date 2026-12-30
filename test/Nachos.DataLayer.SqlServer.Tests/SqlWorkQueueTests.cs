using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Filtering;
using Nachos.DataLayer.SqlServer.Filtering;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.DataLayer.InMemory;
using Nachos.Testing;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// SQL-specific guarantees of the fenced queue and the transactional enqueue, under real concurrency with read committed
/// snapshot ON: one owner per unit, a single winner of an expiry race, no deadlocks between the writers' lock orders,
/// enqueue atomic with the append, and vector ranking identical to the in-memory provider's.
/// </summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlWorkQueueTests(SqlServerFixture fixture)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> Immediate =
        new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = WorkBatchPolicy.Immediate };

    private static readonly IReadOnlyDictionary<WorkTaskType, WorkBatchPolicy> Batching =
        new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Representation] = new(0, TimeSpan.Zero, 1000) };

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private async Task<SqlTestDatabase> DatabaseAsync()
    {
        var database = await SqlTestDatabase.GetAsync(fixture, "m2-queue-sql");
        await database.ResetQueueAsync();
        return database;
    }

    private static async Task<T[]> RunConcurrentlyAsync<T>(int count, Func<int, Task<T>> operation)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count)
            .Select(i => Task.Run(async () =>
            {
                await gate.Task;
                return await operation(i);
            }))
            .ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private static async Task<int> CountAsync(SqlTestDatabase database, string sql, string value = "")
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@value", value);
        return (int)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static Task<int> LeaseRowsAsync(SqlTestDatabase database, string keyPart) =>
        CountAsync(database, "SELECT COUNT(*) FROM dbo.WorkUnitLeases WHERE CHARINDEX(@value, WorkUnitKey) > 0", keyPart);

    [Fact]
    public async Task AnEndedLease_LeavesNoRow_AndTheNextTokenIsStillGreater()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var key = Unique("unit");
        var last = 0L;
        foreach (var end in new Func<WorkLease, Task>[]
        {
            lease => store.WorkQueue.CompleteAsync(lease, Ct),
            lease => store.WorkQueue.ReleaseAsync(lease, TimeSpan.Zero, Ct),
            lease => store.WorkQueue.FailAsync(lease, "failed", TimeSpan.Zero, 5, Ct),
        })
        {
            var lease = (await store.WorkQueue.TryLeaseAsync(key, "w", TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();
            lease.FencingToken.ShouldBeGreaterThan(last);
            last = lease.FencingToken;

            await end(lease);

            (await LeaseRowsAsync(database, key)).ShouldBe(0);
            await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.RenewAsync(lease, TimeSpan.FromMinutes(5), Ct));
        }
    }

    [Fact]
    public async Task ARowLeftByAnEarlierBuild_GetsATokenAboveItsOwnCount()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var key = Unique("unit");
        const long Counted = 1_000_000_000;
        await CountAsync(database, $"""
            INSERT dbo.WorkUnitLeases (WorkUnitKey, Owner, ExpiresAt, FencingToken)
            VALUES (@value, N'old', '2000-01-01', {Counted});
            SELECT @@ROWCOUNT;
            """, key);

        var lease = (await store.WorkQueue.TryLeaseAsync(key, "w", TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();

        lease.FencingToken.ShouldBeGreaterThan(Counted);
    }

    [Fact]
    public async Task ADeletedSession_LeavesNoLeaseRowWithItsName()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var (workspace, session) = await ArrangeAsync(store);
        await AppendAsync(store, workspace, session, "bob");
        var held = (await store.WorkQueue.TryAcquireAsync("w", Immediate, TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();
        (await LeaseRowsAsync(database, workspace)).ShouldBe(1);
        await store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);
        var job = (await store.WorkQueue.TryAcquireAsync("w",
            new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Deletion] = WorkBatchPolicy.Immediate },
            TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();
        var target = DeletionTarget.Session(workspace, session);

        await store.Deletion.CancelOtherWorkAsync(job, target, Ct);
        while (await store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }

        await store.Deletion.RemoveAsync(job, target, Ct);

        (await LeaseRowsAsync(database, workspace)).ShouldBe(0);
        await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.RenewAsync(held, TimeSpan.FromMinutes(5), Ct));
    }

    [Fact]
    public async Task Pruning_RemovesLeaseRowsADayPastExpiry_AndSpentTokens()
    {
        var database = await DatabaseAsync();
        var clock = new FakeTimeProvider(Start);
        var store = database.CreateStore(clock);
        var abandoned = Unique("unit");
        var recent = Unique("unit");
        var first = (await store.WorkQueue.TryLeaseAsync(abandoned, "w", TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();
        clock.Advance(TimeSpan.FromHours(2));
        var expired = (await store.WorkQueue.TryLeaseAsync(recent, "w", TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull();
        clock.Advance(TimeSpan.FromHours(23));

        await store.WorkQueue.PruneSucceededAsync(TimeSpan.FromDays(7), Ct);

        (await LeaseRowsAsync(database, abandoned)).ShouldBe(0);
        (await LeaseRowsAsync(database, recent)).ShouldBe(1);
        (await CountAsync(database, "SELECT COUNT(*) FROM dbo.FencingTokens")).ShouldBe(0);
        await store.WorkQueue.RenewAsync(expired, TimeSpan.FromMinutes(5), Ct);
        (await store.WorkQueue.TryLeaseAsync(abandoned, "w", TimeSpan.FromMinutes(5), Ct)).ShouldNotBeNull()
            .FencingToken.ShouldBeGreaterThan(first.FencingToken);
    }

    private static async Task<(string Workspace, string Session)> ArrangeAsync(SqlMemoryStore store)
    {
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        return (workspace, session);
    }

    private static Task<IReadOnlyList<MessageRecord>> AppendAsync(SqlMemoryStore store, string workspace, string session, string sender, int count = 1) =>
        store.Messages.AppendAsync(
            workspace,
            session,
            [.. Enumerable.Range(0, count).Select(i => new NewMessage(sender, $"{sender} says {i}", 3, null, null))],
            null,
            [.. Enumerable.Repeat(DeriveIntent.Derive, count)],
            Ct);

    /// <summary>One self-observed conclusion per claimed item, so a double commit would show as a duplicate row.</summary>
    private static DerivationChanges OneConclusionPerItem(string workspace, WorkLease lease) =>
        new(
            workspace,
            [
                .. lease.Items.Select(item =>
                {
                    var sender = item.WorkUnitKey[(item.WorkUnitKey.LastIndexOf(':') + 1)..];
                    return new NewConclusion(sender, sender, item.SessionName, ConclusionLevel.Explicit, $"item {item.Id}", null, [], null);
                }),
            ],
            [],
            []);

    private static async Task<T> ScalarAsync<T>(SqlTestDatabase database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    // ---------------------------------------------------------------- one owner per unit

    [Fact]
    public async Task ConcurrentClaimers_NeverShareAUnit()
    {
        var database = await DatabaseAsync();
        (await ScalarAsync<bool>(database, "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()")).ShouldBeTrue();
        var store = database.CreateStore(TimeProvider.System);
        var (workspace, session) = await ArrangeAsync(store);
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);

        // 12 units (6 senders in 2 sessions) of 3 items each.
        var total = 0;
        foreach (var target in new[] { session, other })
        {
            for (var sender = 0; sender < 6; sender++)
            {
                total += (await AppendAsync(store, workspace, target, $"peer{sender}", count: 3)).Count;
            }
        }

        var committed = new ConcurrentBag<long>();
        var acquisitions = new ConcurrentBag<(string Unit, long Token)>();
        var lost = 0;
        var deadline = DateTime.UtcNow.AddMinutes(2);
        await RunConcurrentlyAsync(16, async claimer =>
        {
            var random = new Random(claimer);
            var leases = 0;
            while (committed.Count < total && DateTime.UtcNow < deadline)
            {
                var lease = await store.WorkQueue.TryAcquireAsync($"claimer-{claimer}", Immediate, TimeSpan.FromSeconds(1), Ct);
                if (lease is null)
                {
                    await Task.Delay(5, Ct);
                    continue;
                }

                acquisitions.Add((lease.WorkUnitKey, lease.FencingToken));

                // Half the claimers outlive the expiry of their first lease, and every fourth lease after that does, so
                // other claimers reclaim units while they are still being worked. A 1 s lease leaves the others ample
                // time to commit on a loaded machine.
                var outlivesLease = leases++ == 0 ? claimer % 2 == 0 : random.Next(4) == 0;
                await Task.Delay(outlivesLease ? 1500 : random.Next(20), Ct);
                try
                {
                    await store.Conclusions.CommitDerivationAsync(lease, OneConclusionPerItem(workspace, lease), Ct);
                    foreach (var item in lease.Items)
                    {
                        committed.Add(item.Id);
                    }
                }
                catch (LeaseLostException)
                {
                    Interlocked.Increment(ref lost);
                }
            }

            return 0;
        });

        // Every item was committed exactly once: a stale owner never wrote after a reclaim.
        committed.Count.ShouldBe(total);
        committed.Distinct().Count().ShouldBe(total);
        (await ScalarAsync<int>(database, "SELECT COUNT(*) FROM dbo.Conclusions c JOIN dbo.Workspaces w ON w.Id = c.WorkspaceId WHERE w.Name = @w", ("@w", workspace)))
            .ShouldBe(total);
        (await ScalarAsync<int>(database, "SELECT COUNT(DISTINCT c.Content) FROM dbo.Conclusions c JOIN dbo.Workspaces w ON w.Id = c.WorkspaceId WHERE w.Name = @w", ("@w", workspace)))
            .ShouldBe(total);
        (await ScalarAsync<int>(database, "SELECT COUNT(*) FROM dbo.WorkItems WHERE Status <> 2")).ShouldBe(0);

        // No two leases on a unit ever shared a token, and reclaims really happened.
        acquisitions.GroupBy(a => a.Unit).ShouldAllBe(unit => unit.Select(a => a.Token).Distinct().Count() == unit.Count());
        acquisitions.GroupBy(a => a.Unit).ShouldContain(unit => unit.Count() > 1);
        lost.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task ExpiryReclaimRace_SingleWinner()
    {
        var database = await DatabaseAsync();
        var clock = new FakeTimeProvider(Start);
        var store = database.CreateStore(clock);
        var (workspace, session) = await ArrangeAsync(store);
        await AppendAsync(store, workspace, session, "bob");

        var expired = (await store.WorkQueue.TryAcquireAsync("first", Immediate, TimeSpan.FromMinutes(1), Ct)).ShouldNotBeNull();
        var singleton = (await store.WorkQueue.TryLeaseAsync(WorkUnitKeys.Reconciler, "first", TimeSpan.FromMinutes(1), Ct)).ShouldNotBeNull();
        clock.Advance(TimeSpan.FromMinutes(2));

        var claims = await RunConcurrentlyAsync(16, i => database.CreateStore(clock).WorkQueue.TryAcquireAsync($"c{i}", Immediate, TimeSpan.FromMinutes(1), Ct));
        var winner = claims.OfType<WorkLease>().ShouldHaveSingleItem();
        winner.WorkUnitKey.ShouldBe(expired.WorkUnitKey);
        winner.FencingToken.ShouldBeGreaterThan(expired.FencingToken);
        winner.Items.ShouldHaveSingleItem().Attempts.ShouldBe(2);
        await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.CompleteAsync(expired, Ct));

        var leases = await RunConcurrentlyAsync(16, i => database.CreateStore(clock).WorkQueue.TryLeaseAsync(WorkUnitKeys.Reconciler, $"c{i}", TimeSpan.FromMinutes(1), Ct));
        leases.OfType<WorkLease>().ShouldHaveSingleItem().FencingToken.ShouldBeGreaterThan(singleton.FencingToken);
        await Should.ThrowAsync<LeaseLostException>(() => store.WorkQueue.RenewAsync(singleton, TimeSpan.FromMinutes(1), Ct));

        await store.WorkQueue.CompleteAsync(winner, Ct);
        (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct)).Totals.ShouldBe(new QueueCounts(0, 0, 1, 0));
    }

    // ---------------------------------------------------------------- lock order

    /// <summary>
    /// Appenders (session, messages, work items), claimers (work items, leases) and committers (lease, work items,
    /// collections, conclusions, with corroborations of shared rows in arbitrary id order) run together. A deadlock in an
    /// append or a commit fails the run with error 1205; a claim that loses one is skipped (and logged), so the server's
    /// deadlock counter is read before and after and must not move. Nothing expires, so no lease may be lost either.
    /// </summary>
    [Fact]
    public async Task ParallelWorkers_NoDeadlock()
    {
        var database = await DatabaseAsync();
        var deadlocksBefore = await DeadlockCountAsync(database);
        var store = database.CreateStore(TimeProvider.System);
        var (workspace, session) = await ArrangeAsync(store);
        var sessions = new[] { session, Unique("sess"), Unique("sess") };
        foreach (var name in sessions.Skip(1))
        {
            await store.Sessions.GetOrCreateAsync(workspace, name, null, null, null, Ct);
        }

        var senders = new[] { "alice", "bob", "carol" };
        foreach (var sender in senders)
        {
            await store.Peers.GetOrCreateAsync(workspace, sender, null, null, Ct);
        }

        // A shared pool of conclusions that every committer corroborates, in random order.
        var shared = await store.Conclusions.InsertAsync(
            workspace,
            [.. senders.SelectMany(sender => Enumerable.Range(0, 4).Select(i => new NewConclusion(sender, sender, null, ConclusionLevel.Explicit, $"{sender} {i}", null, [], null)))],
            Ct);

        const int Appenders = 6;
        const int AppendsEach = 15;
        var appending = Appenders;
        var completed = 0;
        var failed = 0;
        using var stop = new CancellationTokenSource(RaceDeadline);
        var appendTasks = RunConcurrentlyAsync(Appenders, appender => StopOthersOnFailureAsync(stop, async () =>
        {
            try
            {
                for (var i = 0; i < AppendsEach; i++)
                {
                    await store.Messages.AppendAsync(
                        workspace,
                        sessions[(appender + i) % sessions.Length],
                        [new NewMessage(senders[i % senders.Length], "hi", 2, null, null), new NewMessage(senders[(i + 1) % senders.Length], "hey", 2, null, null)],
                        null,
                        [DeriveIntent.Derive, DeriveIntent.Derive],
                        Ct);
                }
            }
            finally
            {
                Interlocked.Decrement(ref appending);
            }
            return 0;
        }));

        var workerTasks = RunConcurrentlyAsync(8, worker => StopOthersOnFailureAsync(stop, async () =>
        {
            var random = new Random(worker);
            var hasFailed = false;
            while (true)
            {
                var lease = await store.WorkQueue.TryAcquireAsync($"worker-{worker}", Batching, TimeSpan.FromMinutes(1), stop.Token);
                if (lease is null)
                {
                    if (Volatile.Read(ref appending) == 0
                        && (await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct)).Totals.Pending == 0)
                    {
                        return 0;
                    }

                    await Task.Delay(5, stop.Token);
                    continue;
                }

                await store.WorkQueue.RenewAsync(lease, TimeSpan.FromMinutes(1), Ct);
                // Each worker fails its first lease, so failed items are retried among the others.
                if (!hasFailed)
                {
                    hasFailed = true;
                    await store.WorkQueue.FailAsync(lease, "transient", TimeSpan.Zero, 100, Ct);
                    Interlocked.Increment(ref failed);
                    continue;
                }

                var corroborations = shared.OrderBy(_ => random.Next()).Take(5).Select(c => c.PublicId).ToList();
                var replacement = shared[random.Next(shared.Count)];
                await store.Conclusions.CommitDerivationAsync(
                    lease,
                    OneConclusionPerItem(workspace, lease) with
                    {
                        Corroborations = corroborations,
                        Replacements = [new ConclusionReplacement(replacement.PublicId, $"{replacement.Content} (seen)", null)],
                    },
                    Ct);
                Interlocked.Increment(ref completed);
            }
        }));

        await Task.WhenAll(appendTasks, workerTasks);

        var status = await store.WorkQueue.GetStatusAsync(workspace, null, null, null, Ct);
        status.Totals.ShouldBe(new QueueCounts(0, 0, Appenders * AppendsEach * 2, 0));
        completed.ShouldBeGreaterThan(0);
        failed.ShouldBeGreaterThan(0);
        (await DeadlockCountAsync(database) - deadlocksBefore).ShouldBe(0, "deadlocks during the run");
    }

    /// <summary>
    /// Every lock combination of the deletion write barrier (spec §13.1) at once, on shared sessions of one workspace:
    /// appends and derivation commits (lease, then workspace and session S), membership changes (workspace S, session U),
    /// session updates (workspace S, session X), message metadata updates (workspace and session S), the chunk backfill
    /// (S on several sessions), conclusion inserts naming several sessions, and workspace updates (workspace X). Part-way
    /// through, a spare session that has its own pending work and backfill is accepted for deletion. Every call must
    /// succeed and the server's deadlock counter must not move.
    /// </summary>
    [Fact]
    public async Task ParallelWritersAndDeletion_NoDeadlock()
    {
        var database = await DatabaseAsync();
        var deadlocksBefore = await DeadlockCountAsync(database);
        var store = database.CreateStore(TimeProvider.System);
        var (workspace, first) = await ArrangeAsync(store);
        var sessions = new[] { first, Unique("sess"), Unique("sess") };
        var spare = Unique("spare");
        foreach (var name in sessions.Skip(1).Append(spare))
        {
            await store.Sessions.GetOrCreateAsync(workspace, name, null, null, null, Ct);
        }

        var senders = new[] { "alice", "bob", "carol" };
        foreach (var sender in senders)
        {
            await store.Peers.GetOrCreateAsync(workspace, sender, null, null, Ct);
        }

        // Unchunked messages for the backfill and the metadata updates, and pending work on the spare session.
        var existing = new List<MessageRecord>();
        foreach (var name in sessions.Append(spare))
        {
            existing.AddRange(await store.Messages.AppendAsync(
                workspace, name, [.. Enumerable.Range(0, 4).Select(i => new NewMessage("alice", $"m{i}", 2, null, null))], null, Ct));
        }

        await AppendAsync(store, workspace, spare, "bob", count: 3);
        var shared = existing.Where(message => message.SessionName != spare).ToList();

        const int Appenders = 4;
        const int AppendsEach = 10;
        var appending = Appenders;
        var appended = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(RaceDeadline);
        Task Run(Func<int, Task> loop, int count) =>
            Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() => StopOthersOnFailureAsync(stop, async () =>
            {
                await gate.Task;
                await loop(i);
                return 0;
            }))));

        var appends = Run(
            async appender =>
            {
                try
                {
                    for (var i = 0; i < AppendsEach; i++)
                    {
                        await AppendAsync(store, workspace, sessions[(appender + i) % sessions.Length], senders[i % senders.Length], count: 2);
                        Interlocked.Increment(ref appended);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref appending);
                }
            },
            Appenders);
        var workers = Run(
            async worker =>
            {
                while (true)
                {
                    var lease = await store.WorkQueue.TryAcquireAsync($"worker-{worker}", Batching, TimeSpan.FromMinutes(1), stop.Token);
                    if (lease is null)
                    {
                        if (Volatile.Read(ref appending) == 0 && await OpenRepresentationItemsAsync(database, workspace) == 0)
                        {
                            return;
                        }

                        await Task.Delay(5, stop.Token);
                        continue;
                    }

                    await store.Conclusions.CommitDerivationAsync(lease, OneConclusionPerItem(workspace, lease), Ct);
                }
            },
            4);
        var members = Run(
            async writer =>
            {
                for (var i = 0; i < 10; i++)
                {
                    var session = sessions[(writer + i) % sessions.Length];
                    if (i % 2 == 0)
                    {
                        await store.Sessions.AddPeersAsync(workspace, session, new Dictionary<string, SessionPeerConfig> { [senders[i % 3]] = new() }, Ct);
                    }
                    else
                    {
                        await store.Sessions.SetPeersAsync(workspace, session, senders.ToDictionary(s => s, _ => new SessionPeerConfig()), Ct);
                    }
                }
            },
            2);
        var sessionUpdates = Run(
            async writer =>
            {
                for (var i = 0; i < 10; i++)
                {
                    await store.Sessions.UpdateAsync(workspace, sessions[(writer + i) % sessions.Length], new JsonObject { ["n"] = i }, null, Ct);
                }
            },
            2);
        var metadataUpdates = Run(
            async writer =>
            {
                for (var i = 0; i < 10; i++)
                {
                    var message = shared[(writer * 5 + i) % shared.Count];
                    await store.Messages.UpdateMetadataAsync(workspace, message.SessionName, message.PublicId, new JsonObject { ["n"] = i }, Ct);
                }
            },
            2);
        var backfills = Run(
            async writer =>
            {
                for (var i = 0; i < 5; i++)
                {
                    var batch = (writer % 2 == 0 ? existing : Enumerable.Reverse(existing))
                        .Select(message => new MessageChunk(workspace, message.SessionName, message.PublicId, 0, message.Content))
                        .ToList();
                    await store.Embeddings.AddChunksAsync(batch, Ct);
                }
            },
            2);
        var inserts = Run(
            async writer =>
            {
                for (var i = 0; i < 10; i++)
                {
                    var named = writer % 2 == 0 ? sessions : Enumerable.Reverse(sessions).ToArray();
                    await store.Conclusions.InsertAsync(
                        workspace,
                        [.. named.Select(session => new NewConclusion("alice", "bob", session, ConclusionLevel.Explicit, $"w{writer} {i} {session}", null, [], null))],
                        Ct);
                }
            },
            2);
        var workspaceUpdates = Run(
            async _ =>
            {
                for (var i = 0; i < 10; i++)
                {
                    await store.Workspaces.UpdateAsync(workspace, new JsonObject { ["n"] = i }, null, Ct);
                }
            },
            1);
        var deletion = Run(
            async _ =>
            {
                while (Volatile.Read(ref appended) < Appenders * AppendsEach / 2)
                {
                    await Task.Delay(5, stop.Token);
                }

                (await store.Deletion.BeginDeleteSessionAsync(workspace, spare, Ct)).AlreadyDeleting.ShouldBeFalse();
            },
            1);

        gate.SetResult();
        await Task.WhenAll(appends, workers, members, sessionUpdates, metadataUpdates, backfills, inserts, workspaceUpdates, deletion);

        (await store.Sessions.GetAsync(workspace, spare, Ct)).ShouldNotBeNull().State.ShouldBe(LifecycleState.Deleting);
        (await OpenRepresentationItemsAsync(database, workspace)).ShouldBe(0);
        (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(1, 1), Ct)).Total
            .ShouldBeGreaterThanOrEqualTo(2 * 10 * sessions.Length);
        (await DeadlockCountAsync(database) - deadlocksBefore).ShouldBe(0, "deadlocks during the run");
    }

    /// <summary>
    /// The end of a race whose workers poll until the appenders are done: the first failing loop, or this deadline,
    /// stops the polling loops, so a failure is reported instead of the run hanging until the job times out.
    /// </summary>
    private static readonly TimeSpan RaceDeadline = TimeSpan.FromMinutes(5);

    private static async Task<T> StopOthersOnFailureAsync<T>(CancellationTokenSource stop, Func<Task<T>> loop)
    {
        try
        {
            return await loop();
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
    }

    private static Task<int> OpenRepresentationItemsAsync(SqlTestDatabase database, string workspace) =>
        ScalarAsync<int>(
            database,
            "SELECT COUNT(*) FROM dbo.WorkItems AS i JOIN dbo.Workspaces AS w ON w.Id = i.WorkspaceId WHERE w.Name = @w AND i.TaskType = 1 AND i.Status IN (0, 1)",
            ("@w", workspace));

    /// <summary>
    /// API inserts and derivations that create the same new collections, listed in opposite orders, run together. Each
    /// creates the collections in key order, so their unique-key inserts cannot deadlock (in conclusion order they did).
    /// </summary>
    [Fact]
    public async Task NewCollections_InOppositeOrders_NoDeadlock()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var deadlocksBefore = await DeadlockCountAsync(database);
        var peers = Enumerable.Range(0, 4).Select(i => $"p{i}").ToList();
        var pairs = peers.SelectMany(observer => peers.Select(observed => (observer, observed))).ToList();

        for (var round = 0; round < 10; round++)
        {
            var workspace = Unique("ws");
            await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
            foreach (var peer in peers)
            {
                await store.Peers.GetOrCreateAsync(workspace, peer, null, null, Ct);
            }

            await RunConcurrentlyAsync(8, async writer =>
            {
                var ordered = writer % 2 == 0 ? pairs : [.. Enumerable.Reverse(pairs)];
                return await store.Conclusions.InsertAsync(
                    workspace,
                    [.. ordered.Select(pair => new NewConclusion(pair.observer, pair.observed, null, ConclusionLevel.Explicit, $"w{writer}", null, [], null))],
                    Ct);
            });

            (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(1, 100), Ct)).Total
                .ShouldBe(8 * pairs.Count);
        }

        (await DeadlockCountAsync(database) - deadlocksBefore).ShouldBe(0, "deadlocks during the run");
    }

    /// <summary>
    /// A conclusion id filter travels as one JSON parameter, however many ids it lists, so the Deriver's
    /// <c>PublicId in [...]</c> filter is not bounded by the 2000-parameter limit (and needs no cap on its batch size).
    /// </summary>
    [Fact]
    public async Task ConclusionIdFilter_ThousandsOfIds_UsesOneParameter()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var workspace = Unique("ws");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, "bob", null, null, Ct);
        var inserted = await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion("bob", "bob", null, ConclusionLevel.Explicit, "fact", null, [], null)], Ct);
        var ids = new JsonArray([.. Enumerable.Range(0, 5000).Select(i => JsonValue.Create($"missing-{i}")), JsonValue.Create(inserted[0].PublicId)]);

        var filter = new FilterNode.Field(FilterColumns.PublicId, FilterOp.In, ids);
        SqlFilterCompiler.Compile(filter, ResourceKind.Conclusion, "c").Parameters.Count.ShouldBe(1);
        (await store.Conclusions.ListAsync(workspace, filter, ConclusionOrder.CreatedAt, new PageRequest(), Ct))
            .Items.ShouldHaveSingleItem().PublicId.ShouldBe(inserted[0].PublicId);
    }

    /// <summary>The server's cumulative deadlock count (the counter is named per second but counts since start-up).</summary>
    private static Task<long> DeadlockCountAsync(SqlTestDatabase database) =>
        ScalarAsync<long>(
            database,
            "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name LIKE N'Number of Deadlocks/sec%' AND instance_name = N'_Total'");

    // ---------------------------------------------------------------- vectors

    [Fact]
    public async Task VectorNearest_MatchesInMemory()
    {
        var database = await DatabaseAsync();
        var sql = database.CreateStore(TimeProvider.System);
        var memory = new InMemoryMemoryStore(TimeProvider.System);
        var random = new Random(1536);
        float[] RandomVector() => [.. Enumerable.Range(0, VectorSpace.Dimensions).Select(_ => (float)((random.NextDouble() * 2) - 1))];

        var fixtures = Enumerable.Range(0, 40)
            .Select(i => new NewConclusion(
                i % 2 == 0 ? "alice" : "bob", "bob", null, i % 3 == 0 ? ConclusionLevel.Deductive : ConclusionLevel.Explicit, $"fact {i}", RandomVector(), [], null))
            .ToList();
        var queries = Enumerable.Range(0, 8).Select(_ => RandomVector()).ToList();
        var workspace = Unique("ws");
        foreach (var store in new IMemoryStore[] { sql, memory })
        {
            await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
            await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, Ct);
            await store.Peers.GetOrCreateAsync(workspace, "bob", null, null, Ct);
            await store.Conclusions.InsertAsync(workspace, fixtures, Ct);
        }

        foreach (var query in queries)
        {
            var expected = await memory.Conclusions.QueryAsync(workspace, query, 10, null, null, Ct);
            var actual = await sql.Conclusions.QueryAsync(workspace, query, 10, null, null, Ct);
            actual.Select(m => m.Conclusion.Content).ShouldBe(expected.Select(m => m.Conclusion.Content));
            actual.Zip(expected).ShouldAllBe(pair => Math.Abs(pair.First.Distance - pair.Second.Distance) < 1e-5);

            var threshold = expected[4].Distance;
            (await sql.Conclusions.QueryAsync(workspace, query, 10, threshold + 1e-6, null, Ct)).Count.ShouldBe(5);

            foreach (var level in new[] { ConclusionLevel.Explicit, ConclusionLevel.Deductive })
            {
                var nearestExpected = (await memory.Conclusions.FindNearestAsync(workspace, "alice", "bob", level, query, 2, null, Ct)).ShouldNotBeNull();
                var nearestActual = (await sql.Conclusions.FindNearestAsync(workspace, "alice", "bob", level, query, 2, null, Ct)).ShouldNotBeNull();
                nearestActual.Conclusion.Content.ShouldBe(nearestExpected.Conclusion.Content);
                nearestActual.Distance.ShouldBe(nearestExpected.Distance, 1e-5);
            }
        }
    }

    [Fact]
    public async Task CommitAfterOneOfSeveralClaimedItemsIsGone_IsALostLease_AndWritesNothing()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var (workspace, session) = await ArrangeAsync(store);
        await AppendAsync(store, workspace, session, "peer", count: 3);
        var lease = (await store.WorkQueue.TryAcquireAsync("owner", Batching, TimeSpan.FromMinutes(1), Ct)).ShouldNotBeNull();
        lease.Items.Count.ShouldBe(3);
        await ExecuteAsync(database, $"DELETE FROM dbo.WorkItems WHERE Id = {lease.Items[0].Id}");

        await Should.ThrowAsync<LeaseLostException>(
            () => store.Conclusions.CommitDerivationAsync(lease, OneConclusionPerItem(workspace, lease), Ct));

        (await ScalarAsync<int>(database, "SELECT COUNT(*) FROM dbo.Conclusions c JOIN dbo.Workspaces w ON w.Id = c.WorkspaceId WHERE w.Name = @w", ("@w", workspace)))
            .ShouldBe(0);
    }

    // ---------------------------------------------------------------- enqueue atomicity

    /// <summary>
    /// While appends run, one snapshot statement repeatedly counts the session's messages and its work items: each append
    /// commits both or neither, so the counts never differ. Every item points at its message, and a rolled-back append
    /// leaves neither.
    /// </summary>
    [Fact]
    public async Task Append_WithDerive_ItemsCommitWithMessages()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);
        var (workspace, session) = await ArrangeAsync(store);
        const string Counts = """
            SELECT CONCAT(
                (SELECT COUNT(*) FROM dbo.Messages m JOIN dbo.Sessions s ON s.Id = m.SessionId WHERE s.Name = @s), ':',
                (SELECT COUNT(*) FROM dbo.WorkItems i JOIN dbo.Sessions s ON s.Id = i.SessionId WHERE s.Name = @s))
            """;

        var appending = 1;
        var reader = Task.Run(async () =>
        {
            var observations = 0;
            while (Volatile.Read(ref appending) == 1)
            {
                var counts = (await ScalarAsync<string>(database, Counts, ("@s", session))).Split(':');
                counts[1].ShouldBe(counts[0]);
                observations++;
            }

            return observations;
        });

        await RunConcurrentlyAsync(8, async writer =>
        {
            for (var i = 0; i < 10; i++)
            {
                await AppendAsync(store, workspace, session, $"writer{writer}", count: 2);
            }

            return 0;
        });
        Volatile.Write(ref appending, 0);
        (await reader).ShouldBeGreaterThan(0);

        (await ScalarAsync<int>(database, """
            SELECT COUNT(*) FROM dbo.WorkItems i
            JOIN dbo.Messages m ON m.Id = i.MessageId AND m.SessionId = i.SessionId AND m.WorkspaceId = i.WorkspaceId
            JOIN dbo.Sessions s ON s.Id = i.SessionId
            WHERE s.Name = @s AND i.Status = 0 AND i.Attempts = 0 AND i.TaskType = 1 AND i.TokenCount = m.TokenCount
            """, ("@s", session))).ShouldBe(160);

        await Should.ThrowAsync<InvalidOperationException>(() => store.Messages.AppendAsync(
            workspace,
            session,
            [new NewMessage("late", "x", 1, null, null)],
            new IdempotencyWrite("k", new string('a', 64), 201, _ => throw new InvalidOperationException("boom"), TimeSpan.FromMinutes(1)),
            [DeriveIntent.Derive],
            Ct));
        (await ScalarAsync<string>(database, Counts, ("@s", session))).ShouldBe("160:160");
    }

    // ---------------------------------------------------------------- transient failures

    [Fact]
    public async Task DeadlocksAndTimeouts_AreTransient_AConstraintViolationIsNot()
    {
        var database = await DatabaseAsync();
        var store = database.CreateStore(TimeProvider.System);

        var deadlock = await DeadlockAsync(database);
        deadlock.Number.ShouldBe(1205);
        store.IsTransientFailure(deadlock).ShouldBeTrue();
        store.IsTransientFailure(new InvalidOperationException("wrapped", deadlock)).ShouldBeTrue();

        var timeout = await Should.ThrowAsync<SqlException>(() => ExecuteAsync(database, "WAITFOR DELAY '00:00:05';", timeoutSeconds: 1));
        timeout.Number.ShouldBe(-2);
        store.IsTransientFailure(timeout).ShouldBeTrue();

        var violation = await Should.ThrowAsync<SqlException>(() => ExecuteAsync(
            database, "DECLARE @t TABLE (Id int PRIMARY KEY); INSERT @t VALUES (1), (1);"));
        store.IsTransientFailure(violation).ShouldBeFalse();
        store.IsTransientFailure(new InvalidOperationException("not SQL")).ShouldBeFalse();
    }

    private static async Task ExecuteAsync(SqlTestDatabase database, string sql, int timeoutSeconds = 30)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Two transactions that lock two rows in opposite orders; SQL Server rolls one back with error 1205.</summary>
    private static async Task<SqlException> DeadlockAsync(SqlTestDatabase database)
    {
        var table = $"##deadlock_{Guid.NewGuid():N}";
        await using var first = new SqlConnection(database.ConnectionString);
        await using var second = new SqlConnection(database.ConnectionString);
        await first.OpenAsync(Ct);
        await second.OpenAsync(Ct);
        await Run(first, null, $"CREATE TABLE {table} (Id int PRIMARY KEY, Value int); INSERT {table} VALUES (1, 0), (2, 0);");
        await using var firstTransaction = (SqlTransaction)await first.BeginTransactionAsync(Ct);
        await using var secondTransaction = (SqlTransaction)await second.BeginTransactionAsync(Ct);
        await Run(first, firstTransaction, $"UPDATE {table} SET Value = 1 WHERE Id = 1;");
        await Run(second, secondTransaction, $"UPDATE {table} SET Value = 1 WHERE Id = 2;");

        var crossing = new[]
        {
            Run(first, firstTransaction, $"UPDATE {table} SET Value = 2 WHERE Id = 2;"),
            Run(second, secondTransaction, $"UPDATE {table} SET Value = 2 WHERE Id = 1;"),
        };
        await Should.ThrowAsync<SqlException>(() => Task.WhenAll(crossing));
        return crossing.Select(task => task.Exception?.InnerException).OfType<SqlException>().Single();

        static async Task Run(SqlConnection connection, SqlTransaction? transaction, string sql)
        {
            await using var command = new SqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(Ct);
        }
    }
}
