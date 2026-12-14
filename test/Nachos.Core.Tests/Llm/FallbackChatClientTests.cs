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
    private const string ChatOperation = "chat";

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
        using var spans = new SpanScope(NachosChatClients.TelemetrySourceName, ChatOperation);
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
        using var spans = new SpanScope(NachosChatClients.TelemetrySourceName, ChatOperation);
        var pin = new FallbackPin();

        using var fallbackSpan = spans.Start("fallback");
        await Call(client, streaming, PinOptions(pin));
        using var pinnedSpan = spans.Start("pinned");
        await Call(client, streaming, PinOptions(pin));

        fallbackSpan.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("secondary");
        pinnedSpan.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("secondary");
    }

    [Fact]
    public async Task AnsweringProfile_TaggedWithoutPin_PrimaryWins()
    {
        var primary = new ScriptedChatClient().EnqueueText("ok");
        var secondary = new ScriptedChatClient();
        using var client = Create(primary, secondary);
        using var spans = new SpanScope(NachosChatClients.TelemetrySourceName, ChatOperation);
        using var span = spans.Start("call");

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        span.GetTagItem(AgentCallTags.ProfileTag).ShouldBe("primary");
    }

    public static TheoryData<string, string?> NonChatSpans() => new()
    {
        { "other-source", ChatOperation },
        { NachosChatClients.TelemetrySourceName, null },
        { NachosChatClients.TelemetrySourceName, "embeddings" },
    };

    [Theory]
    [MemberData(nameof(NonChatSpans))]
    public async Task AnsweringProfile_NotTaggedOnANonChatSpan(string sourceName, string? operation)
    {
        var primary = new ScriptedChatClient().EnqueueText("ok");
        var secondary = new ScriptedChatClient();
        using var client = Create(primary, secondary);
        using var spans = new SpanScope(sourceName, operation);
        using var span = spans.Start("call");

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        span.GetTagItem(AgentCallTags.ProfileTag).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(NonChatSpans))]
    public async Task Fallback_EventNotAddedToANonChatSpan(string sourceName, string? operation)
    {
        var primary = new ScriptedChatClient().EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var secondary = new ScriptedChatClient().EnqueueText("from fallback");
        using var client = Create(primary, secondary);
        using var spans = new SpanScope(sourceName, operation);
        using var span = spans.Start("call");

        await client.GetResponseAsync(Prompt, cancellationToken: CancellationToken.None);

        span.Events.ShouldBeEmpty();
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

    private static NachosFallbackChatClient Create(IChatClient primary, IChatClient secondary) =>
        new(primary, [secondary], ["primary", "secondary"], new ListLogger());

    private static NachosFallbackChatClient Create(IChatClient first, IChatClient second, IChatClient third) =>
        new(first, [second, third], ["first", "second", "third"], new ListLogger());

    /// <summary>Starts spans the way OpenTelemetryChatClient does: from a source, tagged with the GenAI operation name.</summary>
    private sealed class SpanScope : IDisposable
    {
        private readonly ActivitySource _source;
        private readonly ActivityListener _listener;
        private readonly string? _operation;

        public SpanScope(string sourceName, string? operation)
        {
            _operation = operation;
            _source = new ActivitySource(sourceName);
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source == _source,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity Start(string name)
        {
            var activity = _source.StartActivity(name).ShouldNotBeNull();
            if (_operation is not null)
            {
                activity.SetTag("gen_ai.operation.name", _operation);
            }

            return activity;
        }

        public void Dispose()
        {
            _listener.Dispose();
            _source.Dispose();
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static PipelineResponse StatusResponse(int status)
    {
        var response = Substitute.For<PipelineResponse>();
        response.Status.Returns(status);
        return response;
    }
}
