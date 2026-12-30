using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions;
using Nachos.Core.Llm;

namespace Nachos.Core.Dialectic;

/// <summary>
/// Turns a chat model's transient failure (<see cref="ProviderFailure.IsTransient"/>) into a
/// <see cref="ServiceUnavailableException"/> with a retry delay, as a transient embedding failure is, and a prompt the
/// provider's content filter refused (<see cref="ProviderFailure.IsContentFilterRejection"/>) into a
/// <see cref="NachosValidationException"/> with a fixed detail, logged without the provider's text. Other failures pass
/// unchanged. It owns nothing: the pipeline under it is shared, so it is never disposed.
/// </summary>
internal sealed partial class UnavailableModelChatClient(IChatClient inner, ILogger logger) : DelegatingChatClient(inner)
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
        catch (Exception error) when (ProviderFailure.IsContentFilterRejection(error))
        {
            throw Refused(error);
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
            catch (Exception error) when (ProviderFailure.IsContentFilterRejection(error))
            {
                throw Refused(error);
            }

            yield return updates.Current;
        }
    }

    private static ServiceUnavailableException Unavailable(Exception error) =>
        new("The chat model is unavailable; retry the chat later.", error, RetryAfter);

    private NachosValidationException Refused(Exception error)
    {
        PromptRefused(logger);
        return new NachosValidationException("The model provider's content filter refused this request.", error);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A chat request was refused by the model provider's content filter.")]
    private static partial void PromptRefused(ILogger logger);
}
