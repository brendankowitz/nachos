using System.Text.Json.Nodes;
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

    [Fact]
    public async Task ASettle_LocksNoOtherScopesRow()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "other", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.ScopeBackfill)).ShouldNotBeNull();
        // The other scope has a removal outstanding, so it is a row a settle of every scope would take.
        await store.Scopes.AddSessionsAsync(workspace, "other", [session], Ct);
        await store.Scopes.RemoveSessionsAsync(workspace, "other", [session], Ct);

        // Held through the name index too, so a plan that reads either index for the other row waits.
        await using var holder = new SqlConnection(Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using var command = holder.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT t.Revision FROM dbo.Scopes AS t WITH (XLOCK, ROWLOCK, INDEX(UQ_Scopes_Workspace_Name))
            WHERE t.Name = 'other' AND t.WorkspaceId = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace)
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        (await command.ExecuteScalarAsync()).ShouldNotBeNull();

        var step = store.Scopes.BackfillAsync(lease, 10, Ct);

        (await Task.WhenAny(step, Task.Delay(TimeSpan.FromSeconds(10)))).ShouldBe(step, "the step waits for no other scope");
        (await step).ShouldBe(ScopeStep.Done);
        await transaction.RollbackAsync();
    }

    // The row a backfill step holds while it copies: a commit that writes for the scope takes its turn behind it.
    [Fact]
    public async Task ACommitThatWritesForAScope_WaitsForTheScopesRow()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);
        await store.Messages.AppendAsync(workspace, session, [Msg("alice", "hello")], null, [DeriveIntent.Derive], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        var fact = new NewConclusion("scope.team", "alice", session, ConclusionLevel.Explicit, "a", null, [], new JsonObject());

        await using var holder = new SqlConnection(Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using var command = holder.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT t.Id FROM dbo.Scopes AS t WITH (UPDLOCK, ROWLOCK)
            WHERE t.Name = 'team' AND t.WorkspaceId = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace)
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        (await command.ExecuteScalarAsync()).ShouldNotBeNull();

        var commit = store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(workspace, [fact], [], []), Ct);

        var first = await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(3)));
        await transaction.RollbackAsync();
        await commit;
        first.ShouldNotBe(commit, "the commit waits for the scope's row");
    }

    // Held by name alone, which only a writer that finds the row by name waits for.
    [Fact]
    public async Task ADeletionOfASession_TakesItsScopesRowsAsACommitDoes()
    {
        var (store, _) = await NewStoreAsync();
        var workspace = Unique("ws");
        var session = Unique("sess");
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, Ct);
        await store.Sessions.GetOrCreateAsync(workspace, session, null, null, null, Ct);
        await store.Scopes.GetOrCreateAsync(workspace, "team", null, Ct);
        await store.Scopes.AddSessionsAsync(workspace, "team", [session], Ct);

        await using var holder = new SqlConnection(Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using var command = holder.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT t.Id FROM dbo.Scopes AS t WITH (UPDLOCK, ROWLOCK, INDEX(UQ_Scopes_Workspace_Name))
            WHERE t.Name = 'team' AND t.WorkspaceId = (SELECT Id FROM dbo.Workspaces WHERE Name = @workspace)
            """;
        command.Parameters.AddWithValue("@workspace", workspace);
        (await command.ExecuteScalarAsync()).ShouldNotBeNull();

        var deletion = store.Deletion.BeginDeleteSessionAsync(workspace, session, Ct);

        var first = await Task.WhenAny(deletion, Task.Delay(TimeSpan.FromSeconds(3)));
        await transaction.RollbackAsync();
        await deletion;
        first.ShouldNotBe(deletion, "the deletion waits for the scope's row");
    }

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
