using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Testing;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The dream run contract, run against SQL Server 2025 in Docker.</summary>
/// <remarks>
/// The base class's <see cref="IAsyncLifetime"/> methods are not virtual, so the interface is re-implemented here to make
/// the shared database available before <see cref="CreateStore"/> (which is synchronous) runs.
/// </remarks>
[Collection(M2StoreContracts.Name)]
public sealed class SqlDreamRunContractTests(SqlServerFixture fixture) : DreamRunContractTests, IAsyncLifetime
{
    private SqlTestDatabase? _database;

    private SqlTestDatabase Database => _database ?? throw new InvalidOperationException("The database is not initialized.");

    async Task IAsyncLifetime.InitializeAsync()
    {
        _database = await SqlTestDatabase.GetAsync(fixture, "dream-run-contract");
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync();

    protected override IMemoryStore CreateStore(TimeProvider clock) => Database.CreateStore(clock);

    protected override Task ResetQueueAsync(IMemoryStore store) => Database.ResetQueueAsync();

    /// <summary>
    /// The run row and the marks are in the commit's own transaction. The last write of a completing commit, the item's, fails
    /// here with the run already inserted, which the error itself reports from inside the transaction.
    /// </summary>
    /// <remarks>
    /// The trigger raises instead of throwing, so the server leaves the transaction open and only the store can roll it back.
    /// It is created after the claim and the begin, which update the item too; in the commit, the completion is the only such update.
    /// </remarks>
    [Fact]
    public async Task ACommitThatFailsAfterItsRunWasInsertedLeavesNeither()
    {
        const string Marked =
            "DreamCreatedRunId IS NOT NULL OR DreamDeletedRunId IS NOT NULL OR DreamReplacedById IS NOT NULL OR DreamDeleteCause IS NOT NULL";
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var connectionString = database.ConnectionString;
        var store = database.CreateStore(new FakeTimeProvider(Start));
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", "bob"), Ct);
        var old = await AddAsync("old", ConclusionLevel.Explicit);
        var replacement = await AddAsync("new", ConclusionLevel.Explicit);
        await AddAsync("rests on old", ConclusionLevel.Deductive, old);
        var request = new DreamRequest(workspace, DreamType.Omni, "alice", "bob", false, null, DreamTrigger.Manual);
        await store.Dreams.ScheduleAsync(request, Start, Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Dream)).ShouldNotBeNull();
        await store.Dreams.BeginAsync(lease, new DreamGateThresholds(1, TimeSpan.Zero, TimeSpan.Zero), Ct);
        var commit = new DreamCommit(
            [new NewConclusion("alice", "bob", null, ConclusionLevel.Deductive, "derived", null, [replacement], null)],
            [new DreamTombstone(old, replacement, "old") { Reason = DreamDeleteCause.Outdated }],
            ["IDENTITY: Bo"],
            null,
            DreamPhase.Induction,
            [],
            Complete: true) { HistoryRetention = TimeSpan.FromDays(30) };
        await SchemaTestSql.ExecuteAsync(connectionString, """
            CREATE TRIGGER dbo.FailItemWrite ON dbo.WorkItems AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @runs int = (SELECT COUNT(*) FROM dbo.DreamRuns AS r JOIN inserted AS i ON i.Id = r.WorkItemId WHERE r.CardAfter IS NOT NULL);
                DECLARE @created int = (SELECT COUNT(*) FROM dbo.Conclusions WHERE DreamCreatedRunId IS NOT NULL);
                DECLARE @deleted int = (SELECT COUNT(*) FROM dbo.Conclusions WHERE DreamDeletedRunId IS NOT NULL);
                RAISERROR(N'injected: runs=%d created=%d deleted=%d', 16, 1, @runs, @created, @deleted);
            END
            """);

        var failure = await Should.ThrowAsync<SqlException>(() => store.Dreams.CommitAsync(lease, request, commit, Ct));

        failure.Message.ShouldBe("injected: runs=1 created=1 deleted=2");
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM dbo.DreamRuns")).ShouldBe(0);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, $"SELECT COUNT(*) FROM dbo.Conclusions WHERE {Marked}")).ShouldBe(0);
        (await LiveAsync()).ShouldBe(["new", "old", "rests on old"]);
        (await SchemaTestSql.ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM dbo.Conclusions")).ShouldBe(3);
        (await store.PeerCards.GetAsync(workspace, "alice", "bob", Ct)).ShouldBeNull();
        (await store.Conclusions.GetCollectionAsync(workspace, "alice", "bob", Ct)).ShouldNotBeNull().LastDreamAt.ShouldBeNull();
        var item = (await database.ReadDreamItemsAsync()).ShouldHaveSingleItem();
        (item.State, item.PhasesDone.Count).ShouldBe((DreamItemState.Open, 0));

        // Without the fault the same commit applies under the same lease: nothing else made it fail.
        await SchemaTestSql.ExecuteAsync(connectionString, "DROP TRIGGER dbo.FailItemWrite;");
        (await store.Dreams.CommitAsync(lease, request, commit, Ct)).Terminal.ShouldBe(DreamOutcome.Succeeded);
        var run = (await store.Dreams.ListRunsAsync(workspace, "alice", "bob", new PageRequest(), Ct)).Items.ShouldHaveSingleItem();
        var detail = (await store.Dreams.GetRunAsync(workspace, run.Id, Ct)).ShouldNotBeNull();
        (detail.Created.Count, detail.Deleted.Count).ShouldBe((1, 2));
        (await LiveAsync()).ShouldBe(["derived", "new"]);

        async Task<string> AddAsync(string content, ConclusionLevel level, params string[] sources) =>
            (await store.Conclusions.InsertAsync(
                workspace, [new NewConclusion("alice", "bob", null, level, content, null, sources, null)], Ct)).Single().PublicId;

        async Task<IEnumerable<string>> LiveAsync() =>
            (await store.Conclusions.ListAsync(workspace, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Items
            .Select(c => c.Content).Order(StringComparer.Ordinal);
    }
}
