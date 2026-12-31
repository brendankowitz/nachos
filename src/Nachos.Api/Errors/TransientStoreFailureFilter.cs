using Nachos.Abstractions;
using Nachos.Abstractions.Stores;

namespace Nachos.Api.Errors;

/// <summary>
/// Answers 503 with <c>Retry-After</c> when the store fails in a way that a later try can fix
/// (<see cref="IMemoryStore.IsTransientFailure"/>), such as a wait for a lock that outlasted the store's own retries.
/// </summary>
/// <remarks>
/// Only for a route that a client may repeat without looking: a timeout can hide that the change was committed. A route that
/// creates something on every call must not have it.
/// </remarks>
internal sealed class TransientStoreFailureFilter(IMemoryStore store) : IEndpointFilter
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception ex) when (store.IsTransientFailure(ex) && !context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw new ServiceUnavailableException("The store is busy or briefly unavailable; retry shortly.", ex, RetryAfter);
        }
    }
}
