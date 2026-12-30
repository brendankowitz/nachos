using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Nachos.Core.Llm;

/// <summary>
/// Copies <see cref="AgentCallTags"/> onto the OpenTelemetry chat span; it sits inside the OpenTelemetry client so the usage span carries them,
/// and writes nothing when no such span exists (see <see cref="AgentCallTags.ChatActivity"/>).
/// <paramref name="profileName"/> is the profile of a single-profile chain, which has no fallback client to tag it.
/// </summary>
internal sealed class AgentTagChatClient(IChatClient inner, string? profileName = null) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Tag(options);
        return HideAsync(() => base.GetResponseAsync(messages, options, cancellationToken));
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Tag(options);
        return HideAsync(() => base.GetStreamingResponseAsync(messages, options, cancellationToken), cancellationToken);
    }

    private static async Task<ChatResponse> HideAsync(Func<Task<ChatResponse>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception error) when (HiddenModelError.Hides(error))
        {
            throw Hidden(error);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> HideAsync(
        Func<IAsyncEnumerable<ChatResponseUpdate>> call, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IAsyncEnumerator<ChatResponseUpdate> updates;
        try
        {
            updates = call().GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception error) when (HiddenModelError.Hides(error))
        {
            throw Hidden(error);
        }

        await using (updates.ConfigureAwait(false))
        {
            while (true)
            {
                try
                {
                    if (!await updates.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (Exception error) when (HiddenModelError.Hides(error))
                {
                    throw Hidden(error);
                }

                yield return updates.Current;
            }
        }
    }

    private static HiddenModelError Hidden(Exception error)
    {
        AgentCallTags.InvocationSpan()?.SetTag(HiddenModelError.TypeTag, error.GetType().FullName);
        return new HiddenModelError(error);
    }

    private void Tag(ChatOptions? options)
    {
        var activity = AgentCallTags.InvocationSpan();
        if (activity is null)
        {
            return;
        }

        if (profileName is not null)
        {
            activity.SetTag(AgentCallTags.ProfileTag, profileName);
        }

        if (options?.AdditionalProperties is not { } properties)
        {
            return;
        }

        foreach (var tag in new[] { AgentCallTags.AgentTag, AgentCallTags.WorkspaceTag, AgentCallTags.PromptTag })
        {
            if (properties.TryGetValue(tag, out var value))
            {
                activity.SetTag(tag, value);
            }
        }
    }
}
