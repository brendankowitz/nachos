using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nachos.Abstractions.Stores;
using Nachos.Hosting;
using NSubstitute;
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
        var original = services.Single(d => d.ServiceType == typeof(IMemoryStore));
        IMemoryStore? inner = null;
        var wrapper = Substitute.For<IMemoryStore>();
        services.Replace(ServiceDescriptor.Singleton<IMemoryStore>(provider =>
        {
            inner = (IMemoryStore)original.ImplementationFactory!(provider);
            wrapper.Workspaces.Returns(inner.Workspaces);
            return wrapper;
        }));

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<IMemoryStore>();

        resolved.ShouldBeSameAs(wrapper);
        inner.ShouldBeOfType<InMemoryMemoryStore>();
        resolved.Workspaces.ShouldBeSameAs(inner.Workspaces);
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public void ARegisterThatThrows_RestoresTheDescriptorsAndTheSelection(string failingProvider)
    {
        var builder = new NachosBuilder(new ServiceCollection());
        builder.SelectStorageProvider("first", s => s.AddSingleton<First>());
        var before = builder.Services.ToList();

        Should.Throw<InvalidOperationException>(() => builder.SelectStorageProvider(failingProvider, s =>
        {
            s.RemoveAll<First>();
            s.AddSingleton<Second>();
            throw new InvalidOperationException("register failed");
        }));

        builder.Services.ShouldBe(before);
        builder.SelectStorageProvider("third", _ => { });
        builder.Services.ShouldNotContain(d => d.ServiceType == typeof(First));
    }

    [Fact]
    public void CopiedDescriptors_DoNotShareTheSelection()
    {
        var original = new NachosBuilder(new ServiceCollection());
        original.SelectStorageProvider("first", s => s.AddSingleton<First>());
        var copy = new ServiceCollection();
        foreach (var descriptor in original.Services)
            copy.Add(descriptor);

        new NachosBuilder(copy).SelectStorageProvider("second", _ => { });
        original.SelectStorageProvider("third", _ => { });

        original.Services.ShouldNotContain(d => d.ServiceType == typeof(First));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public void SelectingInsideRegister_Throws_AndChangesNothing(string nested)
    {
        var services = new ServiceCollection();
        var builder = new NachosBuilder(services);
        var before = services.ToList();

        var thrown = Should.Throw<InvalidOperationException>(() => builder.SelectStorageProvider("first", s =>
            new NachosBuilder(s).SelectStorageProvider(nested, _ => { })));

        thrown.Message.ShouldContain("register");
        services.ShouldBe(before);
        builder.SelectStorageProvider("second", s => s.AddSingleton<Second>());
        services.ShouldContain(d => d.ServiceType == typeof(Second));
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
