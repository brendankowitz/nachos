using Nachos.Abstractions.Schema;
using Shouldly;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The M5 dream index (plan D1) deploys additively over a database stamped current without it.</summary>
[Collection(SqlServerDockerGroup.Name)]
public sealed class DreamSchemaDeployTests(SqlServerFixture fixture)
{
    private const string IndexCount =
        "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Collections') AND name = N'IX_Collections_DreamDue'";

    [Fact]
    public async Task AdditiveIndexIsAutoSafe()
    {
        var connectionString = await SqlTestDatabase.CreateDatabaseAsync(fixture);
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
}
