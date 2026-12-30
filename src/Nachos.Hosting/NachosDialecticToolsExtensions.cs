using Microsoft.Extensions.DependencyInjection.Extensions;
using Nachos.Core.Dialectic.Tools;

namespace Microsoft.Extensions.DependencyInjection;

internal static class NachosDialecticToolsExtensions
{
    /// <summary>
    /// Registers the dialectic tools and their toolset, all scoped: the tools read through scoped memory services, and
    /// the toolset holds the tools, so a longer lifetime would capture them.
    /// </summary>
    public static IServiceCollection AddNachosDialecticTools(this IServiceCollection services)
    {
        services.TryAddScoped<DialecticToolset>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, SearchConclusionsTool>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, GetReasoningChainTool>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, SearchMessagesTool>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, GrepMessagesTool>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, GetMessagesByDateRangeTool>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, SearchMessagesTemporalTool>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDialecticTool, GetConclusionContextTool>());
        return services;
    }
}
