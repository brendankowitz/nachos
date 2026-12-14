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
    private static readonly PromptTemplate Prompt = PromptTemplate.Parse("---\nid: dialectic\nversion: 1\n---\nBody.\n");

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SampledOutInnerCall_LeavesAnEnclosingSameSourceChatSpanUntagged(bool streaming)
    {
        using var clients = FallbackClients();
        var pipeline = clients.ForProfile("fast");
        var pipelineSource = pipeline.GetService<ActivitySource>().ShouldNotBeNull();
        using var enclosingSource = new ActivitySource(NachosChatClients.TelemetrySourceName);
        var pipelineSpans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == enclosingSource || source == pipelineSource,
            // The enclosing chat span is recorded; the inner call's span is sampled out, so OpenTelemetry starts none for it.
            Sample = (ref ActivityCreationOptions<ActivityContext> creation) =>
                creation.Source == enclosingSource ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = activity =>
            {
                if (activity.Source == pipelineSource)
                {
                    pipelineSpans.Enqueue(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var enclosing = enclosingSource.StartActivity("chat outer").ShouldNotBeNull();
        enclosing.SetTag("gen_ai.operation.name", "chat");

        await Call(pipeline, streaming, AgentCallTags.CreateOptions("deriver", "ws", Prompt));

        pipelineSpans.ShouldBeEmpty();
        Activity.Current.ShouldBeSameAs(enclosing);
        enclosing.GetTagItem(AgentCallTags.AgentTag).ShouldBeNull();
        enclosing.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBeNull();
        enclosing.GetTagItem(AgentCallTags.PromptTag).ShouldBeNull();
        enclosing.GetTagItem(AgentCallTags.ProfileTag).ShouldBeNull();
        enclosing.Events.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropagationOnlyChatSpan_CarriesTheNachosTagsAndTheFallbackEvent(bool streaming)
    {
        using var clients = FallbackClients();
        var pipeline = clients.ForProfile("fast");
        var pipelineSource = pipeline.GetService<ActivitySource>().ShouldNotBeNull();
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == pipelineSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        await Call(pipeline, streaming, AgentCallTags.CreateOptions("deriver", "ws", Prompt));

        var span = spans.ShouldHaveSingleItem();
        // A propagation-only span: Microsoft.Extensions.AI adds none of its GenAI tags to it.
        span.IsAllDataRequested.ShouldBeFalse();
        span.GetTagItem("gen_ai.operation.name").ShouldBeNull();
        span.GetTagItem(AgentCallTags.AgentTag).ShouldBe("deriver");
        span.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBe("ws");
        span.GetTagItem(AgentCallTags.PromptTag).ShouldBe("dialectic@1");
        span.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("big");
        span.Events.ShouldHaveSingleItem().Name.ShouldBe("nachos.llm.fallback");
    }

    [Fact]
    public async Task NestedInvocations_EachTagOnlyTheirOwnSpan()
    {
        var innerOptions = new LlmOptions { Profiles = { ["inner"] = new ModelProfile() } };
        using var innerClients = new NachosChatClients(
            innerOptions, _ => new ScriptedChatClient().EnqueueText("inner"), NullLogger.Instance);
        var innerPipeline = innerClients.ForProfile("inner");

        // The answering outer link makes its own Nachos call before answering, as a tool-using provider might.
        using var outerClients = new NachosChatClients(FallbackOptions(), profile => profile.Model == "a"
            ? new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, System.Net.HttpStatusCode.TooManyRequests))
            : new ChatClientBuilder(new ScriptedChatClient().EnqueueText("outer"))
                .Use(async (messages, options, next, cancellationToken) =>
                {
                    await innerPipeline.GetResponseAsync(
                        messages, AgentCallTags.CreateOptions("summarizer", "ws-inner"), cancellationToken);
                    await next(messages, options, cancellationToken);
                })
                .Build(), NullLogger.Instance);
        var outerPipeline = outerClients.ForProfile("fast");
        var sources = new[] { innerPipeline, outerPipeline }
            .Select(client => client.GetService<ActivitySource>().ShouldNotBeNull())
            .ToList();
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = sources.Contains,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        await outerPipeline.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], AgentCallTags.CreateOptions("deriver", "ws-outer"), CancellationToken.None);

        var inner = spans.Single(span => span.Source == sources[0]);
        var outer = spans.Single(span => span.Source == sources[1]);
        inner.Parent.ShouldBeSameAs(outer);
        inner.GetTagItem(AgentCallTags.AgentTag).ShouldBe("summarizer");
        inner.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBe("ws-inner");
        inner.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("inner");
        inner.Events.ShouldBeEmpty();
        outer.GetTagItem(AgentCallTags.AgentTag).ShouldBe("deriver");
        outer.GetTagItem(AgentCallTags.WorkspaceTag).ShouldBe("ws-outer");
        outer.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("big");
        outer.Events.ShouldHaveSingleItem().Name.ShouldBe("nachos.llm.fallback");
    }

    /// <summary>A two-link chain, fast then big, whose primary fails transiently on its one call so big answers.</summary>
    private static LlmOptions FallbackOptions() => new()
    {
        Profiles =
        {
            ["fast"] = new ModelProfile { Model = "a", Fallback = "big" },
            ["big"] = new ModelProfile { Model = "b" },
        },
    };

    private static NachosChatClients FallbackClients() => new(FallbackOptions(), profile => profile.Model == "a"
        ? new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, System.Net.HttpStatusCode.TooManyRequests))
        : new ScriptedChatClient().EnqueueStream("o", "k"), NullLogger.Instance);

    private static async Task Call(IChatClient client, bool streaming, ChatOptions options)
    {
        if (!streaming)
        {
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None);
            return;
        }

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None))
        {
        }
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
