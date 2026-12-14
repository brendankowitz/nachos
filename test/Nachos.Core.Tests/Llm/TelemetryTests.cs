using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Nachos.Core.Llm;
using Nachos.Testing;

namespace Nachos.Core.Tests.Llm;

// This class registers name-based Nachos.Llm listeners, which would make OpenTelemetry start a chat span and defeat the
// no-listener case in NoChatSpan_LeavesTheEnclosingSpanUntagged. Serialising the classes keeps them from overlapping;
// that test's HasListeners() precondition guards against any other name-based listener.
[Collection("Nachos.Llm activity source")]
public sealed class TelemetryTests
{
    [Fact]
    public async Task TokenUsageCarriesAgentAndWorkspaceTags()
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NachosChatClients.TelemetrySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        var provider = new ScriptedChatClient().EnqueueText("ok", new UsageDetails { InputTokenCount = 12, OutputTokenCount = 3 });
        var options = new LlmOptions { Profiles = { [LlmOptions.DefaultProfileName] = new ModelProfile() } };
        using var clients = new NachosChatClients(options, _ => provider, NullLogger.Instance);

        await clients.ForAgent("deriver").GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            AgentCallTags.CreateOptions("deriver", workspaceName),
            CancellationToken.None);

        var span = spans
            .Where(activity => activity.GetTagItem(AgentCallTags.WorkspaceTag) as string == workspaceName)
            .ShouldHaveSingleItem();
        span.GetTagItem("gen_ai.usage.input_tokens").ShouldBe(12);
        span.GetTagItem("gen_ai.usage.output_tokens").ShouldBe(3);
        span.GetTagItem("gen_ai.operation.name").ShouldBe("chat");
        span.GetTagItem(AgentCallTags.AgentTag).ShouldBe("deriver");
        span.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBe(workspaceName);
    }

    [Fact]
    public async Task SingleProfile_TaggedOnSpan()
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        using var spans = Listen();
        var options = new LlmOptions
        {
            Profiles = { [LlmOptions.DefaultProfileName] = new ModelProfile(), ["solo"] = new ModelProfile() },
            Agents = { ["deriver"] = "solo" },
        };
        using var clients = new NachosChatClients(options, _ => new ScriptedChatClient().EnqueueText("ok"), NullLogger.Instance);

        await clients.ForAgent("deriver").GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            AgentCallTags.CreateOptions("deriver", workspaceName),
            CancellationToken.None);

        SpanOf(spans, workspaceName).GetTagItem(AgentCallTags.ProfileTag).ShouldBe("solo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallbackChain_TagsTheAnsweringProfileOnTheSpan(bool streaming)
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        using var spans = Listen();
        var options = new LlmOptions
        {
            Profiles =
            {
                ["fast"] = new ModelProfile { Model = "a", Fallback = "big" },
                ["big"] = new ModelProfile { Model = "b" },
            },
        };
        using var clients = new NachosChatClients(options, profile => profile.Model == "a"
            ? new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, System.Net.HttpStatusCode.TooManyRequests))
            : new ScriptedChatClient().EnqueueStream("o", "k"), NullLogger.Instance);
        var callOptions = AgentCallTags.CreateOptions("deriver", workspaceName);

        if (streaming)
        {
            await foreach (var _ in clients.ForProfile("fast").GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], callOptions, CancellationToken.None))
            {
            }
        }
        else
        {
            await clients.ForProfile("fast").GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], callOptions, CancellationToken.None);
        }

        SpanOf(spans, workspaceName).GetTagItem(AgentCallTags.ProfileTag).ShouldBe("big");
    }

    [Fact]
    public async Task PromptTag_OnSpan()
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        using var spans = Listen();
        var prompt = PromptTemplate.Parse("---\nid: dialectic\nversion: 1\n---\nBody.\n");
        var options = new LlmOptions { Profiles = { [LlmOptions.DefaultProfileName] = new ModelProfile() } };
        using var clients = new NachosChatClients(options, _ => new ScriptedChatClient().EnqueueText("ok"), NullLogger.Instance);

        await clients.ForAgent("deriver").GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            AgentCallTags.CreateOptions("deriver", workspaceName, prompt),
            CancellationToken.None);

        var span = SpanOf(spans, workspaceName);
        span.GetTagItem(AgentCallTags.PromptTag).ShouldBe("dialectic@1");
        span.GetTagItem(AgentCallTags.AgentTag).ShouldBe("deriver");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NoChatSpan_LeavesTheEnclosingSpanUntagged(bool fallbackChain, bool streaming)
    {
        var prompt = PromptTemplate.Parse("---\nid: dialectic\nversion: 1\n---\nBody.\n");
        var options = fallbackChain
            ? new LlmOptions
            {
                Profiles =
                {
                    ["first"] = new ModelProfile { Model = "a", Fallback = "second" },
                    ["second"] = new ModelProfile { Model = "b" },
                },
            }
            : new LlmOptions { Profiles = { ["first"] = new ModelProfile() } };
        using var clients = new NachosChatClients(options, _ => new ScriptedChatClient().EnqueueStream("o", "k"), NullLogger.Instance);

        // Nothing listens to the Nachos.Llm source, so OpenTelemetry starts no chat span and the parent stays current.
        clients.ForProfile("first").GetService<ActivitySource>().ShouldNotBeNull().HasListeners().ShouldBeFalse();
        using var parentSource = new ActivitySource($"parent-{Guid.NewGuid():N}");
        using var parentListener = new ActivityListener
        {
            ShouldListenTo = source => source == parentSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(parentListener);
        using var parent = parentSource.StartActivity("unrelated");
        parent.ShouldNotBeNull();
        var callOptions = AgentCallTags.CreateOptions("deriver", "ws", prompt);

        if (streaming)
        {
            await foreach (var _ in clients.ForProfile("first").GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], callOptions, CancellationToken.None))
            {
            }
        }
        else
        {
            await clients.ForProfile("first").GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], callOptions, CancellationToken.None);
        }

        Activity.Current.ShouldBeSameAs(parent);
        parent.GetTagItem(AgentCallTags.AgentTag).ShouldBeNull();
        parent.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBeNull();
        parent.GetTagItem(AgentCallTags.PromptTag).ShouldBeNull();
        parent.GetTagItem(AgentCallTags.ProfileTag).ShouldBeNull();
    }

    private static SpanListener Listen() => new();

    private static Activity SpanOf(SpanListener listener, string workspaceName) => listener.Spans
        .Where(activity => activity.GetTagItem(AgentCallTags.WorkspaceTag) as string == workspaceName)
        .ShouldHaveSingleItem();

    private sealed class SpanListener : IDisposable
    {
        private readonly ActivityListener _listener;

        public SpanListener()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == NachosChatClients.TelemetrySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = Spans.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<Activity> Spans { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
