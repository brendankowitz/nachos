using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Core.Deriver;
using Nachos.Core.Dreaming;
using Nachos.Core.Worker;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>A host that adds the deriver without the dreamer, as <c>DeriverFixture</c> does, still builds (D39).</summary>
public sealed class DeriverOnlyHostTests
{
    [Fact]
    public void DeriverOnlyHostResolvesTheNoOpTrigger()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddNachos(builder => builder.UseInMemory().UseFakeAI().AddDeriver());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        provider.GetService<IDreamTrigger>().ShouldBeOfType<NoOpDreamTrigger>();
        provider.GetService<DreamScheduler>().ShouldBeNull();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetServices<IWorkHandler>().OfType<DeriverService>().ShouldHaveSingleItem();
    }
}
