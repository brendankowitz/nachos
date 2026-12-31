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

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();
}
