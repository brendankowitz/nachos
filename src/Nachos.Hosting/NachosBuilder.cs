using Microsoft.Extensions.DependencyInjection;

namespace Nachos.Hosting;

/// <summary>Provider extensions register their stores through <see cref="Services"/>.</summary>
public sealed class NachosBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>
    /// Makes <paramref name="provider"/> the storage provider: the descriptors that a previously selected, different
    /// provider added are removed, then <paramref name="register"/> runs. The selection is kept in
    /// <see cref="Services"/>, so it holds across several <c>AddNachos</c> calls on the same collection.
    /// </summary>
    /// <remarks>
    /// Only what <paramref name="register"/> adds is owned by the provider and removed on a later switch. Register
    /// anything shared with the application (logging, <see cref="TimeProvider"/>) outside it. Selecting the same
    /// provider again removes nothing.
    /// </remarks>
    /// <param name="provider">A name that identifies the provider.</param>
    /// <param name="register">Adds the provider's registrations to the collection it is given.</param>
    public NachosBuilder SelectStorageProvider(string provider, Action<IServiceCollection> register)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(register);

        var selection = Services
            .Where(descriptor => descriptor.ServiceType == typeof(StorageProviderSelection))
            .Select(descriptor => (StorageProviderSelection)descriptor.ImplementationInstance!)
            .FirstOrDefault();
        if (selection is null)
        {
            selection = new StorageProviderSelection();
            Services.AddSingleton(selection);
        }

        if (selection.Provider != provider)
        {
            foreach (var descriptor in selection.Owned)
            {
                Services.Remove(descriptor);
            }

            selection.Owned.Clear();
            selection.Provider = provider;
        }

        var before = Services.ToHashSet();
        register(Services);
        selection.Owned.AddRange(Services.Where(descriptor => !before.Contains(descriptor)));
        return this;
    }

    private sealed class StorageProviderSelection
    {
        public string? Provider { get; set; }

        public List<ServiceDescriptor> Owned { get; } = [];
    }
}
