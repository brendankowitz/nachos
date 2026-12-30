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
    /// listener, or the span was sampled out). That span comes from the client's own <see cref="ActivitySource"/> instance,
    /// the one the invocation carries (see <see cref="BeginInvocation"/>), and its parent is the activity that was current
    /// when the invocation began, so a caller's span, an enclosing chat span, or a span from another source that merely shares
    /// the <see cref="NachosChatClients.TelemetrySourceName"/> name is never written to. Identity, not the GenAI tags, picks
    /// the span: Microsoft.Extensions.AI adds those only when all data is requested, and a propagation-only span has none.
    /// Outside any invocation this is null.
    /// </summary>
    internal static Activity? InvocationSpan() =>
        CurrentInvocation.Value is { } invocation && Activity.Current is { } activity && invocation.Started(activity)
            ? activity
            : null;

    /// <summary>
    /// Begins a pipeline invocation, capturing <see cref="Activity.Current"/> as the activity its OpenTelemetry span will be
    /// started under; it must be called immediately outside the OpenTelemetry client, with <paramref name="source"/> the
    /// source that client starts its spans from. Disposing the result restores the enclosing invocation, if any.
    /// </summary>
    internal static IDisposable BeginInvocation(ActivitySource? source) => new Invocation(source).Enter();

    /// <summary>One pass through the chat pipeline, created where it begins so it captures the activity enclosing it.</summary>
    /// <param name="source">
    /// The source the pass's OpenTelemetry client starts its span from, or null when the pipeline exposes none; then no
    /// activity is this pass's span and nothing is tagged.
    /// </param>
    internal sealed class Invocation(ActivitySource? source)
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

        /// <summary>
        /// Whether <paramref name="activity"/> is the span the OpenTelemetry client started for this pass: the client's own
        /// source instance, so never a same-named one, and a direct child of the enclosing activity, so never that activity
        /// or a span below this pass's own.
        /// </summary>
        public bool Started(Activity activity) => activity.Source == source && activity.Parent == _enclosing;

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
