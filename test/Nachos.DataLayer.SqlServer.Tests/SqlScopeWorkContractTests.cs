using Microsoft.Data.SqlClient;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;
using Xunit;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>Scope backfill and removal over SQL Server 2025 in Docker.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlScopeWorkContractTests(SqlServerFixture fixture) : ScopeWorkContractTests, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "scope-work-contract");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();

    protected override Task RetargetOpenDreamItemsAsync(IMemoryStore store, string observer) =>
        ExecuteAsync(
            "UPDATE dbo.WorkItems SET Payload = JSON_MODIFY(Payload, '$.observer', @value) WHERE TaskType = @type AND Status IN (0, 1)",
            ("@value", observer),
            ("@type", (byte)WorkTaskType.Dream));

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    protected override async Task<(long RemovalRevision, long PurgedRevision)> ReadRevisionsAsync(
        IMemoryStore store, string workspace, string scope)
    {
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.RemovalRevision, t.PurgedRevision
            FROM dbo.Scopes AS t JOIN dbo.Workspaces AS w ON w.Id = t.WorkspaceId
            WHERE w.Name = @workspace AND t.Name = @scope
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@scope", scope);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
