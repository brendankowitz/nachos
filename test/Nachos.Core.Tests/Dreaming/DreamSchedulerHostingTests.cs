using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nachos.Core.Dreaming;
using Nachos.Core.Worker;
using Nachos.Hosting;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>
/// The scheduler is one instance serving as the trigger and the hosted service (D41), and the API test host leaves it
/// stopped unless worker loops are on (E5).
/// </summary>
// The API test hosts install a name-based Nachos.Llm listener through ServiceDefaults, which would invalidate
// TelemetryTests' no-listener cases if they ran concurrently.
[Collection("Nachos.Llm activity source")]
public sealed class DreamSchedulerHostingTests
{
    [Fact]
    public void ApiFactoryDoesNotRunTheSchedulerByDefault()
    {
        IReadOnlyList<ServiceDescriptor> registered = [];
        using var factory = new NachosApiFactory();
        using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => registered = [.. services]));

        var scheduler = host.Services.GetService<IDreamTrigger>().ShouldBeOfType<DreamScheduler>();

        registered.ShouldNotContain(descriptor => DreamSchedulerRegistration.IsHostedForward(descriptor));
        scheduler.ExecuteTask.ShouldBeNull("the scheduler was never started");
        host.Services.GetServices<IHostedService>().OfType<DreamScheduler>().ShouldBeEmpty();
        Should.NotThrow(scheduler.Poke);
    }

    [Fact]
    public void ForwardedHostedServiceIsTheSameInstanceAsTheTrigger()
    {
        using var factory = new NachosApiFactory { RunWorkerLoops = true };

        var hosted = factory.Services.GetServices<IHostedService>().OfType<DreamScheduler>().ShouldHaveSingleItem();

        ReferenceEquals(hosted, factory.Services.GetRequiredService<IDreamTrigger>()).ShouldBeTrue();
        ReferenceEquals(hosted, factory.Services.GetRequiredService<DreamScheduler>()).ShouldBeTrue();
        hosted.ExecuteTask.ShouldNotBeNull("the host started the forwarded instance");
    }

    /// <summary>(guard) The factory removes the scheduler's hosted forward, not every hosted-service factory descriptor.</summary>
    [Fact]
    public void OnlyTheHostedForwardIsRemoved()
    {
        var unrelated = new UnrelatedHostedService();
        using var factory = new UnrelatedHostedServiceFactory(unrelated);

        var started = factory.Services.GetServices<IHostedService>().ToList();

        started.ShouldContain(service => ReferenceEquals(service, unrelated));
        started.ShouldNotContain(service => service is DreamScheduler || service is QueueConsumerService || service is ReconcilerService);
        factory.Registered.ShouldContain(descriptor => descriptor.ServiceType == typeof(DreamScheduler));
        factory.Registered.ShouldContain(descriptor => descriptor.ServiceType == typeof(IDreamTrigger));
        factory.Services.GetRequiredService<IDreamTrigger>().ShouldBeSameAs(factory.Services.GetRequiredService<DreamScheduler>());
    }

    /// <summary>
    /// A second call adds nothing, and an unrelated keyed <see cref="DreamScheduler"/> does not count as an earlier call.
    /// </summary>
    [Fact]
    public void AddDreamSchedulerTwiceRegistersOneHostedForward()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<DreamScheduler>("elsewhere");

        DreamSchedulerRegistration.AddDreamScheduler(services);
        DreamSchedulerRegistration.AddDreamScheduler(services);

        services.Where(DreamSchedulerRegistration.IsHostedForward).ShouldHaveSingleItem();
        services.Where(descriptor => descriptor.ServiceType == typeof(DreamScheduler) && !descriptor.IsKeyedService)
            .ShouldHaveSingleItem();
        services.Where(descriptor => descriptor.ServiceType == typeof(IDreamTrigger)).ShouldHaveSingleItem();
    }

    /// <summary>Adds an unrelated hosted-service factory descriptor before the base factory's removal clause runs.</summary>
    private sealed class UnrelatedHostedServiceFactory(IHostedService unrelated) : NachosApiFactory
    {
        /// <summary>The descriptors once every test-service clause has run.</summary>
        public IReadOnlyList<ServiceDescriptor> Registered { get; private set; } = [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Test-service clauses run in registration order, so this one runs before the base factory's removal.
            builder.ConfigureTestServices(services => services.AddSingleton(_ => unrelated));
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => Registered = [.. services]);
        }
    }

    private sealed class UnrelatedHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
