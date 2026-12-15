using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.AI;
using Nachos.Core.Llm;
using Nachos.Core.Worker;

namespace Nachos.Evals;

/// <summary>
/// Records every model call from the <see cref="NachosChatClients.TelemetrySourceName"/> spans, chat and embeddings, and the
/// mean <c>nachos.dedup.ratio</c> of one <see cref="WorkerMetrics"/> instance, while it is alive.
/// </summary>
/// <remarks>
/// Every model call is its own span, so a synthesis and each structured retry are counted, and the span's profile and
/// model are those of the fallback link that answered (D21). The span listener is process-wide, so <see cref="Calls"/>
/// holds every chat span in the process: a caller sharing the process filters by <see cref="LlmCall.Workspace"/>. Embedding
/// spans carry no workspace, so only those of the one generator given are recorded, picked by its span source's identity
/// rather than its shared name. The meter listener reads only the instruments of the <see cref="WorkerMetrics"/> it is given
/// (its meter's scope). Thread-safe.
/// </remarks>
internal sealed class UsageRecorder : IDisposable
{
    /// <summary>The model of a call whose response named none and whose profile configures none; never priced.</summary>
    public const string UnknownModel = "unknown model";

    /// <summary>The prompt of a call that carried no <see cref="AgentCallTags.PromptTag"/>.</summary>
    public const string UnknownPrompt = "unknown prompt";

    // Tag names and values of Microsoft.Extensions.AI's OpenTelemetryChatClient and OpenTelemetryEmbeddingGenerator
    // (checked in 10.10.0), and the worker's instrument.
    private const string OperationTag = "gen_ai.operation.name";
    private const string ChatOperation = "chat";
    private const string EmbeddingsOperation = "embeddings";
    private const string RequestModelTag = "gen_ai.request.model";
    private const string ResponseModelTag = "gen_ai.response.model";
    private const string InputTokensTag = "gen_ai.usage.input_tokens";
    private const string OutputTokensTag = "gen_ai.usage.output_tokens";
    private const string DedupRatioInstrument = "nachos.dedup.ratio";

    private readonly Dictionary<string, string> _profileModels;
    private readonly ActivitySource? _embeddingSpans;
    private readonly ActivityListener _spans;
    private readonly MeterListener _meters;
    private readonly Lock _gate = new();
    private readonly List<LlmCall> _calls = [];
    private double _ratioSum;
    private int _ratioCount;

    /// <param name="llm">The host's model profiles: a call's model falls back to its answering profile's <see cref="ModelProfile.Model"/>.</param>
    /// <param name="embeddings">
    /// The host's embedding generator, whose calls are recorded; null records none. It must include the OpenTelemetry stage
    /// the hosting pipeline adds (<c>UseEmbeddingGenerator</c>).
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="embeddings"/> has no OpenTelemetry stage, so its calls cannot be seen.</exception>
    public UsageRecorder(LlmOptions llm, WorkerMetrics workerMetrics, IEmbeddingGenerator<string, Embedding<float>>? embeddings)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(workerMetrics);
        _profileModels = llm.Profiles
            .Where(profile => !string.IsNullOrEmpty(profile.Value.Model))
            .ToDictionary(profile => profile.Key, profile => profile.Value.Model!, StringComparer.OrdinalIgnoreCase);
        _embeddingSpans = embeddings is null
            ? null
            : embeddings.GetService<ActivitySource>() ?? throw new ArgumentException(
                "The embedding generator has no OpenTelemetry stage, so its calls cannot be recorded.", nameof(embeddings));

        _spans = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NachosChatClients.TelemetrySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = Record,
        };
        ActivitySource.AddActivityListener(_spans);

        _meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == workerMetrics && instrument.Meter.Name == WorkerMetrics.MeterName
                    && instrument.Name == DedupRatioInstrument)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meters.SetMeasurementEventCallback<double>((_, ratio, _, _) =>
        {
            lock (_gate)
            {
                _ratioSum += ratio;
                _ratioCount++;
            }
        });
        _meters.Start();
    }

    /// <summary>The calls recorded so far, in the order their spans stopped.</summary>
    public IReadOnlyList<LlmCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>The mean dedup ratio over the committed batches recorded so far; null before the first.</summary>
    public double? DedupRatioMean
    {
        get
        {
            lock (_gate)
            {
                return _ratioCount == 0 ? null : _ratioSum / _ratioCount;
            }
        }
    }

    public void Dispose()
    {
        _spans.Dispose();
        _meters.Dispose();
    }

    private void Record(Activity span)
    {
        var call = (span.GetTagItem(OperationTag) as string) switch
        {
            ChatOperation => Chat(span),
            EmbeddingsOperation when span.Source == _embeddingSpans => Embeddings(span),
            _ => null,
        };
        if (call is not null)
        {
            lock (_gate)
            {
                _calls.Add(call);
            }
        }
    }

    private LlmCall Chat(Activity span)
    {
        var profile = span.GetTagItem(AgentCallTags.ProfileTag) as string;
        var model = span.GetTagItem(ResponseModelTag) is string { Length: > 0 } responseModel
            ? responseModel
            : profile is not null && _profileModels.TryGetValue(profile, out var configured) ? configured : UnknownModel;
        return new LlmCall(
            UsageOperation.Chat,
            span.GetTagItem(AgentCallTags.WorkspaceTag) as string,
            span.GetTagItem(AgentCallTags.AgentTag) as string,
            span.GetTagItem(AgentCallTags.PromptTag) as string ?? UnknownPrompt,
            profile,
            model,
            Tokens(span, InputTokensTag),
            Tokens(span, OutputTokensTag));
    }

    /// <summary>An embedding call: no agent, workspace or prompt, and only input tokens; the model it named, else the one asked for.</summary>
    private static LlmCall Embeddings(Activity span)
    {
        var model = span.GetTagItem(ResponseModelTag) is string { Length: > 0 } responseModel ? responseModel
            : span.GetTagItem(RequestModelTag) is string { Length: > 0 } requestModel ? requestModel
            : UnknownModel;
        return new LlmCall(UsageOperation.Embeddings, null, null, null, null, model, Tokens(span, InputTokensTag), 0);
    }

    /// <summary>The tag's token count; null when the span has none, because the provider reported no usage for it.</summary>
    private static long? Tokens(Activity span, string tag) =>
        span.GetTagItem(tag) is { } value ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : null;
}

/// <summary>What a model call did, which decides how its tokens are reported.</summary>
internal enum UsageOperation
{
    /// <summary>A chat completion, attributed to its prompt.</summary>
    Chat,

    /// <summary>An embedding request: input tokens only, attributed to no prompt.</summary>
    Embeddings,
}

/// <summary>One model call, attributed as D21 requires.</summary>
/// <param name="Workspace">The <c>nachos.workspace</c> tag, if any; never for embeddings.</param>
/// <param name="Prompt">
/// The <c>nachos.prompt</c> tag (<c>{id}@{version}</c>), else <see cref="UsageRecorder.UnknownPrompt"/>; null exactly for
/// <see cref="UsageOperation.Embeddings"/>.
/// </param>
/// <param name="Profile">The profile that answered (<c>nachos.llm.profile</c>), if tagged.</param>
/// <param name="Model">
/// The response's model (<c>gen_ai.response.model</c>), else the <see cref="ModelProfile.Model"/> of <paramref name="Profile"/>
/// (for embeddings, the requested model), else <see cref="UsageRecorder.UnknownModel"/>; never a profile name.
/// </param>
/// <param name="InputTokens">Null when the call reported no input tokens: unknown, never taken as 0.</param>
/// <param name="OutputTokens">Null when a chat call reported no output tokens; always 0 for embeddings, which have none.</param>
internal sealed record LlmCall(
    UsageOperation Operation, string? Workspace, string? Agent, string? Prompt, string? Profile, string Model, long? InputTokens,
    long? OutputTokens)
{
    /// <summary>The call left a token count unreported, so its tokens are only partly known.</summary>
    public bool IsIncomplete => InputTokens is null || OutputTokens is null;
}
