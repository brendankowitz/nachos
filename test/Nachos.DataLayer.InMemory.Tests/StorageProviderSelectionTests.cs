using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Stores;
using Nachos.Hosting;
using Shouldly;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary><see cref="NachosBuilder.SelectStorageProvider"/>: what a switch removes and what it leaves.</summary>
public sealed class StorageProviderSelectionTests
{
    private sealed class First;

    private sealed class Second;

    [Fact]
    public void ADifferentProvider_RemovesOnlyWhatThePreviousOneAdded()
    {
        var services = new ServiceCollection();
        services.AddSingleton("application");

        new NachosBuilder(services).SelectStorageProvider("first", s => s.AddSingleton<First>());
        new NachosBuilder(services).SelectStorageProvider("second", s => s.AddSingleton<Second>());

        services.ShouldNotContain(d => d.ServiceType == typeof(First));
        services.ShouldContain(d => d.ServiceType == typeof(Second));
        services.ShouldContain(d => d.ServiceType == typeof(string));
    }

    [Fact]
    public void TheSameProviderAgain_RemovesNothing_AndALaterSwitchRemovesBothCalls()
    {
        var builder = new NachosBuilder(new ServiceCollection());

        builder.SelectStorageProvider("first", s => s.AddSingleton<First>());
        builder.SelectStorageProvider("first", s => s.AddSingleton<Second>());
        builder.Services.ShouldContain(d => d.ServiceType == typeof(First));

        builder.SelectStorageProvider("second", _ => { });
        builder.Services.ShouldNotContain(d => d.ServiceType == typeof(First) || d.ServiceType == typeof(Second));
    }

    [Fact]
    public void AStoreWrappedAfterSelection_IsStillResolved()
    {
        var services = new ServiceCollection();
        services.AddNachos(nachos => nachos.UseInMemory());
        var wrapper = new InMemoryMemoryStore(TimeProvider.System);
        services.AddSingleton<IMemoryStore>(wrapper);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IMemoryStore>().ShouldBeSameAs(wrapper);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void ABlankName_Throws(string name)
    {
        var builder = new NachosBuilder(new ServiceCollection());

        Should.Throw<ArgumentException>(() => builder.SelectStorageProvider(name, _ => { })).ParamName.ShouldBe("provider");
    }
}
