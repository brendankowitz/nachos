using Nachos.Abstractions.Domain;
using Shouldly;
using Nachos.Abstractions.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The dream store contract, run against SQL Server 2025 in Docker.</summary>
/// <remarks>
/// The base class's <see cref="IAsyncLifetime"/> methods are not virtual, so the interface is re-implemented here to make
/// the shared database available before <see cref="CreateStore"/> (which is synchronous) runs.
/// </remarks>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamStoreContractTests(SqlServerFixture fixture) : DreamStoreContractTests, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "dream-contract");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();

    protected override Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store) => Database.ReadDreamItemsAsync();

    /// <summary>During a rolling deploy an instance without the column updates <c>Entries</c> alone.</summary>
    [Fact]
    public async Task AnEntriesOnlyUpdateLeavesTheStaleSourcesHarmless()
    {
        var store = Database.CreateStore(TimeProvider.System);
        var workspace = $"ws-{Guid.NewGuid():N}";
        await store.Workspaces.GetOrCreateAsync(workspace, null, null, default);
        await store.Peers.GetOrCreateAsync(workspace, "alice", null, null, default);
        await store.PeerCards.SetAsync(workspace, "alice", "alice", ["A"], PeerCardAuthor.Api, default);
        await SchemaTestSql.ExecuteAsync(Database.ConnectionString, $$"""
            UPDATE c SET EntrySources = N'{"A":["gone"]}', Entries = N'["B"]'
            FROM dbo.PeerCards AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId WHERE w.Name = N'{{workspace}}';
            """);

        var card = (await store.PeerCards.GetAsync(workspace, "alice", "alice", default)).ShouldNotBeNull();

        CardProvenance.Lost(card.Entries, card.EntrySources, _ => false).ShouldBeEmpty();
        (await store.PeerCards.SetAsync(workspace, "alice", "alice", ["B"], PeerCardAuthor.Api, default)).EntrySources.ShouldBeEmpty();
        (await store.PeerCards.GetAsync(workspace, "alice", "alice", default)).ShouldNotBeNull().EntrySources.ShouldBeEmpty();
    }
}
