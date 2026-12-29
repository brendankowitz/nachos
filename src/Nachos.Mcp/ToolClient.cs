using System.Text.Json;
using Nachos.Abstractions;

namespace Nachos.Mcp;

/// <summary>
/// The client the tools call, which the host registers per scope. It must act with the caller's own credential. It is a type
/// of its own because a host may also register an <see cref="INachosClient"/> that skips authorization: the tools cannot
/// resolve that one by accident, and a host that registers nothing gets an error instead of an unrestricted read.
/// </summary>
public sealed class ToolClient(INachosClient client)
{
    internal async Task<T> CallAsync<T>(Func<INachosClient, Task<T>> call)
    {
        try
        {
            return await call(client).ConfigureAwait(false);
        }
        catch (JsonException error)
        {
            // An unreadable response is an internal failure; a JsonException outside this call means unreadable arguments.
            throw new InvalidOperationException("The Nachos response could not be read.", error);
        }
    }
}
