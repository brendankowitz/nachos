using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Nachos.Core.Dialectic;

/// <summary>
/// The <c>Nachos.Dialectic</c> activity source and meter: a <c>nachos.dialectic.tool</c> span per tool call, a
/// <c>nachos.dialectic.chat</c> span per chat request, the <c>nachos.dialectic.requests</c> counter
/// (<c>level</c>, <c>outcome</c>) and the <c>nachos.dialectic.tool_calls</c> histogram (<c>level</c>).
/// </summary>
public static class DialecticTelemetry
{
    public const string SourceName = "Nachos.Dialectic";

    /// <summary>The request was answered with content (text or a validated JSON object).</summary>
    public const string Answered = "answered";

    /// <summary>The text answer was cut at the model's output limit and returned as far as it got.</summary>
    public const string Truncated = "truncated";

    /// <summary>Nothing was read, so the answer is <c>content: null</c> (D7).</summary>
    public const string NothingRead = "nothing_read";

    /// <summary>The model's structured answer did not match <c>response_format</c> (422).</summary>
    public const string StructuredInvalid = "structured_invalid";

    /// <summary>The request failed or was cancelled before it was answered.</summary>
    public const string Failed = "failed";

    internal static ActivitySource Source { get; } = new(SourceName);

    internal static Meter Meter { get; } = new(SourceName);

    private static Counter<long> Requests { get; } = Meter.CreateCounter<long>(
        "nachos.dialectic.requests", "{request}", "Chat requests, by reasoning level and outcome.");

    private static Histogram<int> ToolCalls { get; } = Meter.CreateHistogram<int>(
        "nachos.dialectic.tool_calls", "{call}",
        "Tool calls the tool loop began to answer per chat request, by reasoning level.");

    /// <summary>Starts the request's <c>nachos.dialectic.chat</c> span; disposing the scope records the instruments.</summary>
    internal static ChatScope StartChat(string workspaceName, ReasoningLevel level, string prompt) =>
        new(workspaceName, ReasoningLevels.Name(level), prompt);

    /// <summary>
    /// One chat request's span and instruments. Its outcome is <see cref="Failed"/> until the request sets another, so a
    /// request that throws or is abandoned is counted as failed.
    /// </summary>
    internal sealed class ChatScope : IDisposable
    {
        private readonly Activity? _activity;
        private readonly string _level;

        public ChatScope(string workspaceName, string level, string prompt)
        {
            _level = level;
            _activity = Source.StartActivity("nachos.dialectic.chat");
            _activity?.SetTag(Llm.AgentCallTags.AgentTag, DialecticService.AgentName);
            _activity?.SetTag(Llm.AgentCallTags.WorkspaceTag, workspaceName);
            _activity?.SetTag(Llm.AgentCallTags.PromptTag, prompt);
            _activity?.SetTag("nachos.dialectic.level", level);
        }

        public string Outcome { get; set; } = Failed;

        public int ToolCalls { get; set; }

        /// <summary>The request's W3C trace id, lower-case hex: this span's, else the current activity's, else null (D4).</summary>
        public string? TraceId => (_activity ?? Activity.Current) is { IdFormat: ActivityIdFormat.W3C } activity
            ? activity.TraceId.ToHexString()
            : null;

        public void Dispose()
        {
            var level = new KeyValuePair<string, object?>("level", _level);
            Requests.Add(1, level, new KeyValuePair<string, object?>("outcome", Outcome));
            DialecticTelemetry.ToolCalls.Record(ToolCalls, level);
            if (_activity is null)
            {
                return;
            }

            _activity.SetTag("nachos.dialectic.outcome", Outcome);
            _activity.SetTag("nachos.dialectic.tool_calls", ToolCalls);
            if (Outcome == Failed)
            {
                _activity.SetStatus(ActivityStatusCode.Error);
            }

            _activity.Dispose();
        }
    }
}
