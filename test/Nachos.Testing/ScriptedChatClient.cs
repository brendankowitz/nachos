using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Nachos.Testing;

/// <summary>
/// A chat client that replays queued responses and records every request, so tests can assert prompt shape without a network.
/// An exhausted script throws, so an unexpected extra call fails the test instead of returning an empty answer, unless a
/// standing <see cref="CallWhileToolsOffered"/> rule answers it. Every response carries a deterministic model id and usage.
/// </summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly string _modelId;
    private readonly Queue<Step> _script = new();
    private readonly List<ChatRequest> _requests = [];
    private readonly TaskCompletionSource _cancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private Func<ChatRequest, ChatResponse>? _standingRule;
    private int _toolCallCount;

    public ScriptedChatClient(string modelId = "scripted-model")
    {
        _modelId = modelId;
    }

    public IReadOnlyList<ChatRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToList();
            }
        }
    }

    /// <summary>Completes when a call queued with <see cref="EnqueueBlockUntilCancelled"/> sees its token cancelled.</summary>
    public Task CancellationObserved => _cancellationObserved.Task;

    public ScriptedChatClient EnqueueText(string text, UsageDetails? usage = null) =>
        Enqueue(request => Complete(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, text)), request, usage, text.Length));

    /// <summary>Queues <paramref name="response"/> as it is, for content or a finish reason the other methods cannot make.</summary>
    public ScriptedChatClient EnqueueResponse(ChatResponse response) =>
        Enqueue(request => Complete(response, request, null, response.Text.Length));

    /// <summary>Queues a structured-output answer; <c>GetResponseAsync&lt;T&gt;</c> deserializes it with the same options it uses by default.</summary>
    public ScriptedChatClient EnqueueJson<T>(T payload, UsageDetails? usage = null) =>
        EnqueueText(JsonSerializer.Serialize(payload, AIJsonUtilities.DefaultOptions), usage);

    /// <summary>Queues an answer that is one tool call. The call it is dequeued for must offer tools, or the call throws.</summary>
    public ScriptedChatClient EnqueueToolCall(string name, JsonObject arguments, UsageDetails? usage = null) =>
        EnqueueCalls(usage, (name, arguments));

    /// <summary>Queues an answer of several tool calls in one turn, in the given order.</summary>
    public ScriptedChatClient EnqueueToolCalls(params (string Name, JsonObject Arguments)[] calls) =>
        EnqueueCalls(null, calls);

    /// <summary>
    /// Queues a streamed answer, one update per chunk, then a trailing usage update. No chunks is a stream that completes
    /// without an update. Taken by a call that does not stream, it is the aggregated response.
    /// </summary>
    public ScriptedChatClient EnqueueStream(params string[] chunks) =>
        Enqueue(new Step(
            request => Complete(StreamUpdates(chunks, request).ToChatResponse(), request, null, chunks.Sum(chunk => chunk.Length)),
            request => StreamUpdates(chunks, request)));

    /// <summary>Queues a call that waits until its cancellation token is cancelled, then throws; see <see cref="CancellationObserved"/>.</summary>
    public ScriptedChatClient EnqueueBlockUntilCancelled() =>
        Enqueue(new Step(_ => throw new InvalidOperationException("A blocking call never answers."), Blocks: true));

    public ScriptedChatClient EnqueueFailure(Exception exception) =>
        Enqueue(_ => throw exception);

    /// <summary>Queues a failure built when the call is made, for failures that depend on what happens during the call.</summary>
    public ScriptedChatClient EnqueueFailure(Func<Exception> createException) =>
        Enqueue(_ => throw createException());

    /// <summary>
    /// A standing rule for calls the queue does not cover: a call that offers tools gets this tool call, a call that offers
    /// none gets <paramref name="answer"/>. Queued entries are consumed first.
    /// </summary>
    public ScriptedChatClient CallWhileToolsOffered(string name, JsonObject arguments, string answer)
    {
        lock (_gate)
        {
            _standingRule = request => OffersTools(request.Options)
                ? ToolCalls(null, request, [(name, arguments)])
                : Complete(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)), request, null, answer.Length);
        }

        return this;
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (request, step) = Next(messages, options);
        if (step.Blocks)
        {
            await BlockAsync(cancellationToken).ConfigureAwait(false);
        }

        return step.Respond(request);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (request, step) = Next(messages, options);
        if (step.Blocks)
        {
            await BlockAsync(cancellationToken).ConfigureAwait(false);
        }

        IEnumerable<ChatResponseUpdate> updates = step.Stream is { } stream ? stream(request) : step.Respond(request).ToChatResponseUpdates();
        foreach (var update in updates)
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private ScriptedChatClient EnqueueCalls(UsageDetails? usage, params (string Name, JsonObject Arguments)[] calls)
    {
        ArgumentOutOfRangeException.ThrowIfZero(calls.Length);
        return Enqueue(request => ToolCalls(usage, request, calls));
    }

    private ScriptedChatClient Enqueue(Func<ChatRequest, ChatResponse> respond) => Enqueue(new Step(respond));

    private ScriptedChatClient Enqueue(Step step)
    {
        lock (_gate)
        {
            _script.Enqueue(step);
        }

        return this;
    }

    private (ChatRequest Request, Step Step) Next(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        lock (_gate)
        {
            var request = new ChatRequest(messages.ToList(), options);
            _requests.Add(request);
            if (_script.TryDequeue(out var step))
            {
                return (request, step);
            }

            return _standingRule is { } rule
                ? (request, new Step(rule))
                : throw new InvalidOperationException($"ScriptedChatClient has no queued response for request {_requests.Count}.");
        }
    }

    private async Task BlockAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _cancellationObserved.TrySetResult();
            throw;
        }
    }

    private ChatResponse ToolCalls(UsageDetails? usage, ChatRequest request, (string Name, JsonObject Arguments)[] calls)
    {
        if (!OffersTools(request.Options))
        {
            throw new InvalidOperationException(
                $"The scripted tool call '{calls[0].Name}' was dequeued for a call that offers no tools.");
        }

        var contents = new List<AIContent>();
        var outputCharacters = 0;
        foreach (var (name, arguments) in calls)
        {
            var json = arguments.ToJsonString();
            outputCharacters += json.Length;
            int number;
            lock (_gate)
            {
                number = ++_toolCallCount;
            }

            contents.Add(new FunctionCallContent(
                $"call-{number}", name, JsonSerializer.Deserialize<Dictionary<string, object?>>(json)));
        }

        return Complete(new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)), request, usage, outputCharacters);
    }

    private List<ChatResponseUpdate> StreamUpdates(string[] chunks, ChatRequest request)
    {
        var updates = new List<ChatResponseUpdate>();
        if (chunks.Length == 0)
        {
            return updates;
        }

        updates.AddRange(chunks.Select(chunk => new ChatResponseUpdate(ChatRole.Assistant, chunk) { ModelId = _modelId }));
        updates.Add(new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(UsageOf(request, chunks.Sum(chunk => chunk.Length)))])
        {
            ModelId = _modelId,
        });
        return updates;
    }

    private ChatResponse Complete(ChatResponse response, ChatRequest request, UsageDetails? usage, int outputCharacters)
    {
        response.ModelId = _modelId;
        response.Usage = usage ?? UsageOf(request, outputCharacters);
        return response;
    }

    /// <summary>Deterministic usage: one input token per character of the call's message text, one output token per answered character.</summary>
    private static UsageDetails UsageOf(ChatRequest request, int outputCharacters)
    {
        var input = request.Messages.Sum(message => message.Text.Length);
        return new UsageDetails { InputTokenCount = input, OutputTokenCount = outputCharacters, TotalTokenCount = input + outputCharacters };
    }

    private static bool OffersTools(ChatOptions? options) => options?.Tools is { Count: > 0 };

    private sealed record Step(
        Func<ChatRequest, ChatResponse> Respond, Func<ChatRequest, List<ChatResponseUpdate>>? Stream = null, bool Blocks = false);
}

public sealed record ChatRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);
