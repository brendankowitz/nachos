using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Deriver;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.StructuredOutput;
using Nachos.Core.Dreaming;
using Nachos.Core.Summarizer;

namespace Nachos.Core.Llm;

/// <summary>
/// The chat client of fake-AI mode (<c>UseFakeAI</c>). It answers a <see cref="DeriverService"/> request with one fact per
/// <c>target</c> message of its transcript, the message's content verbatim, sourced from that message, and a
/// <see cref="SummarizerService"/> request with the first characters of the newest messages (<see cref="ShortSummaryLength"/>
/// or <see cref="LongSummaryLength"/>), and a dialectic request from the conclusions in its input document (never a tool
/// call; a structured synthesis gets a minimal instance of its schema), and each dream agent
/// (<see cref="DreamAgentLoop.Agents"/>) with <see cref="DreamAnswer"/> and no tool call, so a dream changes nothing (D13).
/// Every answer carries <see cref="ModelId"/> and deterministic usage. Any other agent is a <see cref="NotSupportedException"/>.
/// Not a memory-quality mode; it only lets the pipelines run without a model.
/// </summary>
internal sealed class FakeChatClient : IChatClient
{
    /// <summary>The <see cref="ChatResponse.ModelId"/> of every answer, so offline token totals have a model to attribute to.</summary>
    internal const string ModelId = "nachos-fake-chat";
    internal const int ShortSummaryLength = 200;
    internal const int LongSummaryLength = 600;
    internal const int MaxQuotedConclusions = 5;

    /// <summary>The final answer of every dream agent.</summary>
    internal const string DreamAnswer = "no changes";

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        var agent = options?.AdditionalProperties?.TryGetValue(AgentCallTags.AgentTag, out var tagged) == true ? tagged as string : null;
        if (agent is not (DeriverService.AgentName or SummarizerService.AgentName or DialecticService.AgentName
            or DreamAgentLoop.DeductionAgent or DreamAgentLoop.InductionAgent or DreamAgentLoop.CardRefreshAgent))
        {
            throw new NotSupportedException(
                $"UseFakeAI only answers the '{DeriverService.AgentName}', '{SummarizerService.AgentName}', '{DialecticService.AgentName}', "
                + $"'{DreamAgentLoop.DeductionAgent}', '{DreamAgentLoop.InductionAgent}' and '{DreamAgentLoop.CardRefreshAgent}' agents; configure a real chat client for other agents.");
        }

        var conversation = messages.ToList();
        var answer = agent switch
        {
            DeriverService.AgentName => Derive(UserDocument(conversation.LastOrDefault(IsUser))),
            SummarizerService.AgentName => Summarize(UserDocument(conversation.LastOrDefault(IsUser))),
            DialecticService.AgentName => Dialectic(UserDocument(conversation.FirstOrDefault(IsUser)), options!),
            // A dream agent changes nothing: it finishes at once, never calling a tool (D13).
            _ => DreamAnswer,
        };
        var inputCharacters = conversation.Sum(message => message.Text.Length);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer))
        {
            ModelId = ModelId,
            Usage = new UsageDetails
            {
                InputTokenCount = inputCharacters,
                OutputTokenCount = answer.Length,
                TotalTokenCount = inputCharacters + answer.Length,
            },
        });
    }

    private static bool IsUser(ChatMessage message) => message.Role == ChatRole.User;

    private static JsonNode UserDocument(ChatMessage? user) =>
        JsonNode.Parse((user ?? throw new InvalidOperationException("UseFakeAI needs a user message holding the request document.")).Text)!;

    /// <summary>
    /// The text of up to <see cref="MaxQuotedConclusions"/> explicit conclusions (else higher-level ones) of the input
    /// document, or, for a structured synthesis, a minimal instance of the schema the caller attached.
    /// </summary>
    private static string Dialectic(JsonNode request, ChatOptions options)
    {
        if (ResponseSchema(options) is { } schema)
        {
            return schema.MinimalInstance().ToJsonString();
        }

        var explicitConclusions = request["explicit_conclusions"]!.AsArray();
        var quoted = (explicitConclusions.Count > 0 ? explicitConclusions : request["higher_level_conclusions"]!.AsArray())
            .Take(MaxQuotedConclusions)
            .Select(row => row!["content"]!.GetValue<string>())
            .ToList();
        return quoted.Count == 0
            ? $"No conclusions about {request["observed"]!.GetValue<string>()} yet."
            : string.Join("; ", quoted);
    }

    /// <exception cref="InvalidOperationException">The schema property holds something other than a JSON object: a caller bug.</exception>
    private static ResponseFormatSchema? ResponseSchema(ChatOptions options) =>
        options.AdditionalProperties?.TryGetValue(DialecticService.ResponseSchemaKey, out var value) != true ? null : value switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.Object } element => ResponseFormatSchema.Parse(JsonObject.Create(element)!),
            _ => throw new InvalidOperationException(
                $"'{DialecticService.ResponseSchemaKey}' must be a JSON object, but was {value.GetType().Name}."),
        };

    private static string Derive(JsonNode request)
    {
        var facts = request["messages"]!.AsArray()
            .Select(node => node!.AsObject())
            .Where(entry => entry["role"]?.GetValue<string>() == "target")
            .Select(entry => new ExtractedFact(entry["content"]!.GetValue<string>(), [entry["id"]!.GetValue<string>()]))
            .ToList();
        return JsonSerializer.Serialize(new ExtractionResult(facts), AIJsonUtilities.DefaultOptions);
    }

    private static string Summarize(JsonNode request)
    {
        var length = request["summary_kind"]!.GetValue<string>() == "long" ? LongSummaryLength : ShortSummaryLength;
        var summary = new StringBuilder();
        foreach (var message in request["messages"]!.AsArray().Reverse())
        {
            summary.Append(summary.Length == 0 ? "" : " ").Append(message!["content"]!.GetValue<string>());
            if (summary.Length >= length)
            {
                break;
            }
        }

        return summary.Length <= length ? summary.ToString() : summary.ToString(0, length);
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
}
