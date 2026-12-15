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
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Tag(options);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    private void Tag(ChatOptions? options)
    {
        var activity = AgentCallTags.ChatActivity();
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
