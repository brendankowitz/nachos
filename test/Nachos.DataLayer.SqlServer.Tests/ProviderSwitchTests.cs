using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Schema;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory;
using Nachos.DataLayer.SqlServer.Schema;
using Nachos.Hosting;
using Shouldly;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary><c>UseX().UseY()</c>: the last selected provider wins entirely. No database is needed.</summary>
public sealed class ProviderSwitchTests
{
    private const string NotDurable = "in-memory provider is not durable";

    private static void UseUnusedSqlServer(NachosBuilder nachos) =>
        nachos.UseSqlServer(options => options.ConnectionString = "Server=unused;Database=unused");

    private static void UseMemory(NachosBuilder nachos) => nachos.UseInMemory();

    private static ServiceCollection Select(bool separateCalls, params Action<NachosBuilder>[] providers)
    {
        var services = new ServiceCollection();
        if (separateCalls)
        {
            foreach (var provider in providers)
                services.AddNachos(provider);
        }
        else
        {
            services.AddNachos(nachos =>
            {
                foreach (var provider in providers)
                    provider(nachos);
            });
        }

        return services;
    }

    private static List<Type> HostedServiceTypes(IServiceProvider provider) =>
        provider.GetServices<IHostedService>().Select(service => service.GetType()).ToList();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UseInMemory_AfterUseSqlServer_LeavesNoSqlServerServices(bool separateCalls)
    {
        var services = Select(separateCalls, UseUnusedSqlServer, UseMemory);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IMemoryStore>().ShouldBeOfType<InMemoryMemoryStore>();
        HostedServiceTypes(provider).ShouldNotContain(type => type.Assembly == typeof(SqlMemoryStore).Assembly);
        provider.GetService<ISchemaManager>().ShouldBeNull();
        provider.GetService<SchemaGate>().ShouldBeNull();
        provider.GetService<SqlServerOptions>().ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UseSqlServer_AfterUseInMemory_LeavesNoInMemoryServices(bool separateCalls)
    {
        var services = Select(separateCalls, UseMemory, UseUnusedSqlServer);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IMemoryStore>().ShouldBeOfType<SqlMemoryStore>();
        HostedServiceTypes(provider).ShouldNotContain(type => type.Assembly == typeof(InMemoryMemoryStore).Assembly);
    }

    [Fact]
    public void SwitchingBack_RegistersTheProviderOnceAgain()
    {
        var services = Select(separateCalls: false, UseUnusedSqlServer, UseMemory, UseUnusedSqlServer);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetServices<IMemoryStore>().ShouldHaveSingleItem().ShouldBeOfType<SqlMemoryStore>();
        HostedServiceTypes(provider).Count(type => type.Assembly == typeof(SqlMemoryStore).Assembly).ShouldBe(1);
    }

    [Fact]
    public void UseSqlServer_Twice_KeepsOneHostedServiceAndAmendsTheOptions()
    {
        var services = Select(
            separateCalls: true,
            UseUnusedSqlServer,
            nachos => nachos.UseSqlServer(options => options.AutomaticSchemaDeploymentEnabled = true));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        HostedServiceTypes(provider).Count(type => type.Assembly == typeof(SqlMemoryStore).Assembly).ShouldBe(1);
        var options = provider.GetRequiredService<SqlServerOptions>();
        options.ConnectionString.ShouldBe("Server=unused;Database=unused");
        options.AutomaticSchemaDeploymentEnabled.ShouldBeTrue();
    }

    [Fact]
    public void ApplicationRegistrations_AndSharedServices_SurviveASwitch()
    {
        var before = new ApplicationService();
        var after = new ApplicationService();
        var services = new ServiceCollection();
        services.AddSingleton<IHostedService>(before);
        // A bare builder: AddNachos registers TimeProvider itself, which would hide its removal.
        var nachos = new NachosBuilder(services);
        UseUnusedSqlServer(nachos);
        services.AddSingleton<IHostedService>(after);
        UseMemory(nachos);
        using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().ToList();
        hosted.ShouldContain(before);
        hosted.ShouldContain(after);
        provider.GetService<TimeProvider>().ShouldNotBeNull();
        provider.GetService<ILogger<ProviderSwitchTests>>().ShouldNotBeNull();
    }

    [Fact]
    public void ARegistrationInsideConfigure_SurvivesASwitch()
    {
        var application = new ApplicationService();
        var services = new ServiceCollection();
        services.AddNachos(nachos =>
        {
            nachos.UseSqlServer(options =>
            {
                options.ConnectionString = "Server=unused;Database=unused";
                nachos.Services.AddSingleton<IHostedService>(application);
            });
            nachos.UseInMemory();
        });
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IHostedService>().ShouldContain(application);
        provider.GetService<SqlServerOptions>().ShouldBeNull();
    }

    [Fact]
    public void AThrowingConfigure_KeepsTheEarlierStore_AndLeavesNothingBehind()
    {
        var services = new ServiceCollection();
        var nachos = new NachosBuilder(services);
        nachos.UseInMemory();
        var before = services.ToList();

        Should.Throw<InvalidOperationException>(() =>
            nachos.UseSqlServer(_ => throw new InvalidOperationException("bad configuration")));

        services.ShouldBe(before);
        nachos.UseInMemory();
        services.ShouldNotContain(d => d.ServiceType == typeof(SqlServerOptions));
        services.ShouldContain(d => d.ServiceType == typeof(IMemoryStore));
    }

    [Fact]
    public void AnApplicationFactoryForTheOptions_DoesNotReplaceTheConfiguredOnes()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => new SqlServerOptions { ConnectionString = "Server=app;Database=unused" });
        services.AddNachos(UseUnusedSqlServer);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<SqlServerOptions>().ConnectionString.ShouldBe("Server=unused;Database=unused");
    }

    [Fact]
    public void AKeyedApplicationRegistrationOfTheOptions_DoesNotHideTheConfiguredOnes()
    {
        var keyed = new SqlServerOptions { ConnectionString = "Server=app;Database=unused" };
        var services = new ServiceCollection();
        services.AddKeyedSingleton("app", keyed);
        services.AddNachos(UseUnusedSqlServer);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<SqlServerOptions>().ConnectionString.ShouldBe("Server=unused;Database=unused");
        provider.GetRequiredKeyedService<SqlServerOptions>("app").ShouldBeSameAs(keyed);
        keyed.ConnectionString.ShouldBe("Server=app;Database=unused");
    }

    [Fact]
    public async Task HostStart_UseSqlServer_ConnectsToTheServer()
    {
        // The control for the test below: the same host does reach this listener while SQL Server is selected.
        using var listener = Listen();
        var accepted = listener.AcceptTcpClientAsync();
        using var host = BuildHost(new LogSink(), UseSqlServerAt(listener));

        await host.StartAsync();

        using var client = await accepted.WaitAsync(TimeSpan.FromSeconds(30));
        client.Close();
        await host.StopAsync();
    }

    [Fact]
    public async Task HostStart_UseSqlServerThenUseInMemory_NeverConnectsToTheServer()
    {
        using var listener = Listen();
        using var host = BuildHost(new LogSink(), UseSqlServerAt(listener), UseMemory);

        await host.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(2));

        listener.Pending().ShouldBeFalse();
        await host.StopAsync();
    }

    [Fact]
    public async Task HostStart_UseInMemoryThenUseSqlServer_LogsNoDurabilityWarning()
    {
        using var listener = Listen();
        var sink = new LogSink();
        using var host = BuildHost(sink, UseMemory, UseSqlServerAt(listener));

        await host.StartAsync();
        await host.StopAsync();

        sink.Messages.ShouldNotContain(message => message.Contains(NotDurable));
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static Action<NachosBuilder> UseSqlServerAt(TcpListener listener)
    {
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return nachos => nachos.UseSqlServer(options => options.ConnectionString =
            $"Server=tcp:127.0.0.1,{port};Database=unused;User ID=unused;Password=unused;Encrypt=False;Connect Timeout=2");
    }

    private static IHost BuildHost(LogSink sink, params Action<NachosBuilder>[] providers)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Logging.ClearProviders().AddProvider(sink);
        builder.Services.AddNachos(nachos =>
        {
            foreach (var provider in providers)
                provider(nachos);
        });
        return builder.Build();
    }

    private sealed class ApplicationService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class LogSink : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
