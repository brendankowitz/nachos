using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.StructuredOutput;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Keys;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Tokens;
using Nachos.Core.Validation;
using Nachos.Testing;
using NSubstitute;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class DialecticServiceTests
{
    [Fact]
    public async Task RankedRepresentation_ExposesConclusionsBestFirst()
    {
        using var f = await new MemoryFixture().SeedAsync();
        await f.AddAsync("old match");
        await f.AddAsync("newer");
        await f.AddAsync("newest");

        var ranked = await f.Representations.RankAsync(MemoryFixture.W, "bob", "alice", VisibilityPolicy.Unrestricted,
            new(MaxConclusions: 2, SearchQuery: "old match", SearchTopK: 1), default);

        // The semantic match ranks first, then the newest conclusion; the capped one is left out.
        ranked.Conclusions.Select(c => c.Content).ShouldBe(["old match", "newest"]);
        ranked.Conclusions.Count.ShouldBe(ranked.Count);
    }

    [Theory]
    [InlineData("minimal", 10)]
    [InlineData("low", 25)]
    [InlineData("max", 25)]
    public async Task PrefetchSizes_10AtMinimal_25Otherwise(string level, int expected)
    {
        using var f = await new DialecticFixture().SeedAsync();
        for (var i = 0; i < 30; i++)
        {
            await f.Memory.AddAsync($"explicit fact {i}");
            await f.Memory.InsertAsync($"deduced fact {i}");
        }

        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: level));

        answer.Content.ShouldBe("answer");
        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        document["explicit_conclusions"]!.AsArray().Count.ShouldBe(expected);
        document["higher_level_conclusions"]!.AsArray().Count.ShouldBe(expected);
    }

    [Fact]
    public async Task Prefetch_NoEmbeddingGenerator_NewestFirst()
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var oldest = await f.Memory.AddAsync("What does alice drink? tea");
        var middle = await f.Memory.AddAsync("likes rain");
        var newest = await f.Memory.AddAsync("lives in Paris");
        f.Chat.EnqueueText("answer");

        await f.AnswerAsync();

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([newest.PublicId, middle.PublicId, oldest.PublicId]);
    }

    [Fact]
    public async Task Prefetch_ALongQuery_IsEmbeddedAsItsFirstChunk()
    {
        var chunker = new MessageChunker(EmbeddingChunking.Cl100kBase(), 50);
        var query = string.Join(' ', Enumerable.Repeat("What does alice drink?", 100));
        using var f = await new DialecticFixture { Chunker = chunker }.SeedAsync();
        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(query));

        var first = chunker.FirstChunk(query).ShouldNotBeNull();
        first.Length.ShouldBeLessThan(query.Length);
        f.Memory.Embeddings.Inputs.ShouldNotBeEmpty();
        f.Memory.Embeddings.Inputs.ShouldAllBe(input => input == first);
    }

    [Fact]
    public async Task LevelProfile_UsesForProfile()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        var deep = new ScriptedChatClient("deep-model").EnqueueText("deep answer");
        f.Models["deep"] = deep;
        f.Llm.Profiles["deep"] = new ModelProfile { Model = "deep" };
        f.Nachos.Dialectic.Levels.High.Profile = "deep";

        var answer = await f.AnswerAsync(DialecticFixture.Ask(level: "high"));

        answer.Content.ShouldBe("deep answer");
        deep.Requests.ShouldHaveSingleItem();
        f.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoChatClient_503()
    {
        using var f = await new DialecticFixture { WithChat = false }.SeedAsync();
        await f.Memory.AddAsync("likes tea");

        await Should.ThrowAsync<ServiceUnavailableException>(() => f.AnswerAsync());
        await Should.ThrowAsync<ServiceUnavailableException>(() => f.StreamAsync());
    }

    [Fact]
    public async Task Streaming_SynthesisDeltasInOrder()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, new JsonObject { ["q"] = "tea" })
            .EnqueueStream("alice ", "", "drinks ", "tea");

        var frames = await f.StreamAsync(DialecticFixture.Ask(level: "minimal"));

        frames.Select(frame => frame.Delta?.Content).ShouldBe(["alice ", "drinks ", "tea", null]);
        frames[^1].Done.ShouldBeTrue();
        frames[..^1].ShouldAllBe(frame => !frame.Done);
        f.Chat.Requests[^1].Options!.Tools.ShouldBeNull();
    }

    [Fact]
    public async Task Cancellation_ReachesModelCall()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueBlockUntilCancelled();
        using var cts = new CancellationTokenSource();

        var answering = f.AnswerAsync(ct: cts.Token);
        await f.Chat.CancellationObservedAfterCancelAsync(cts);

        await Should.ThrowAsync<OperationCanceledException>(() => answering);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("streamed")]
    [InlineData("structured_invalid_once")]
    [InlineData("empty_tool_list")]
    public async Task PromptTags_LoopDialectic_SynthesisAndRetryDialecticSynthesis(string mode)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        string[] expected;
        switch (mode)
        {
            case "json":
            case "streamed":
                f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
                f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, new JsonObject { ["q"] = "tea" }).EnqueueText("tea");
                expected = ["dialectic@1", "dialectic-synthesis@1"];
                break;
            case "structured_invalid_once":
                f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
                f.Chat.EnqueueText("early").EnqueueText("""{"other":1}""").EnqueueText("""{"drink":"tea"}""");
                expected = ["dialectic@1", "dialectic-synthesis@1", "dialectic-synthesis@1"];
                break;
            default:
                f.Chat.EnqueueText("tea");
                expected = ["dialectic-synthesis@1"];
                break;
        }

        var ask = DialecticFixture.Ask(level: "minimal",
            responseFormat: mode == "structured_invalid_once" ? DialecticFixture.DrinkSchema() : null);
        if (mode == "streamed")
        {
            await f.StreamAsync(ask);
        }
        else
        {
            await f.AnswerAsync(ask);
        }

        f.Chat.Requests.Select(DialecticFixture.PromptOf).ShouldBe(expected);
    }

    /// <summary>
    /// D22 budget item 5: the first synthesis call is decided by recounting its complete request, not by the reservation.
    /// A counter that charges the synthesis instruction more on its second count than on its first breaks the
    /// reservation, which only that recount can see.
    /// </summary>
    [Theory]
    [InlineData("json")]
    [InlineData("streamed")]
    [InlineData("structured")]
    public async Task Synthesis_RecountedAsCompleteRequest_OverBudget500_NoSynthesisCall(string mode)
    {
        using var f = await new DialecticFixture(new GrowingSynthesisCounter()).SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueText("""{"drink":"tea"}""");
        var ask = DialecticFixture.Ask(level: "minimal", responseFormat: mode == "structured" ? DialecticFixture.DrinkSchema() : null);

        await Should.ThrowAsync<InvalidOperationException>(() => mode == "streamed" ? f.StreamAsync(ask) : f.AnswerAsync(ask));

        f.Chat.Requests.ShouldBeEmpty();
        f.Memory.Logs.At(LogLevel.Error).ShouldHaveSingleItem().ShouldContain("Nachos:Dialectic:MaxInputTokens");
    }

    /// <summary>Counts as tiktoken does, except that every count of the synthesis instruction after the first is huge.</summary>
    private sealed class GrowingSynthesisCounter : ITokenCounter
    {
        private readonly TiktokenTokenCounter _inner = new();
        private int _synthesisCounts;

        public int Count(string text) =>
            text.StartsWith("Write the final answer to the query now", StringComparison.Ordinal) && _synthesisCounts++ > 0
                ? 1_000_000
                : _inner.Count(text);
    }

    /// <summary>
    /// Budget item 2: a tokenizer that merges across entry boundaries can count the document holding an entry below the
    /// empty document. The rendered share is then clamped at zero rather than charged negative (which
    /// <see cref="InputBudget.TryCharge"/> rejects), and the chat completes.
    /// </summary>
    [Fact]
    public async Task Prefetch_DocumentWithEntryCountsBelowEmptyDocument_ChargesZeroShare()
    {
        using var f = await new DialecticFixture(new MergingDocumentCounter()).SeedAsync();
        var row = await f.Memory.AddAsync(MergingDocumentCounter.Marker);
        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("answer");
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([row.PublicId]);
    }

    /// <summary>One token per character, except that an input document holding the marker (only an entry carries it) counts one.</summary>
    private sealed class MergingDocumentCounter : ITokenCounter
    {
        public const string Marker = "merged-entry";

        public int Count(string text) =>
            text.StartsWith("{\"query\":", StringComparison.Ordinal) && text.Contains(Marker, StringComparison.Ordinal) ? 1 : text.Length;
    }

    /// <summary>A model reply of <paramref name="text"/> that ends for <paramref name="reason"/>; null is no reason given.</summary>
    private static ChatResponse Ending(string text, string? reason) => new(new ChatMessage(ChatRole.Assistant, text))
    {
        FinishReason = reason is null ? null : new ChatFinishReason(reason),
    };

    /// <summary>The three ways a text answer reaches the caller, and the structured one.</summary>
    private static async Task<DialecticFixture> ModelAnsweringAsync(string path, params ChatResponse[] replies)
    {
        var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        if (path == "early")
        {
            // With tools offered, a first reply without calls is the answer.
            f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        }

        foreach (var reply in replies)
        {
            f.Chat.EnqueueResponse(reply);
        }

        return f;
    }

    private static async Task<string> AnswerByAsync(DialecticFixture f, string path, CancellationToken ct = default)
    {
        if (path == "stream")
        {
            var frames = await f.StreamAsync(ct: ct);
            return string.Concat(frames.Select(frame => frame.Delta?.Content));
        }

        var ask = DialecticFixture.Ask(responseFormat: path == "structured" ? DialecticFixture.DrinkSchema() : null);
        return (await f.AnswerAsync(ask, ct)).Content!;
    }

    [Theory]
    [InlineData("answer", "partial", "content_filter")]
    [InlineData("answer", "", "stop")]
    [InlineData("answer", " \n", "stop")]
    [InlineData("answer", "", null)]
    [InlineData("answer", "", "length")]
    [InlineData("stream", "", "stop")]
    [InlineData("stream", " \n", null)]
    [InlineData("stream", "", "content_filter")]
    [InlineData("early", "partial", "content_filter")]
    [InlineData("early", "", "stop")]
    [InlineData("structured", "{\"drink\":\"tea\"}", "content_filter")]
    [InlineData("structured", "", "stop")]
    // Cut short: a failure even when what arrived is valid, and never "invalid JSON".
    [InlineData("structured", "{\"drink\":\"tea\"}", "length")]
    [InlineData("structured", "{\"drink\":", "length")]
    public async Task AReplyThatIsNoAnswer_IsAModelFailure(string path, string text, string? reason)
    {
        using var f = await ModelAnsweringAsync(path, Ending(text, reason));

        var error = await Should.ThrowAsync<ModelAnswerException>(() => AnswerByAsync(f, path));

        error.Message.ShouldStartWith("The model returned no usable answer");
        f.Chat.Requests.ShouldHaveSingleItem("a model failure is not retried as an invalid structured answer");
    }

    [Theory]
    [InlineData("stop", "content_filter")]
    [InlineData("stop", "length")]
    public async Task AStructuredRetryThatIsNoAnswer_IsAModelFailure(string first, string second)
    {
        using var f = await ModelAnsweringAsync("structured", Ending("""{"drink":1}""", first), Ending("""{"drink":"tea"}""", second));

        await Should.ThrowAsync<ModelAnswerException>(() => AnswerByAsync(f, "structured"));
    }

    [Fact]
    public async Task AToolCallReplyTheProviderFiltered_IsAModelFailure()
    {
        using var f = await ModelAnsweringAsync("early", new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("call-1", DialecticToolNames.SearchMessages)]))
        {
            FinishReason = ChatFinishReason.ContentFilter,
        });

        await Should.ThrowAsync<ModelAnswerException>(() => AnswerByAsync(f, "early"));
    }

    /// <summary>Text the provider sends with the filtered finish reason, or after it, is not part of an answer.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("stop")]
    public async Task TextWithOrAfterAFilteredReason_IsNeverStreamed(string? last)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Models["filtered"] = new UpdatesClient(
        [
            new(ChatRole.Assistant, "clean "),
            new(ChatRole.Assistant, "canary-with") { FinishReason = ChatFinishReason.ContentFilter },
            new(ChatRole.Assistant, "canary-after") { FinishReason = last is null ? null : new ChatFinishReason(last) },
        ]);
        f.Llm.Profiles["default"].Model = "filtered";
        var (request, format) = DialecticFixture.Read(DialecticFixture.Ask(level: "minimal"));
        var streamed = new List<string?>();

        await Should.ThrowAsync<ModelAnswerException>(async () =>
        {
            await foreach (var frame in f.CreateService().StreamAsync(request, format, default))
            {
                streamed.Add(frame.Delta?.Content);
            }
        });

        streamed.ShouldBe(["clean "]);
    }

    private sealed class UpdatesClient(ChatResponseUpdate[] updates) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", DialecticToolNames.SearchMessages)])));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var update in updates)
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    public static TheoryData<string, string> TransientModelFailures()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in new[] { "answer", "stream", "early", "structured" })
        {
            foreach (var failure in new[] { "unreachable", "throttled", "timeout", "attempt canceled" })
            {
                data.Add(path, failure);
            }
        }

        return data;
    }

    private static Exception ModelError(string failure) => failure switch
    {
        "unreachable" => new HttpRequestException("canary: no route"),
        "throttled" => new HttpRequestException("canary", null, HttpStatusCode.TooManyRequests),
        "timeout" => new TimeoutException("canary"),
        "attempt canceled" => new TaskCanceledException("canary"),
        _ => new HttpRequestException("canary", null, HttpStatusCode.BadRequest),
    };

    private static async Task<DialecticFixture> ModelFailingAsync(string path, Exception error)
    {
        var f = await ModelAnsweringAsync(path);
        f.Chat.EnqueueFailure(error);
        return f;
    }

    [Theory]
    [MemberData(nameof(TransientModelFailures))]
    public async Task ATransientModelFailure_IsServiceUnavailable(string path, string failure)
    {
        var error = ModelError(failure);
        using var f = await ModelFailingAsync(path, error);

        var thrown = await Should.ThrowAsync<ServiceUnavailableException>(() => AnswerByAsync(f, path));

        thrown.RetryAfter.ShouldNotBeNull();
        thrown.InnerException.ShouldBeSameAs(error);
        thrown.Message.ShouldNotContain("canary");
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("stream")]
    [InlineData("early")]
    [InlineData("structured")]
    public async Task APermanentModelFailure_IsThrownAsItIs(string path)
    {
        var error = ModelError("bad request");
        using var f = await ModelFailingAsync(path, error);

        (await Should.ThrowAsync<HttpRequestException>(() => AnswerByAsync(f, path))).ShouldBeSameAs(error);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("stream")]
    [InlineData("early")]
    [InlineData("structured")]
    public async Task ACancellationByTheCaller_IsNotAnUnavailableModel(string path)
    {
        using var cancel = new CancellationTokenSource();
        using var f = await ModelAnsweringAsync(path);
        f.Chat.EnqueueFailure(() =>
        {
            cancel.Cancel();
            return new TaskCanceledException();
        });

        await Should.ThrowAsync<OperationCanceledException>(() => AnswerByAsync(f, path, cancel.Token));
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("stream")]
    [InlineData("early")]
    public async Task ACutAnswerWithText_IsReturnedWithAWarning(string path)
    {
        using var f = await ModelAnsweringAsync(path, Ending("alice drinks", "length"));

        (await AnswerByAsync(f, path)).ShouldBe("alice drinks");

        f.Memory.Logs.At(LogLevel.Warning).ShouldHaveSingleItem().ShouldNotContain("alice drinks");
    }

    /// <summary>
    /// The request outcome the chat span carries when it ends, as the <c>nachos.dialectic.requests</c> counter records
    /// it; only <c>failed</c> marks the span as an error.
    /// </summary>
    [Theory]
    [InlineData(DialecticTelemetry.Answered)]
    [InlineData(DialecticTelemetry.NothingRead)]
    [InlineData(DialecticTelemetry.StructuredInvalid)]
    [InlineData(DialecticTelemetry.Failed)]
    [InlineData(DialecticTelemetry.Truncated)]
    public async Task ChatSpan_CarriesOutcome(string outcome)
    {
        using var f = await new DialecticFixture().SeedAsync();
        if (outcome != DialecticTelemetry.NothingRead)
        {
            await f.Memory.AddAsync("likes tea");
        }

        if (outcome == DialecticTelemetry.StructuredInvalid)
        {
            f.Chat.EnqueueText("""{"drink":1}""").EnqueueText("""{"drink":1}""");
        }
        else if (outcome == DialecticTelemetry.Truncated)
        {
            f.Chat.EnqueueResponse(Ending("tea", "length"));
        }
        else
        {
            f.Chat.EnqueueText("tea");
        }

        var chats = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DialecticTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (chats)
                {
                    chats.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        // Other tests' spans reach this listener too; the parent's trace id singles out this request's.
        using var parent = new Activity("test-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var cts = new CancellationTokenSource();
        if (outcome == DialecticTelemetry.Failed)
        {
            await cts.CancelAsync();
        }

        var ask = DialecticFixture.Ask(
            responseFormat: outcome == DialecticTelemetry.StructuredInvalid ? DialecticFixture.DrinkSchema() : null);
        var answering = f.AnswerAsync(ask, cts.Token);
        if (outcome == DialecticTelemetry.StructuredInvalid)
        {
            await Should.ThrowAsync<NachosValidationException>(() => answering);
        }
        else if (outcome == DialecticTelemetry.Failed)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => answering);
        }
        else
        {
            (await answering).Content.ShouldBe(outcome == DialecticTelemetry.NothingRead ? null : "tea");
        }

        Activity span;
        lock (chats)
        {
            span = chats.Where(a => a.OperationName == "nachos.dialectic.chat" && a.TraceId == parent.TraceId)
                .ShouldHaveSingleItem();
        }

        span.GetTagItem("nachos.dialectic.outcome").ShouldBe(outcome);
        span.Status.ShouldBe(outcome == DialecticTelemetry.Failed ? ActivityStatusCode.Error : ActivityStatusCode.Unset);
    }
}

/// <summary>
/// A dialectic service over the in-memory store (workspace W, bob observing alice in S1 and S2) with scripted chat, tool
/// doubles and settings chosen by the test before the first request.
/// </summary>
internal sealed class DialecticFixture : IDisposable
{
    public const string Query = "What does alice drink?";

    private NachosChatClients? _chatClients;

    public DialecticFixture(ITokenCounter? counter = null)
    {
        Memory = new MemoryFixture(counter);
        Counter = counter ?? Memory.TokenCounter;
    }

    public MemoryFixture Memory { get; }

    public ITokenCounter Counter { get; }

    /// <summary>Answers every profile whose model is not in <see cref="Models"/>.</summary>
    public ScriptedChatClient Chat { get; } = new();

    /// <summary>Scripted clients by the model of the profile they serve.</summary>
    public Dictionary<string, IChatClient> Models { get; } = new(StringComparer.Ordinal);

    public LlmOptions Llm { get; } = new() { Profiles = { [LlmOptions.DefaultProfileName] = new ModelProfile() } };

    public NachosOptions Nachos { get; } = new();

    /// <summary>The registered tools; none by default.</summary>
    public List<IDialecticTool> Tools { get; } = [];

    public bool WithEmbeddings { get; init; } = true;

    public MessageChunker? Chunker { get; init; }

    public bool WithChat { get; init; } = true;

    /// <summary>Wraps the store every service of the fixture reads through, for tests that observe the reads.</summary>
    public Func<IMemoryStore, IMemoryStore> DecorateStore { get; init; } = store => store;

    public static DialecticOptions Ask(
        string query = Query,
        string level = "low",
        JsonObject? responseFormat = null,
        bool includeEvidence = true,
        string? sessionId = null,
        JsonObject? filters = null) =>
        new(query, level, ResponseFormat: responseFormat, IncludeEvidence: includeEvidence, SessionId: sessionId,
            Target: "alice", Filters: filters);

    public static JsonObject DrinkSchema() => JsonNode.Parse(
        """{"type":"object","properties":{"drink":{"type":"string"}},"required":["drink"]}""")!.AsObject();

    public static JsonObject Allowlist(params string[] sessions) =>
        new() { ["session_id"] = new JsonArray([.. sessions.Select(s => JsonValue.Create(s))]) };

    /// <summary>The first user message of a recorded request, the input document.</summary>
    public static JsonObject Document(ChatRequest request) =>
        JsonNode.Parse(request.Messages.First(m => m.Role == ChatRole.User).Text)!.AsObject();

    public static string[] Ids(JsonNode? rows) => [.. rows!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    public static string? PromptOf(ChatRequest request) =>
        request.Options?.AdditionalProperties?.TryGetValue(AgentCallTags.PromptTag, out var tag) == true ? tag as string : null;

    public static string[] ToolNames(ChatRequest request) => [.. request.Options?.Tools?.Select(t => t.Name) ?? []];

    public async Task<DialecticFixture> SeedAsync()
    {
        await Memory.SeedAsync();
        return this;
    }

    public Task SetCardAsync(params string[] entries) =>
        Memory.PeerContext.SetCardAsync(MemoryFixture.W, "bob", "alice", entries, CancellationToken.None);

    public DialecticService CreateService()
    {
        var store = DecorateStore(Memory.Store);
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = WithEmbeddings ? Memory.Embeddings : null;
        var representations = new RepresentationBuilder(store, embeddings, Chunker);
        var options = Microsoft.Extensions.Options.Options.Create(Nachos);
        if (WithChat)
        {
            _chatClients ??= new NachosChatClients(Llm,
                profile => profile.Model is { } model && Models.TryGetValue(model, out var client) ? client : Chat,
                NullLogger.Instance);
        }

        return new DialecticService(store, Counter, representations, new PeerContextService(store, representations),
            new ConclusionService(store, null, embeddings), new DialecticToolset(Tools, Counter, embeddings),
            new ConfigurationResolver(options, Counter), options,
            new SessionHistoryReader(store, new HybridSearchService(store, options, embeddings), options, Counter),
            new RecordingLogger<DialecticService>(Memory.Logs), _chatClients, embeddings, Chunker);
    }

    public NachosService CreateNachosService() => NachosServiceFactory.Create(Memory.Store, Counter,
        new RequestValidator(Microsoft.Extensions.Options.Options.Create(Nachos), Counter), Substitute.For<IKeyIssuer>(),
        CreateService());

    public Task<DialecticAnswer> AnswerAsync(DialecticOptions? ask = null, CancellationToken ct = default)
    {
        var (request, format) = Read(ask ?? Ask());
        return CreateService().AnswerAsync(request, format, ct);
    }

    public async Task<List<DialecticStreamFrame>> StreamAsync(DialecticOptions? ask = null, CancellationToken ct = default)
    {
        var (request, format) = Read(ask ?? Ask());
        var frames = new List<DialecticStreamFrame>();
        await foreach (var frame in CreateService().StreamAsync(request, format, ct))
        {
            frames.Add(frame);
        }

        return frames;
    }

    public static (DialecticRequest Request, ResponseFormatSchema? Format) Read(DialecticOptions ask)
    {
        var request = DialecticRequestReader.Read(MemoryFixture.W, "bob", ask);
        return (request, request.ResponseFormat is { } schema ? ResponseFormatSchema.Parse(schema) : null);
    }

    public void Dispose()
    {
        _chatClients?.Dispose();
        Memory.Dispose();
    }
}

internal static class ScriptedChatClientExtensions
{
    /// <summary>Cancels <paramref name="cts"/> once the client has received its first call, then waits for the call to see it.</summary>
    public static async Task CancellationObservedAfterCancelAsync(this ScriptedChatClient chat, CancellationTokenSource cts)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (chat.Requests.Count == 0)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "the model was never called");
            await Task.Delay(10);
        }

        await cts.CancelAsync();
        await chat.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
