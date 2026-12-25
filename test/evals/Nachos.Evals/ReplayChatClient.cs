using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Nachos.Evals;

/// <summary>
/// An <see cref="IChatClient"/> that replays queued answers, text or tool calls, one per call, for the offline
/// <see cref="DreamComparison"/>. It exists beside <c>Nachos.Testing</c>'s scripted client, which the tests use, because
/// the eval console app must not reference <c>Nachos.Testing</c>: that project pulls the API and test packages into a tool
/// that otherwise needs only Nachos.Hosting. It is as small as the comparison allows: no streaming script, no request log.
/// An exhausted script throws, so an unplanned call fails the comparison instead of answering with nothing. Every response
/// carries a fixed model id and deterministic usage (one input token per message character, one output token per answered
/// character), so equal runs record equal usage.
/// </summary>
internal sealed class ReplayChatClient(string modelId) : IChatClient
{
    private readonly Queue<Func<List<ChatMessage>, ChatResponse>> _script = new();
    private readonly object _gate = new();
    private int _toolCalls;

    public ReplayChatClient EnqueueText(string text) =>
        Enqueue(request => Complete(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)), request, text.Length));

    /// <summary>Queues one answer made of the given tool calls, in order.</summary>
    public ReplayChatClient EnqueueToolCalls(IReadOnlyList<(string Name, JsonObject Arguments)> calls) =>
        Enqueue(request =>
        {
            var contents = new List<AIContent>();
            var outputCharacters = 0;
            foreach (var (name, arguments) in calls)
            {
                var json = arguments.ToJsonString();
                outputCharacters += json.Length;
                contents.Add(new FunctionCallContent(
                    $"call-{Interlocked.Increment(ref _toolCalls)}", name, JsonSerializer.Deserialize<Dictionary<string, object?>>(json)));
            }

            return Complete(new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)), request, outputCharacters);
        });

    /// <summary>
    /// Fails when a queued answer was never asked for: the run stopped following its script, so what it measured is not what the
    /// script describes.
    /// </summary>
    /// <param name="phase">Names the run's step that used the model, for the message.</param>
    /// <exception cref="InvalidOperationException">An answer is left in the script.</exception>
    public void RequireConsumed(string phase)
    {
        int left;
        lock (_gate)
        {
            left = _script.Count;
        }

        if (left > 0)
        {
            throw new InvalidOperationException(
                $"{phase}: {left} unused scripted answers were left in the replay chat client '{modelId}', so the run did not follow its script.");
        }
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<List<ChatMessage>, ChatResponse> next;
        lock (_gate)
        {
            next = _script.TryDequeue(out var step)
                ? step
                : throw new InvalidOperationException($"The replay chat client '{modelId}' has no queued answer left.");
        }

        return Task.FromResult(next([.. messages]));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private ReplayChatClient Enqueue(Func<List<ChatMessage>, ChatResponse> step)
    {
        lock (_gate)
        {
            _script.Enqueue(step);
        }

        return this;
    }

    private ChatResponse Complete(ChatResponse response, List<ChatMessage> request, int outputCharacters)
    {
        var input = request.Sum(message => message.Text.Length);
        response.ModelId = modelId;
        response.Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = outputCharacters, TotalTokenCount = input + outputCharacters };
        return response;
    }
}
