using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Nachos.Core.Dreaming;

namespace Nachos.Hosting;

/// <summary>
/// Registers the one <see cref="DreamScheduler"/> of a host in both its roles (D41): the hosted service that scans and the
/// <see cref="IDreamTrigger"/> the deriver pokes. Registering it by type in each role would create two schedulers, so both
/// roles are factory descriptors that forward to the one singleton.
/// </summary>
public static class DreamSchedulerRegistration
{
    /// <summary>
    /// Adds the <see cref="DreamScheduler"/> singleton, replaces any <see cref="IDreamTrigger"/> (such as the
    /// <see cref="NoOpDreamTrigger"/> that <c>AddDeriver</c> adds) with a forward to it, and adds a hosted-service forward to it.
    /// A second call changes nothing.
    /// </summary>
    public static IServiceCollection AddDreamScheduler(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(DreamScheduler)))
        {
            return services;
        }

        services.AddSingleton<DreamScheduler>();
        services.Replace(new ServiceDescriptor(typeof(IDreamTrigger), ForwardToScheduler, ServiceLifetime.Singleton));
        services.Add(new ServiceDescriptor(typeof(IHostedService), ForwardToScheduler, ServiceLifetime.Singleton));
        return services;
    }

    /// <summary>
    /// True for the hosted-service forward that <see cref="AddDreamScheduler"/> adds, which a test host removes to keep the
    /// scheduler from running while the trigger still resolves. Its descriptor has no implementation type, so it cannot be
    /// matched by type.
    /// </summary>
    public static bool IsHostedForward(ServiceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        // A keyed descriptor throws on ImplementationType, so it is ruled out first.
        return descriptor.ServiceType == typeof(IHostedService)
            && !descriptor.IsKeyedService
            && descriptor.ImplementationType is null
            && descriptor.ImplementationFactory?.Method.DeclaringType == typeof(DreamSchedulerRegistration);
    }

    private static DreamScheduler ForwardToScheduler(IServiceProvider provider) => provider.GetRequiredService<DreamScheduler>();
}
