using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Nachos.Core.Llm;
using Nachos.Testing;

namespace Nachos.Core.Tests.Llm;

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
        span.GetTagItem(AgentCallTags.AgentTag).ShouldBe("deriver");
        span.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBe(workspaceName);
    }

    [Fact]
    public async Task SingleProfile_TaggedOnSpan()
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        var spans = Listen();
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

    [Fact]
    public async Task FallbackChain_TagsTheAnsweringProfileOnTheSpan()
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        var spans = Listen();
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
            : new ScriptedChatClient().EnqueueText("ok"), NullLogger.Instance);

        await clients.ForProfile("fast").GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            AgentCallTags.CreateOptions("deriver", workspaceName),
            CancellationToken.None);

        SpanOf(spans, workspaceName).GetTagItem(AgentCallTags.ProfileTag).ShouldBe("big");
    }

    [Fact]
    public async Task PromptTag_OnSpan()
    {
        var workspaceName = $"ws-{Guid.NewGuid():N}";
        var spans = Listen();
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

    private static ConcurrentQueue<Activity> Listen()
    {
        var spans = new ConcurrentQueue<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NachosChatClients.TelemetrySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        return spans;
    }

    private static Activity SpanOf(ConcurrentQueue<Activity> spans, string workspaceName) => spans
        .Where(activity => activity.GetTagItem(AgentCallTags.WorkspaceTag) as string == workspaceName)
        .ShouldHaveSingleItem();
}
