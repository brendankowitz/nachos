using Microsoft.Data.SqlClient;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The scope store contract over SQL Server 2025 in Docker.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlScopeStoreContractTests(SqlServerFixture fixture) : ScopeStoreContractTests, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "scope-contract");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();

    protected override async Task<(long JoinSeq, long Revision, long RemovalRevision)> ReadMembershipAsync(
        IMemoryStore store, string workspace, string scope, string session)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.JoinSeq, t.Revision, t.RemovalRevision
            FROM dbo.ScopeSessions AS m
            JOIN dbo.Scopes AS t ON t.Id = m.ScopeId
            JOIN dbo.Workspaces AS w ON w.Id = t.WorkspaceId
            JOIN dbo.Sessions AS s ON s.Id = m.SessionId
            WHERE w.Name = @workspace AND t.Name = @scope AND s.Name = @session
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@scope", scope);
        command.Parameters.AddWithValue("@session", session);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }
}
