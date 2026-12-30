using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Nachos.Core.Llm;
using Nachos.Testing;

namespace Nachos.Core.Tests.Llm;

// Serialised with TelemetryTests, whose name-based Nachos.Llm listeners must not run alongside its no-listener case
// (NoChatSpan_LeavesTheEnclosingSpanUntagged asserts that precondition). This class listens by source instance, so it
// cannot interfere itself.
[Collection("Nachos.Llm activity source")]
public sealed class FallbackChatClientTests
{
    private static readonly ChatMessage[] Prompt = [new(ChatRole.User, "hello")];

    public static TheoryData<Exception> RetryableErrors() => new()
    {
        new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests),
        new HttpRequestException("timeout", null, HttpStatusCode.RequestTimeout),
        new HttpRequestException("down", null, HttpStatusCode.BadGateway),
        new HttpRequestException("connection reset"),
        new TimeoutException(),
        new InvalidOperationException("wrapper", new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)),
        new ClientResultException(StatusResponse(429)),
    };

    [Theory]
    [MemberData(nameof(RetryableErrors))]
    public async Task RetryableError_UsesNextProfile(Exception error)
    {
        var primary = new ScriptedChatClient().EnqueueFailure(error);
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary);

        var response = await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        response.Text.ShouldBe("from fallback");
        primary.Requests.Count.ShouldBe(1);
        secondary.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task NonRetryable_Throws(HttpStatusCode status)
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("bad", null, status));
        var secondary = new ScriptedChatClient().EnqueueText("unused");
        using var client = Create(primary, secondary);

        await Should.ThrowAsync<HttpRequestException>(
            () => client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None));

        secondary.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChainExhausted_ThrowsLastError()
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("first", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("last", null, HttpStatusCode.BadGateway));
        using var client = Create(primary, secondary);

        var error = await Should.ThrowAsync<HttpRequestException>(
            () => client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None));

        error.Message.ShouldBe("last");
    }

    [Fact]
    public async Task CallerCancellationDuringTheCall_IsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var primary = new ScriptedChatClient().EnqueueFailure(() =>
        {
            cts.Cancel();
            return new TaskCanceledException("cancelled", null, cts.Token);
        });
        var secondary = new ScriptedChatClient().EnqueueText("unused");
        using var client = Create(primary, secondary);

        await Should.ThrowAsync<TaskCanceledException>(
            () => client.GetResponseAsync(Prompt, cancellationToken: cts.Token));

        secondary.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task HttpClientTimeout_WithLiveCallerToken_UsesNextProfile()
    {
        var primary = new ScriptedChatClient().EnqueueFailure(
            new TaskCanceledException("timed out", new TimeoutException()));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary);

        var response = await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        response.Text.ShouldBe("from fallback");
    }

    [Fact]
    public async Task Fallback_IsLoggedAndRecordedOnTheActivity()
    {
        var logger = new ListLogger();
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = new NachosFallbackChatClient(primary, [secondary], ["fast", "big"], logger);
        using var spans = new SpanScope(NachosChatClients.TelemetrySourceName);
        using var invocation = AgentCallTags.BeginInvocation(spans.Source);
        using var activity = spans.Start("call");

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain("fast");
        entry.Message.ShouldContain("big");
        entry.Message.ShouldContain("429");
        var fallbackEvent = activity!.Events.ShouldHaveSingleItem();
        fallbackEvent.Name.ShouldBe("nachos.llm.fallback");
    }

    [Fact]
    public async Task FallbackLog_NamesTheFailureTypesAndStatus_NeverItsMessage()
    {
        var logger = new ListLogger();
        var failure = new HttpRequestException("private prompt", new TimeoutException("private inner"), HttpStatusCode.TooManyRequests);
        var primary = new ScriptedChatClient().EnqueueFailure(failure);
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary, logger);

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Message.ShouldContain(typeof(HttpRequestException).FullName!);
        entry.Message.ShouldContain(typeof(TimeoutException).FullName!);
        entry.Message.ShouldContain("429");
        entry.Message.ShouldNotContain("private");
        logger.Exceptions.ShouldBeEmpty();
    }

    [Fact]
    public async Task Streaming_FailureBeforeFirstUpdate_UsesNextProfile()
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("streamed");
        using var client = Create(primary, secondary);

        var text = "";
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, cancellationToken: CancellationToken.None))
        {
            text += update.Text;
        }

        text.ShouldBe("streamed");
    }

    [Fact]
    public async Task FirstSuccess_SetsPin()
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary);
        var pin = new FallbackPin();

        await client.GetResponseAsync(Prompt, PinOptions(pin), CancellationToken.None);

        pin.Link.ShouldBe(1);
    }

    [Fact]
    public async Task Pinned_NeverFallsBack()
    {
        var first = new ScriptedChatClient().EnqueueText("unused");
        var second = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var third = new ScriptedChatClient().EnqueueText("unused");
        using var client = Create(first, second, third);
        var pin = new FallbackPin();
        pin.Set(1);

        await Should.ThrowAsync<HttpRequestException>(
            () => client.GetResponseAsync(Prompt, PinOptions(pin), CancellationToken.None));

        first.Requests.ShouldBeEmpty();
        second.Requests.ShouldHaveSingleItem();
        third.Requests.ShouldBeEmpty();
        pin.Link.ShouldBe(1);
    }

    [Fact]
    public async Task Pinned_CallsOnlyThePinnedLink()
    {
        var first = new ScriptedChatClient().EnqueueText("unused");
        var second = new ScriptedChatClient().EnqueueText("pinned answer");
        using var client = Create(first, second);
        var pin = new FallbackPin();
        pin.Set(1);

        var response = await client.GetResponseAsync(Prompt, PinOptions(pin), CancellationToken.None);

        response.Text.ShouldBe("pinned answer");
        first.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Pin_SurvivesOptionsClone()
    {
        var primary = new ScriptedChatClient()
            .EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("one").EnqueueText("two");
        using var client = Create(primary, secondary);
        var pin = new FallbackPin();
        var options = PinOptions(pin);

        await client.GetResponseAsync(Prompt, options.Clone(), CancellationToken.None);
        var next = await client.GetResponseAsync(Prompt, options, CancellationToken.None);

        pin.Link.ShouldBe(1);
        next.Text.ShouldBe("two");
        primary.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PinnedStreaming_UsesPinnedLinkOnly()
    {
        var first = new ScriptedChatClient().EnqueueStream("unused");
        var second = new ScriptedChatClient()
            .EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests))
            .EnqueueStream("pinned ", "stream");
        var third = new ScriptedChatClient().EnqueueStream("unused");
        using var client = Create(first, second, third);
        var pin = new FallbackPin();
        pin.Set(1);

        await Should.ThrowAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Prompt, PinOptions(pin), CancellationToken.None))
            {
            }
        });
        var text = "";
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, PinOptions(pin), CancellationToken.None))
        {
            text += update.Text;
        }

        text.ShouldBe("pinned stream");
        first.Requests.ShouldBeEmpty();
        third.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Streaming_FirstUpdate_SetsPin()
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueStream("a", "b");
        using var client = Create(primary, secondary);
        var pin = new FallbackPin();

        await using var updates = client.GetStreamingResponseAsync(Prompt, PinOptions(pin), CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);
        (await updates.MoveNextAsync()).ShouldBeTrue();

        pin.Link.ShouldBe(1);
    }

    [Fact]
    public async Task EmptyStream_IsSuccess_SetsPin()
    {
        var primary = new ScriptedChatClient().EnqueueStream();
        var secondary = new ScriptedChatClient().EnqueueText("unused");
        using var client = Create(primary, secondary);
        var pin = new FallbackPin();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, PinOptions(pin), CancellationToken.None))
        {
            updates.Add(update);
        }

        updates.ShouldBeEmpty();
        pin.Link.ShouldBe(0);
        secondary.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnsweringProfile_TaggedOnSpan(bool streaming)
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback").EnqueueText("again");
        using var client = Create(primary, secondary);
        using var spans = new SpanScope(NachosChatClients.TelemetrySourceName);
        var pin = new FallbackPin();

        var fallbackSpan = await CallInChatSpan(spans, () => Call(client, streaming, PinOptions(pin)));
        var pinnedSpan = await CallInChatSpan(spans, () => Call(client, streaming, PinOptions(pin)));

        fallbackSpan.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("secondary");
        pinnedSpan.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("secondary");
    }

    [Fact]
    public async Task AnsweringProfile_TaggedWithoutPin_PrimaryWins()
    {
        var primary = new ScriptedChatClient().EnqueueText("ok");
        var secondary = new ScriptedChatClient();
        using var client = Create(primary, secondary);
        using var spans = new SpanScope(NachosChatClients.TelemetrySourceName);
        using var invocation = AgentCallTags.BeginInvocation(spans.Source);
        using var span = spans.Start("call");

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        span.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("primary");
    }

    /// <summary>Spans the fallback client must not write to: none is the span its invocation's OpenTelemetry client started.</summary>
    public enum ForeignSpan
    {
        /// <summary>A child of the invocation's enclosing activity, but from another source.</summary>
        OtherSource,

        /// <summary>A child of the invocation's enclosing activity from another source instance with the chat source's name.</summary>
        SameNameOtherInstance,

        /// <summary>A chat-source span with no invocation begun, as when the client is used outside a pipeline.</summary>
        NoInvocation,

        /// <summary>The chat-source span that encloses the invocation, as when OpenTelemetry sampled the inner span out.</summary>
        EnclosingSpan,

        /// <summary>A chat-source span below the invocation's span rather than the invocation's span itself.</summary>
        Grandchild,
    }

    [Theory]
    [InlineData(ForeignSpan.OtherSource)]
    [InlineData(ForeignSpan.SameNameOtherInstance)]
    [InlineData(ForeignSpan.NoInvocation)]
    [InlineData(ForeignSpan.EnclosingSpan)]
    [InlineData(ForeignSpan.Grandchild)]
    public async Task AnsweringProfile_NotTaggedOnAForeignSpan(ForeignSpan kind)
    {
        var primary = new ScriptedChatClient().EnqueueText("ok");
        var secondary = new ScriptedChatClient();
        using var client = Create(primary, secondary);
        using var scenario = new ForeignSpanScenario(kind);

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        scenario.Span.GetTagItem(AgentCallTags.ProfileTag).ShouldBeNull();
    }

    [Theory]
    [InlineData(ForeignSpan.OtherSource)]
    [InlineData(ForeignSpan.SameNameOtherInstance)]
    [InlineData(ForeignSpan.NoInvocation)]
    [InlineData(ForeignSpan.EnclosingSpan)]
    [InlineData(ForeignSpan.Grandchild)]
    public async Task Fallback_EventNotAddedToAForeignSpan(ForeignSpan kind)
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary);
        using var scenario = new ForeignSpanScenario(kind);

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        scenario.Span.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoPin_BehavesAsBefore()
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary);
        var options = new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["unrelated"] = "value" } };

        var response = await client.GetResponseAsync(Prompt, options, CancellationToken.None);

        response.Text.ShouldBe("from fallback");
        primary.Requests.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PinBeyondTheChain_Throws(bool streaming)
    {
        var primary = new ScriptedChatClient().EnqueueText("unused");
        var secondary = new ScriptedChatClient().EnqueueText("unused");
        using var client = Create(primary, secondary);
        var pin = new FallbackPin();
        pin.Set(2);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Call(client, streaming, PinOptions(pin)));

        error.Message.ShouldContain("link index 2");
        error.Message.ShouldContain("valid indices are 0–1");
        error.Message.ShouldContain("primary, secondary");
        primary.Requests.ShouldBeEmpty();
        secondary.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void PinSetTwiceDifferently_Throws()
    {
        var pin = new FallbackPin();
        pin.Link.ShouldBeNull();

        pin.Set(1);
        pin.Set(1);

        Should.Throw<InvalidOperationException>(() => pin.Set(0));
        pin.Link.ShouldBe(1);
    }

    private static ChatOptions PinOptions(FallbackPin pin) =>
        new() { AdditionalProperties = new AdditionalPropertiesDictionary { [FallbackPin.PropertyKey] = pin } };

    private static async Task Call(NachosFallbackChatClient client, bool streaming, ChatOptions options)
    {
        if (!streaming)
        {
            await client.GetResponseAsync(Prompt, options, CancellationToken.None);
            return;
        }

        await foreach (var _ in client.GetStreamingResponseAsync(Prompt, options, CancellationToken.None))
        {
        }
    }

    private static NachosFallbackChatClient Create(IChatClient primary, IChatClient secondary, ILogger logger) =>
        new(primary, [secondary], ["primary", "secondary"], logger);

    private static NachosFallbackChatClient Create(IChatClient primary, IChatClient secondary) =>
        new(primary, [secondary], ["primary", "secondary"], new ListLogger());

    private static NachosFallbackChatClient Create(IChatClient first, IChatClient second, IChatClient third) =>
        new(first, [second, third], ["first", "second", "third"], new ListLogger());

    /// <summary>Runs <paramref name="call"/> as the pipeline does: an invocation begun, then its chat span started inside it.</summary>
    private static async Task<Activity> CallInChatSpan(SpanScope spans, Func<Task> call)
    {
        using var invocation = AgentCallTags.BeginInvocation(spans.Source);
        using var span = spans.Start("chat");
        await call();
        return span;
    }

    /// <summary>Starts spans from a source of the given name, as OpenTelemetryChatClient does, with no GenAI tags.</summary>
    private sealed class SpanScope : IDisposable
    {
        private readonly ActivityListener _listener;

        public SpanScope(string sourceName)
        {
            Source = new ActivitySource(sourceName);
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source == Source,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>The source the spans come from, which an invocation run as the pipeline's carries.</summary>
        public ActivitySource Source { get; }

        public Activity Start(string name) => Source.StartActivity(name).ShouldNotBeNull();

        public void Dispose()
        {
            _listener.Dispose();
            Source.Dispose();
        }
    }

    /// <summary>Makes a <see cref="ForeignSpan"/> current, with an invocation begun where that case has one.</summary>
    private sealed class ForeignSpanScenario : IDisposable
    {
        // The pipeline's chat source, which the invocation carries, and the source the foreign span comes from.
        private readonly SpanScope _chat = new(NachosChatClients.TelemetrySourceName);
        private readonly SpanScope _foreign;
        private readonly Stack<IDisposable> _scopes = new();

        public ForeignSpanScenario(ForeignSpan kind)
        {
            _foreign = kind switch
            {
                ForeignSpan.OtherSource => new SpanScope("other-source"),
                ForeignSpan.SameNameOtherInstance => new SpanScope(NachosChatClients.TelemetrySourceName),
                _ => _chat,
            };
            switch (kind)
            {
                case ForeignSpan.OtherSource:
                case ForeignSpan.SameNameOtherInstance:
                    BeginInvocation();
                    Span = Start(_foreign, "call");
                    break;
                case ForeignSpan.NoInvocation:
                    Span = Start(_chat, "call");
                    break;
                case ForeignSpan.EnclosingSpan:
                    Span = Start(_chat, "enclosing");
                    BeginInvocation();
                    break;
                case ForeignSpan.Grandchild:
                    BeginInvocation();
                    Start(_chat, "chat");
                    Span = Start(_chat, "nested");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        /// <summary>The span current when the client is called, which it must leave untouched.</summary>
        public Activity Span { get; }

        public void Dispose()
        {
            while (_scopes.TryPop(out var scope))
            {
                scope.Dispose();
            }

            if (_foreign != _chat)
            {
                _foreign.Dispose();
            }

            _chat.Dispose();
        }

        private void BeginInvocation() => _scopes.Push(AgentCallTags.BeginInvocation(_chat.Source));

        private Activity Start(SpanScope spans, string name)
        {
            var span = spans.Start(name);
            _scopes.Push(span);
            return span;
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public List<Exception> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
            if (exception is not null)
            {
                Exceptions.Add(exception);
            }
        }
    }

    private static PipelineResponse StatusResponse(int status)
    {
        var response = Substitute.For<PipelineResponse>();
        response.Status.Returns(status);
        return response;
    }
}
