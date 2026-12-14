using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace Nachos.Core.Llm;

/// <summary>Carries the agent, workspace and prompt of an LLM call so telemetry spans can be attributed.</summary>
public static class AgentCallTags
{
    public const string AgentTag = "nachos.agent";
    public const string WorkspaceTag = "nachos.workspace";

    /// <summary>The prompt id and version, <c>{Id}@{Version}</c>, so token use can be attributed per prompt version.</summary>
    public const string PromptTag = "nachos.prompt";

    /// <summary>The profile that answered the call; set on the span by the pipeline, never by the caller.</summary>
    public const string ProfileTag = "nachos.llm.profile";

    /// <summary>The OpenTelemetry GenAI semantic-convention tag, set by Microsoft.Extensions.AI on each span it starts.</summary>
    private const string OperationNameTag = "gen_ai.operation.name";

    private const string ChatOperation = "chat";

    /// <summary>
    /// The span the OpenTelemetry client started for the current chat call, or null when there is none: the pipeline tags only
    /// that span, so a caller's own span (or the embedding span of the same source) is never written to when no listener
    /// makes OpenTelemetry start one.
    /// </summary>
    internal static Activity? ChatActivity() =>
        Activity.Current is { } activity
        && activity.Source.Name == NachosChatClients.TelemetrySourceName
        && activity.GetTagItem(OperationNameTag) as string == ChatOperation
            ? activity
            : null;

    public static ChatOptions CreateOptions(string agent, string workspaceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(agent);
        ArgumentException.ThrowIfNullOrEmpty(workspaceId);
        return new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AgentTag] = agent,
                [WorkspaceTag] = workspaceId,
            },
        };
    }

    /// <summary>As <see cref="CreateOptions(string, string)"/>, also tagging the call with <paramref name="prompt"/>.</summary>
    public static ChatOptions CreateOptions(string agent, string workspaceId, PromptTemplate prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var options = CreateOptions(agent, workspaceId);
        options.AdditionalProperties![PromptTag] = $"{prompt.Id}@{prompt.Version}";
        return options;
    }
}
