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

    private static readonly AsyncLocal<Invocation?> CurrentInvocation = new();

    /// <summary>
    /// The span the OpenTelemetry client started for the current pipeline invocation, or null when it started none (no
    /// listener, or the span was sampled out). That span is the <see cref="NachosChatClients.TelemetrySourceName"/> activity
    /// whose parent is the activity that was current when the invocation began (see <see cref="BeginInvocation"/>), so a
    /// caller's span, or an enclosing chat span of the same source, is never written to. Identity, not the GenAI tags, picks
    /// the span: Microsoft.Extensions.AI adds those only when all data is requested, and a propagation-only span has none.
    /// Outside any invocation this is null.
    /// </summary>
    internal static Activity? ChatActivity() =>
        CurrentInvocation.Value is { } invocation && Activity.Current is { } activity && invocation.Started(activity)
            ? activity
            : null;

    /// <summary>
    /// Begins a pipeline invocation, capturing <see cref="Activity.Current"/> as the activity its OpenTelemetry span will be
    /// started under; it must be called immediately outside the OpenTelemetry client. Disposing the result restores the
    /// enclosing invocation, if any.
    /// </summary>
    internal static IDisposable BeginInvocation() => new Invocation().Enter();

    /// <summary>One pass through the chat pipeline, created where it begins so it captures the activity enclosing it.</summary>
    internal sealed class Invocation
    {
        private readonly Activity? _enclosing = Activity.Current;

        /// <summary>
        /// Makes this the current invocation until the result is disposed. A streaming pass enters before each step of the
        /// inner stream, because an async iterator resumes in its caller's execution context rather than its own.
        /// </summary>
        public IDisposable Enter()
        {
            var scope = new Scope(CurrentInvocation.Value);
            CurrentInvocation.Value = this;
            return scope;
        }

        /// <summary>Whether <paramref name="activity"/> is the span the OpenTelemetry client started for this pass.</summary>
        public bool Started(Activity activity) =>
            activity != _enclosing
            && activity.Parent == _enclosing
            && activity.Source.Name == NachosChatClients.TelemetrySourceName;

        private sealed class Scope(Invocation? previous) : IDisposable
        {
            public void Dispose() => CurrentInvocation.Value = previous;
        }
    }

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
