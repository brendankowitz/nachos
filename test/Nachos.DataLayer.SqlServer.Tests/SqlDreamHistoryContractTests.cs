using Microsoft.Data.SqlClient;
using Nachos.Abstractions.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The dream history contract, run against SQL Server 2025 in Docker.</summary>
/// <remarks>
/// The purge and the pruning span workspaces, and some tests move the clock by a month, so each test has its own database. The
/// base class's <see cref="IAsyncLifetime"/> methods are not virtual, so the interface is re-implemented here to create it
/// before <see cref="CreateStore"/> (which is synchronous) runs.
/// </remarks>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamHistoryContractTests(SqlServerFixture fixture) : DreamHistoryContractTests, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.CreateAsync(fixture);
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();

    protected override Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store) => Database.ReadDreamItemsAsync();

    protected override async Task<IReadOnlyList<StoredRow>> ReadStoredAsync(IMemoryStore store, string workspace)
    {
        const string Sql = """
            SELECT c.PublicId, c.DeletedAt, c.RestorableUntil,
                   CAST(CASE WHEN c.Embedding IS NULL THEN 0 ELSE 1 END AS bit),
                   CAST(CASE WHEN COALESCE(c.DreamCreatedRunId, c.DreamDeletedRunId, c.DreamReplacedById, c.DreamDeleteCause) IS NULL THEN 0 ELSE 1 END AS bit)
            FROM dbo.Conclusions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
            WHERE w.Name = @workspace ORDER BY c.Id;
            """;
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(Sql, connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<StoredRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new StoredRow(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetBoolean(3),
                reader.GetBoolean(4)));
        }

        return rows;
    }
}
