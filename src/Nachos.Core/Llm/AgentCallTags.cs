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
