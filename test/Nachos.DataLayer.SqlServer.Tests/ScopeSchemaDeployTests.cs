using Nachos.Abstractions.Schema;
using Shouldly;
using static Nachos.DataLayer.SqlServer.Tests.SchemaTestSql;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>The scope tables deploy additively over a database with data and without them.</summary>
[Collection(SqlServerDockerGroup.Name)]
public sealed class ScopeSchemaDeployTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task TheScopeTablesAreAutoSafeOverTheSchemaWithoutThem()
    {
        var database = await SqlTestDatabase.CreateAsync(fixture);
        var connectionString = database.ConnectionString;
        var store = database.CreateStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("w", null, null, default);
        await store.Sessions.GetOrCreateAsync("w", "s", null, null, null, default);
        // What a database deployed by the previous build looks like: its data, and neither table.
        await ExecuteAsync(connectionString, "DROP TABLE [dbo].[ScopeSessions]; DROP TABLE [dbo].[Scopes];");
        var deployer = Deployer(connectionString);

        var report = await deployer.ReportAsync(default);
        report.HasPendingChanges.ShouldBeTrue();
        report.Classification.ShouldBe(DeployClassification.AutoSafe, string.Join(' ', report.Reasons));

        var applied = await deployer.DeployAsync(DeployApproval.AutoSafeOnly, allowDataLoss: false, adoptUnstamped: false, default);

        applied.Applied.ShouldBeTrue();
        await store.Scopes.GetOrCreateAsync("w", "team", null, default);
        await store.Scopes.AddSessionsAsync("w", "team", ["s"], default);
        (await deployer.ReportAsync(default)).HasPendingChanges.ShouldBeFalse();
    }
}
