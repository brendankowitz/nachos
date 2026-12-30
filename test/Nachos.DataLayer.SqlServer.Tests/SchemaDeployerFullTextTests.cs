using Nachos.Abstractions.Schema;
using Nachos.DataLayer.SqlServer.Search;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// The full-text index is created at runtime and is not in the dacpac, so schema reports and deploys must leave it alone.
/// </summary>
public sealed partial class SchemaDeployerTests
{
    private const string FullTextIndexCount =
        "SELECT COUNT(*) FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'dbo.Messages')";

    private async Task<string> DeployedDatabaseWithFullTextIndexAsync()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        await database.CreateFullTextIndexMaintenance(new FullTextIndexState(), TimeProvider.System).CheckAsync(default);
        (await ScalarAsync<int>(database.ConnectionString, FullTextIndexCount)).ShouldBe(1);
        return database.ConnectionString;
    }

    [Fact]
    public async Task RuntimeFullTextIndex_LeavesNothingPending()
    {
        var connectionString = await DeployedDatabaseWithFullTextIndexAsync();

        var report = await Deployer(connectionString).ReportAsync(default);

        report.Reasons.ShouldBeEmpty();
        report.HasPendingChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task OperatorReviewedDeploy_KeepsTheFullTextIndex()
    {
        var connectionString = await DeployedDatabaseWithFullTextIndexAsync();
        await SetVersionAsync(connectionString, 0);

        await Deployer(connectionString).DeployAsync(DeployApproval.OperatorReviewed, allowDataLoss: false, adoptUnstamped: false, default);

        (await ScalarAsync<int>(connectionString, FullTextIndexCount)).ShouldBe(1);
    }

    [Fact]
    public async Task ReviewedDeploy_RepairsDrift_AndLeavesIndexesTheSchemaDoesNotDefine()
    {
        const string Indexes = "SELECT COUNT(*) FROM sys.indexes WHERE name = N'";
        var connectionString = await DeployedDatabaseWithFullTextIndexAsync();
        await ExecuteAsync(connectionString, "DROP INDEX IX_ConclusionSources_Source ON dbo.ConclusionSources");
        await ExecuteAsync(connectionString, "CREATE INDEX IX_Stray ON dbo.Messages (CreatedAt)");

        await Deployer(connectionString).DeployAsync(DeployApproval.OperatorReviewed, allowDataLoss: false, adoptUnstamped: false, default);

        (await ScalarAsync<int>(connectionString, Indexes + "IX_ConclusionSources_Source'")).ShouldBe(1);
        (await ScalarAsync<int>(connectionString, Indexes + "IX_Stray'")).ShouldBe(1);
        (await ScalarAsync<int>(connectionString, FullTextIndexCount)).ShouldBe(1);
        (await Deployer(connectionString).ReportAsync(default)).HasPendingChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task AddedUniqueIndex_StopsAPlainDeploy_AndAReviewedOneFinishesKeepingIt()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var connectionString = database.ConnectionString;
        await ExecuteAsync(connectionString, "CREATE UNIQUE INDEX UX_Added ON dbo.Peers (CreatedAt)");
        await SetVersionAsync(connectionString, 0);

        var refused = await Should.ThrowAsync<SchemaDeployRefusedException>(() => AutoSafeDeployAsync(connectionString));
        refused.Reasons.ShouldContain(reason => reason.Contains("Peers.UX_Added", StringComparison.Ordinal));

        var approved = await Deployer(connectionString).DeployAsync(
            DeployApproval.OperatorReviewed, allowDataLoss: false, adoptUnstamped: false, default);

        approved.Applied.ShouldBeTrue();
        (await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_Added'")).ShouldBe(1);
    }

    [Fact]
    public async Task AdditiveUpgrade_WithTheFullTextIndex_IsAutoSafeAndKeepsIt()
    {
        var connectionString = await DeployedDatabaseWithFullTextIndexAsync();
        // LegacyLeftAt is the table's last column, so restoring it is a plain ADD; restoring one before it rebuilds.
        await ExecuteAsync(connectionString, "ALTER TABLE dbo.SessionPeers DROP COLUMN LegacyLeftAt");
        await SetVersionAsync(connectionString, 0);

        (await AutoSafeDeployAsync(connectionString)).Applied.ShouldBeTrue();

        (await ColumnCountAsync(connectionString, "dbo.SessionPeers", "LegacyLeftAt")).ShouldBe(1);
        (await ScalarAsync<int>(connectionString, FullTextIndexCount)).ShouldBe(1);
    }

    [Theory]
    [InlineData("CREATE UNIQUE INDEX UX_Added ON dbo.Peers (CreatedAt)", true)]
    [InlineData("CREATE INDEX IX_Added ON dbo.Peers (CreatedAt)", false)]
    public async Task AddedIndex_IsReportedOnlyWhenUnique(string sql, bool reported)
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        await ExecuteAsync(database.ConnectionString, sql);

        var report = await Deployer(database.ConnectionString).ReportAsync(default);

        report.HasPendingChanges.ShouldBe(reported);
        report.Classification.ShouldBe(reported ? DeployClassification.Unsafe : DeployClassification.AutoSafe);
        report.Reasons.Any(reason => reason.Contains("Peers.UX_Added", StringComparison.Ordinal)).ShouldBe(reported);
    }
}
