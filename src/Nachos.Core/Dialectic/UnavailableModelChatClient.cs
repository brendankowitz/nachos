using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Nachos.Abstractions;
using Nachos.Core.Llm;

namespace Nachos.Core.Dialectic;

/// <summary>
/// Turns a chat model's transient failure (<see cref="ProviderFailure.IsTransient"/>) into a
/// <see cref="ServiceUnavailableException"/> with a retry delay, as a transient embedding failure is. Other failures pass
/// unchanged. It owns nothing: the pipeline under it is shared, so it is never disposed.
/// </summary>
internal sealed class UnavailableModelChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (ProviderFailure.IsTransient(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await updates.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (Exception error) when (ProviderFailure.IsTransient(error, cancellationToken))
            {
                throw Unavailable(error);
            }

            yield return updates.Current;
        }
    }

    private static ServiceUnavailableException Unavailable(Exception error) =>
        new("The chat model is unavailable; retry the chat later.", error, RetryAfter);
}
