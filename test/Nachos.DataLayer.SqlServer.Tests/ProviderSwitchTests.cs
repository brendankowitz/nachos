using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nachos.Abstractions.Schema;
using Nachos.DataLayer.InMemory;
using Nachos.DataLayer.SqlServer.Schema;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary><c>UseX().UseY()</c>: the last selected provider wins entirely. No database is needed: nothing is started.</summary>
public sealed class ProviderSwitchTests
{
    private static void UseUnusedSqlServer(Nachos.Hosting.NachosBuilder nachos) =>
        nachos.UseSqlServer(options => options.ConnectionString = "Server=unused;Database=unused");

    private static List<Type> HostedServiceTypes(IServiceProvider provider) =>
        provider.GetServices<IHostedService>().Select(service => service.GetType()).ToList();

    [Fact]
    public void UseInMemory_AfterUseSqlServer_LeavesNoSqlServerServices()
    {
        var services = new ServiceCollection();
        services.AddNachos(nachos =>
        {
            UseUnusedSqlServer(nachos);
            nachos.UseInMemory();
        });
        using var provider = services.BuildServiceProvider();

        HostedServiceTypes(provider).ShouldNotContain(type => type.Assembly == typeof(SqlMemoryStore).Assembly);
        provider.GetService<ISchemaManager>().ShouldBeNull();
        provider.GetService<SchemaGate>().ShouldBeNull();
    }

    [Fact]
    public void UseSqlServer_AfterUseInMemory_LeavesNoInMemoryServices()
    {
        var services = new ServiceCollection();
        services.AddNachos(nachos =>
        {
            nachos.UseInMemory();
            UseUnusedSqlServer(nachos);
        });
        using var provider = services.BuildServiceProvider();

        HostedServiceTypes(provider).ShouldNotContain(type => type.Assembly == typeof(InMemoryMemoryStore).Assembly);
    }
}
