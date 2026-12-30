using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Schema;
using Shouldly;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The dream schema additions each deploy additively over a database stamped current without them.</summary>
[Collection(SqlServerDockerGroup.Name)]
public sealed class DreamSchemaDeployTests(SqlServerFixture fixture)
{
    private const string IndexCount =
        "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Collections') AND name = N'IX_Collections_DreamDue'";

    [Fact]
    public async Task AdditiveIndexIsAutoSafe()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        await DeployAsync(connectionString);
        (await ScalarAsync<int>(connectionString, IndexCount)).ShouldBe(1);
        // What a database deployed by an M4 build looks like: stamped current, without the dream index.
        await ExecuteAsync(connectionString, "DROP INDEX [IX_Collections_DreamDue] ON [dbo].[Collections];");
        var deployer = Deployer(connectionString);

        var report = await deployer.ReportAsync(default);
        report.HasPendingChanges.ShouldBeTrue();
        report.Classification.ShouldBe(DeployClassification.AutoSafe, string.Join(' ', report.Reasons));

        var applied = await deployer.DeployAsync(DeployApproval.OperatorReviewed, allowDataLoss: false, adoptUnstamped: false, default);

        applied.Applied.ShouldBeTrue();
        (await ScalarAsync<int>(connectionString, IndexCount)).ShouldBe(1);
        (await deployer.ReportAsync(default)).HasPendingChanges.ShouldBeFalse();
    }

    private const string ColumnCount =
        "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.PeerCards') AND name = N'EntrySources'";

    [Fact]
    public async Task TheCardSourcesColumnIsAutoSafeOverTheSchemaWithoutIt()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var connectionString = database.ConnectionString;
        var store = database.CreateStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("w", null, null, default);
        await store.Peers.GetOrCreateAsync("w", "p", null, null, default);
        await store.PeerCards.SetAsync("w", "p", "p", ["IDENTITY: Al"], PeerCardAuthor.Api, default);
        // The previous schema: the column is the table's last, so dropping it restores that shape, with a card in it.
        await ExecuteAsync(connectionString, "ALTER TABLE [dbo].[PeerCards] DROP COLUMN [EntrySources];");
        var deployer = Deployer(connectionString);

        var report = await deployer.ReportAsync(default);
        report.HasPendingChanges.ShouldBeTrue();
        report.Classification.ShouldBe(DeployClassification.AutoSafe, string.Join(' ', report.Reasons));

        var applied = await deployer.DeployAsync(DeployApproval.OperatorReviewed, allowDataLoss: false, adoptUnstamped: false, default);

        applied.Applied.ShouldBeTrue();
        (await ScalarAsync<int>(connectionString, ColumnCount)).ShouldBe(1);
        (await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM dbo.PeerCards WHERE EntrySources IS NULL")).ShouldBe(1);
        (await deployer.ReportAsync(default)).HasPendingChanges.ShouldBeFalse();
    }

    /// <summary>The run table, the conclusion columns and their indexes, over a database that already holds a conclusion.</summary>
    [Fact]
    public async Task TheDreamRunSchemaIsAutoSafeOverTheSchemaWithoutIt()
    {
        const string Columns = "[DreamCreatedRunId], [DreamDeletedRunId], [DreamReplacedById], [DreamDeleteCause], [RestorableUntil], [PinnedAt]";
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var connectionString = database.ConnectionString;
        var store = database.CreateStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("w", null, null, default);
        await store.Peers.GetOrCreateAsync("w", "p", null, null, default);
        await store.Conclusions.InsertAsync("w", [new NewConclusion("p", "p", null, ConclusionLevel.Explicit, "kept", null, [], null)], default);
        // The previous schema: the columns are the table's last, so dropping them restores that shape.
        await ExecuteAsync(connectionString, $"""
            DROP INDEX [IX_Conclusions_DreamCreatedRunId] ON [dbo].[Conclusions];
            DROP INDEX [IX_Conclusions_DreamDeletedRunId] ON [dbo].[Conclusions];
            DROP INDEX [IX_Conclusions_RestorableUntil_DeletedAt] ON [dbo].[Conclusions];
            DROP INDEX [IX_Conclusions_EmbeddingState_DeletedAt] ON [dbo].[Conclusions];
            ALTER TABLE [dbo].[Conclusions] DROP COLUMN {Columns};
            DROP TABLE [dbo].[DreamRuns];
            """);
        var deployer = Deployer(connectionString);

        var report = await deployer.ReportAsync(default);
        report.HasPendingChanges.ShouldBeTrue();
        report.Classification.ShouldBe(DeployClassification.AutoSafe, string.Join(' ', report.Reasons));

        var applied = await deployer.DeployAsync(DeployApproval.AutoSafeOnly, allowDataLoss: false, adoptUnstamped: false, default);

        applied.Applied.ShouldBeTrue();
        (await ScalarAsync<int>(connectionString, $"SELECT COUNT(*) FROM (SELECT {Columns} FROM dbo.Conclusions WHERE Content = N'kept') AS c WHERE COALESCE([DreamCreatedRunId], [DreamDeletedRunId], [DreamReplacedById], [DreamDeleteCause]) IS NULL AND COALESCE([RestorableUntil], [PinnedAt]) IS NULL")).ShouldBe(1);
        (await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM dbo.DreamRuns")).ShouldBe(0);
        (await deployer.ReportAsync(default)).HasPendingChanges.ShouldBeFalse();
    }

    /// <summary>A stored value of the wrong shape: the card still reads, with no source for that entry.</summary>
    [Theory]
    [InlineData("""{"IDENTITY: Al":"x"}""")]
    [InlineData("""{"IDENTITY: Al":7}""")]
    [InlineData("""{"IDENTITY: Al":[7]}""")]
    [InlineData("""{"IDENTITY: Al":null}""")]
    [InlineData("""{"IDENTITY: Al":[null]}""")]
    [InlineData("""{"IDENTITY: Al":[]}""")]
    [InlineData("[]")]
    [InlineData("7")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task AMalformedCardSourcesValueReadsAsNoSources(string stored)
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var store = database.CreateStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("w", null, null, default);
        await store.Peers.GetOrCreateAsync("w", "p", null, null, default);
        await store.PeerCards.SetAsync("w", "p", "p", ["IDENTITY: Al"], PeerCardAuthor.Api, default);
        await ExecuteAsync(database.ConnectionString, $"UPDATE dbo.PeerCards SET EntrySources = '{stored}';");

        var card = await store.PeerCards.GetAsync("w", "p", "p", default);

        card.ShouldNotBeNull();
        card.Entries.ShouldBe(["IDENTITY: Al"]);
        card.EntrySources.ShouldBeEmpty();
    }
}
