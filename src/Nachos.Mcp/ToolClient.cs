using System.Text.Json;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>
/// The client the tools call, which the host registers per scope. It must act with the caller's own credential. It is a type
/// of its own because a host may also register an <see cref="INachosClient"/> that skips authorization: the tools cannot
/// resolve that one by accident, and a host that registers nothing gets an error instead of an unrestricted read.
/// </summary>
public sealed class ToolClient(INachosClient client)
{
    /// <summary>
    /// The most bytes a host reads of one REST answer. It must hold the largest ordinary session context, about 12.6 MB; the
    /// rest is margin.
    /// </summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <param name="call">The request.</param>
    /// <param name="renamed">
    /// A member of the REST body whose argument here has another name, which the caller must read in an error about it.
    /// </param>
    internal async Task<T> CallAsync<T>(Func<INachosClient, Task<T>> call, (string Member, string Argument)? renamed = null)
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
        catch (RequestValidationException error) when (renamed is var (member, argument) && error.Errors.Any(e => At(e, member)))
        {
            throw new RequestValidationException([.. error.Errors.Select(e => At(e, member) ? e with { Loc = ["body", argument] } : e)], error);
        }

        static bool At(ValidationError error, string member) => error.Loc is ["body", string name] && name == member;
    }

    /// <summary>The same for a request that is answered without a body.</summary>
    internal Task CallAsync(Func<INachosClient, Task> call) => CallAsync(async c =>
    {
        await call(c).ConfigureAwait(false);
        return true;
    });
}
