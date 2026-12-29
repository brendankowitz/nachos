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
    /// provider again removes nothing. If <paramref name="register"/> throws, <see cref="Services"/> and the selection
    /// are restored to what they were, and the exception is rethrown.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Called from inside a <paramref name="register"/> callback.</exception>
    /// <param name="provider">A name that identifies the provider.</param>
    /// <param name="register">Adds the provider's registrations to the collection it is given.</param>
    public NachosBuilder SelectStorageProvider(string provider, Action<IServiceCollection> register)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(register);

        if (Services.Any(descriptor => descriptor.ServiceType == typeof(SelectionInProgress)))
        {
            throw new InvalidOperationException(
                "A storage provider cannot be selected from inside another provider's register callback.");
        }

        var snapshot = Services.ToList();
        var marker = snapshot.FirstOrDefault(descriptor => descriptor.ServiceType == typeof(StorageProviderSelection));
        var previous = (StorageProviderSelection?)marker?.ImplementationInstance;
        var reselected = previous?.Provider == provider;
        try
        {
            if (previous is not null && !reselected)
            {
                foreach (var descriptor in previous.Owned)
                {
                    Services.Remove(descriptor);
                }
            }

            var inProgress = ServiceDescriptor.Singleton(new SelectionInProgress());
            Services.Add(inProgress);
            var before = Services.ToHashSet();
            register(Services);
            Services.Remove(inProgress);
            var owned = Services.Where(descriptor => !before.Contains(descriptor)).ToList();
            if (reselected)
            {
                owned.AddRange(previous!.Owned.Where(before.Contains));
            }

            if (marker is not null)
            {
                Services.Remove(marker);
            }

            Services.AddSingleton(new StorageProviderSelection(provider, owned));
        }
        catch
        {
            Services.Clear();
            foreach (var descriptor in snapshot)
            {
                Services.Add(descriptor);
            }

            throw;
        }

        return this;
    }

    // Present only while a register callback runs.
    private sealed class SelectionInProgress;

    // Immutable, and replaced on each selection: collections that share copied descriptors share no state.
    private sealed record StorageProviderSelection(string Provider, IReadOnlyList<ServiceDescriptor> Owned);
}
