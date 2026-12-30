using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Nachos.Core.Llm;

/// <summary>
/// Sends each request to the primary client and, on a retryable failure (408, 429, 5xx, timeouts, connection errors),
/// to each fallback in order. Streaming falls back only if the failure happens before the first update.
/// A request carrying a <see cref="FallbackPin"/> goes to the link that answered its first successful call and never falls
/// back after that; the pin belongs to one request, whose calls run one at a time, and to this chain.
/// The profile name of the link that answered is tagged on the OpenTelemetry chat span as <see cref="AgentCallTags.ProfileTag"/>,
/// and each fallback is recorded on it as an event; outside a <see cref="NachosChatClients"/> pipeline there is no such span
/// (see <see cref="AgentCallTags.InvocationSpan"/>).
/// </summary>
public sealed partial class NachosFallbackChatClient : DelegatingChatClient
{
    private readonly IReadOnlyList<IChatClient> _fallbacks;
    private readonly IReadOnlyList<string> _profileNames;
    private readonly ILogger _logger;

    /// <param name="profileNames">Profile names of the primary followed by each fallback, used to report which one failed.</param>
    public NachosFallbackChatClient(
        IChatClient primary, IReadOnlyList<IChatClient> fallbacks, IReadOnlyList<string> profileNames, ILogger logger)
        : base(primary)
    {
        ArgumentNullException.ThrowIfNull(fallbacks);
        ArgumentNullException.ThrowIfNull(profileNames);
        ArgumentNullException.ThrowIfNull(logger);
        if (profileNames.Count != fallbacks.Count + 1)
        {
            throw new ArgumentException("One profile name is required for the primary and each fallback.", nameof(profileNames));
        }

        _fallbacks = fallbacks;
        _profileNames = profileNames;
        _logger = logger;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var chat = messages.ToList();
        var pin = PinOf(options);
        var attempt = StartLink(pin);
        while (true)
        {
            try
            {
                var response = await LinkAt(attempt).GetResponseAsync(chat, options, cancellationToken).ConfigureAwait(false);
                Answered(attempt, pin);
                return response;
            }
            catch (Exception ex) when (CanFallBack(attempt, pin, ex, cancellationToken))
            {
                ReportFallback(attempt, ex);
                attempt++;
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var chat = messages.ToList();
        var pin = PinOf(options);
        var attempt = StartLink(pin);
        while (true)
        {
            await using var updates = LinkAt(attempt).GetStreamingResponseAsync(chat, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            bool hasFirst;
            try
            {
                hasFirst = await updates.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (CanFallBack(attempt, pin, ex, cancellationToken))
            {
                ReportFallback(attempt, ex);
                attempt++;
                continue;
            }

            // The link answered once its first update arrived, or once it completed without one: an empty stream is a success.
            Answered(attempt, pin);
            while (hasFirst)
            {
                yield return updates.Current;
                hasFirst = await updates.MoveNextAsync().ConfigureAwait(false);
            }

            yield break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var fallback in _fallbacks)
            {
                fallback.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private static FallbackPin? PinOf(ChatOptions? options) =>
        options?.AdditionalProperties is { } properties && properties.TryGetValue(FallbackPin.PropertyKey, out var value)
            ? value as FallbackPin
            : null;

    private IChatClient LinkAt(int attempt) => attempt == 0 ? InnerClient : _fallbacks[attempt - 1];

    /// <summary>The link a request starts at: its pinned link, or the primary while it has none.</summary>
    /// <exception cref="InvalidOperationException">The pin points past this chain, so it came from another chain.</exception>
    private int StartLink(FallbackPin? pin)
    {
        if (pin?.Link is not { } link)
        {
            return 0;
        }

        return link <= _fallbacks.Count
            ? link
            : throw new InvalidOperationException(
                $"The request is pinned to chain link index {link}, but this chain's valid indices are 0–{_profileNames.Count - 1} ({string.Join(", ", _profileNames)}).");
    }

    /// <summary>A request whose pin is set has a provider already, so it never moves to another one.</summary>
    private bool CanFallBack(int attempt, FallbackPin? pin, Exception exception, CancellationToken cancellationToken) =>
        pin?.Link is null && attempt < _fallbacks.Count && ProviderFailure.IsTransient(exception, cancellationToken);

    private void Answered(int link, FallbackPin? pin)
    {
        pin?.Set(link);
        AgentCallTags.InvocationSpan()?.SetTag(AgentCallTags.ProfileTag, _profileNames[link]);
    }

    private void ReportFallback(int failedAttempt, Exception exception)
    {
        var from = _profileNames[failedAttempt];
        var to = _profileNames[failedAttempt + 1];
        var status = ProviderFailure.StatusOf(exception);
        LogFallback(_logger, from, FailureTypes.Of(exception), status, to, FailureTypes.FramesOf(exception));
        AgentCallTags.InvocationSpan()?.AddEvent(new ActivityEvent("nachos.llm.fallback", tags: new ActivityTagsCollection
        {
            ["nachos.llm.from_profile"] = from,
            ["nachos.llm.to_profile"] = to,
            ["exception.type"] = exception.GetType().FullName,
            ["http.response.status_code"] = status,
        }));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat profile {FromProfile} failed with {Failure} (status {Status}); falling back to {ToProfile}.\n{Frames}")]
    private static partial void LogFallback(ILogger logger, string fromProfile, string failure, int? status, string toProfile, string frames);
}
