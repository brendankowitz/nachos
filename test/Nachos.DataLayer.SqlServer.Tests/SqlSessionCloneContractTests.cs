using Microsoft.Data.SqlClient;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>Session cloning over SQL Server 2025 in Docker.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlSessionCloneContractTests(SqlServerFixture fixture) : SessionCloneContractTests, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "session-clone-contract");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    /// <summary>A session upgraded by an append holds a fence, and a clone cut below it must not carry it over.</summary>
    [Fact]
    public async Task Clone_CutBelowTheMembershipFence_LowersTheFenceToTheCut()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        var stored = await store.Messages.AppendAsync(
            workspace, source, [Msg("alice", "one"), Msg("alice", "two"), Msg("alice", "three")], null, Ct);
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE s SET s.MembershipFenceSeq = 3
            FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId
            WHERE w.Name = @workspace AND s.Name = @session
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@session", source);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);

        await store.Sessions.CloneAsync(workspace, new SessionClone(source, "clone", stored[0].PublicId, 100), Ct);

        command.CommandText = command.CommandText
            .Replace("UPDATE s SET s.MembershipFenceSeq = 3", "SELECT s.MembershipFenceSeq", StringComparison.Ordinal);
        command.Parameters["@session"].Value = "clone";
        (await command.ExecuteScalarAsync(Ct)).ShouldBe(2L);
    }

    /// <summary>
    /// The clone's transaction is held open while an append and a delete of its source arrive: both wait for it, so the
    /// clone is the session as it stood.
    /// </summary>
    [Fact]
    public async Task Clone_HoldsOutAppendsAndTheSourcesDeletionUntilItCommits()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, source) = await NewSessionAsync(store);
        await store.Messages.AppendAsync(workspace, source, [Msg("alice", "one")], null, Ct);
        using var copied = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var write = new SessionIdempotencyWrite("key", new string('a', 64), 201, _ =>
        {
            copied.Set();
            release.Wait(TimeSpan.FromSeconds(30), Ct).ShouldBeTrue();
            return "{}";
        }, TimeSpan.FromHours(1));

        var cloning = Task.Run(() => store.Sessions.CloneAsync(
            workspace, new SessionClone(source, "clone", null, 100) { Idempotency = write }, Ct));
        copied.Wait(TimeSpan.FromSeconds(30), Ct).ShouldBeTrue();
        var appending = Task.Run(() => store.Messages.AppendAsync(workspace, source, [Msg("alice", "late")], null, Ct));
        var deleting = Task.Run(() => store.Deletion.BeginDeleteSessionAsync(workspace, source, Ct));
        var first = await Task.WhenAny(appending, deleting, Task.Delay(TimeSpan.FromSeconds(3), Ct));
        var waited = first != appending && first != deleting;
        release.Set();
        await cloning;
        await deleting;
        // The append and the delete take their turns in either order, so the append may be refused.
        await Task.WhenAny(appending);

        waited.ShouldBeTrue("an append or a delete of the source finished while the clone was open");
        (await store.Messages.ListRangeAsync(workspace, "clone", 1, long.MaxValue, Ct))
            .Select(message => message.Content).ShouldBe(["one"]);
    }

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();
}
