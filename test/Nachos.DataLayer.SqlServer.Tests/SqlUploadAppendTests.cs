using Microsoft.Data.SqlClient;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;
using Xunit;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The append an upload makes: many more messages than a posted batch, each with a record of its origin.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class SqlUploadAppendTests(SqlServerFixture fixture) : M3ContractTestBase, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "upload-append");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    [Fact]
    public async Task FiveHundredMessagesInOneAppend_KeepTheirOrderAndOrigin_AndQueueOneWorkItemEach()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var messages = Enumerable.Range(0, 500)
            .Select(i => Msg("alice", $"part {i}") with { InternalMetadata = new() { ["part"] = i + 1 } })
            .ToArray();

        var stored = await store.Messages.AppendAsync(
            workspace, session, new MessageAppend(messages, Derive: [.. messages.Select(_ => new DeriveIntent(true, null, null))]), Ct);

        stored.Select(message => message.Content).ShouldBe(messages.Select(message => message.Content));
        await using var connection = new SqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(
                (SELECT COUNT(*) FROM dbo.Messages AS m WHERE m.SessionId = s.Id
                 AND JSON_VALUE(m.InternalMetadata, '$.part') = CAST(m.Seq AS nvarchar(20))), ' ',
                (SELECT COUNT(*) FROM dbo.WorkItems AS w WHERE w.SessionId = s.Id))
            FROM dbo.Sessions AS s JOIN dbo.Workspaces AS w ON w.Id = s.WorkspaceId
            WHERE w.Name = @workspace AND s.Name = @session
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@session", session);
        (await command.ExecuteScalarAsync(Ct)).ShouldBe("500 500");
    }

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();
}
