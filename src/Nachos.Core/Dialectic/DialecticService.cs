using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic.StructuredOutput;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Tokens;
using Nachos.Core.Validation;

namespace Nachos.Core.Dialectic;

/// <summary>
/// Answers a chat request from what the observer may read (spec §11.7): a prefetch of conclusions and the peer card,
/// a Nachos-owned tool loop (D1), then, when needed, a synthesis call with no tools, validated against the caller's
/// schema and retried once (D3, D5, D20). Evidence is what was supplied to the model and run (D13).
/// </summary>
/// <remarks>
/// <para>
/// Every model call of a request is bounded by one <see cref="InputBudget"/> of <see cref="DialecticSettings.MaxInputTokens"/>
/// (D22), spent in order: the fixed part (prompt, instructions, the document's envelopes, the offered declarations and
/// the synthesis instruction), then the card and prefetched rows within half of what remains, then the session history
/// (D9) within <see cref="DialecticSettings.SessionHistoryTokens"/> and what remains after them, then each tool round,
/// admitted whole or dropped. A request that reads nothing answers <c>content: null</c> without a synthesis (D7).
/// </para>
/// <para>
/// One <see cref="FallbackPin"/> per request keeps every call after the first success on the provider that answered it
/// (D12). The pipeline is shared across requests; the service never wraps or disposes it.
/// </para>
/// <para>Scoped, like the memory services and tools it reads through.</para>
/// </remarks>
public sealed partial class DialecticService
{
    public const string AgentName = "dialectic";

    /// <summary>
    /// The <see cref="ChatOptions.AdditionalProperties"/> key under which a structured synthesis carries the normalized
    /// schema (a <see cref="JsonElement"/>), for clients such as the fake AI that answer from it (D14).
    /// </summary>
    public const string ResponseSchemaKey = "nachos.response_schema";

    private const int MinimalPrefetch = 10;
    private const int Prefetch = 25;

    /// <summary>What the startup floor allows for the request's own text: its query, peer names and session id (D22).</summary>
    private const int RequestTextReserve = 1_000;

    private const string InvalidArguments = "the arguments are not valid JSON";
    private const string UnknownTool = "unknown tool";
    private const string PromptResource = "Nachos.Core.Dialectic.Prompts.dialectic.v1.md";
    private const string SynthesisResource = "Nachos.Core.Dialectic.Prompts.dialectic-synthesis.v1.md";

    private static readonly PromptTemplate Prompt = PromptTemplate.LoadEmbedded(typeof(DialecticService).Assembly, PromptResource);
    private static readonly string SystemPrompt = Prompt.Render(new Dictionary<string, string>());
    private static readonly (PromptTemplate Instruction, PromptTemplate Retry) SynthesisPrompts = LoadSynthesisPrompts();
    private static readonly string LoopPromptTag = Tag(Prompt);
    private static readonly string SynthesisPromptTag = Tag(SynthesisPrompts.Instruction);

    // Model-bound text, as the Deriver writes it: an escape spends budget on no information.
    private static readonly JsonSerializerOptions ModelText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IMemoryStore _store;
    private readonly ITokenCounter _tokenCounter;
    private readonly RepresentationBuilder _representations;
    private readonly PeerContextService _peerContext;
    private readonly ConclusionService _conclusions;
    private readonly DialecticToolset _toolset;
    private readonly IConfigurationResolver _configurationResolver;
    private readonly DialecticSettings _settings;
    private readonly int _maxInstructionTokens;
    private readonly ILogger _logger;
    private readonly NachosChatClients? _chatClients;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddings;
    private readonly MessageChunker? _chunker;
    private readonly SessionHistoryReader _sessionHistory;

    /// <summary>
    /// Without <paramref name="chatClients"/> every chat is a 503; without <paramref name="embeddings"/> the prefetch is
    /// newest first rather than ranked by the query, which <paramref name="chunker"/> cuts to its first embeddable chunk.
    /// </summary>
    public DialecticService(
        IMemoryStore store,
        ITokenCounter tokenCounter,
        RepresentationBuilder representations,
        PeerContextService peerContext,
        ConclusionService conclusions,
        DialecticToolset toolset,
        IConfigurationResolver configurationResolver,
        IOptions<NachosOptions> options,
        SessionHistoryReader sessionHistory,
        ILogger<DialecticService>? logger = null,
        NachosChatClients? chatClients = null,
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null,
        MessageChunker? chunker = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(tokenCounter);
        ArgumentNullException.ThrowIfNull(representations);
        ArgumentNullException.ThrowIfNull(peerContext);
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(toolset);
        ArgumentNullException.ThrowIfNull(configurationResolver);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sessionHistory);
        _store = store;
        _tokenCounter = tokenCounter;
        _representations = representations;
        _peerContext = peerContext;
        _conclusions = conclusions;
        _toolset = toolset;
        _configurationResolver = configurationResolver;
        _settings = options.Value.Dialectic;
        _maxInstructionTokens = options.Value.Deriver.MaxCustomInstructionsTokens;
        _logger = logger ?? NullLogger<DialecticService>.Instance;
        _chatClients = chatClients;
        _embeddings = embeddings;
        _chunker = chunker;
        _sessionHistory = sessionHistory;
    }

    /// <summary>Answers <paramref name="request"/>; <paramref name="format"/> is its parsed <c>response_format</c>, if any.</summary>
    /// <exception cref="NotFoundException">The workspace or the named session does not exist.</exception>
    /// <exception cref="ServiceUnavailableException">This host has no chat model, or a transient embedding failure
    /// occurred during prefetch or in <c>search_conclusions</c>, <c>search_messages</c>, or
    /// <c>search_messages_temporal</c>.</exception>
    /// <exception cref="RequestValidationException">The query or the schema does not fit the model input budget; no model was called.</exception>
    /// <exception cref="NachosValidationException">The model's answer did not match <paramref name="format"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A stored custom instruction is over today's limit and the request does not fit with it (no model was called), the
    /// synthesis request does not fit the budget reserved for it (logged; no synthesis was sent), or a tool failed
    /// unexpectedly.
    /// </exception>
    public async Task<DialecticAnswer> AnswerAsync(DialecticRequest request, ResponseFormatSchema? format, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var chat = DialecticTelemetry.StartChat(request.WorkspaceName, request.Level, LoopPromptTag);
        var gathered = await GatherAsync(request, format, chat, ct).ConfigureAwait(false);
        if (gathered.Evidence.ReadNothing || gathered.Synthesis is not { } synthesis)
        {
            chat.Outcome = DialecticTelemetry.NothingRead;
            return new DialecticAnswer(null, gathered.Evidence.ToEvidence());
        }

        string content;
        if (format is not null)
        {
            content = await SynthesizeStructuredAsync(synthesis, format, chat, ct).ConfigureAwait(false);
            chat.Outcome = DialecticTelemetry.Answered;
        }
        else
        {
            var answer = gathered.EarlyAnswer;
            if (answer is null)
            {
                RequireFits(synthesis, ct);
                answer = await synthesis.Pipeline.GetResponseAsync(synthesis.Input, synthesis.Options, ct).ConfigureAwait(false);
            }

            content = answer.Text;
            Complete(chat, request.Level, answer.FinishReason, content);
        }

        return new DialecticAnswer(content, gathered.Evidence.ToEvidence());
    }

    /// <summary>
    /// As <see cref="AnswerAsync"/>, as frames: the answer's deltas, then a terminal frame carrying the evidence. A
    /// synthesis without a schema streams token deltas; any other answer is one delta, a structured one sent only once
    /// it is validated. Every exception <see cref="AnswerAsync"/> documents is thrown before the first frame, except a
    /// failure of the streamed synthesis itself.
    /// </summary>
    public async IAsyncEnumerable<DialecticStreamFrame> StreamAsync(
        DialecticRequest request, ResponseFormatSchema? format, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var chat = DialecticTelemetry.StartChat(request.WorkspaceName, request.Level, LoopPromptTag);
        var gathered = await GatherAsync(request, format, chat, ct).ConfigureAwait(false);
        if (gathered.Evidence.ReadNothing || gathered.Synthesis is not { } synthesis)
        {
            chat.Outcome = DialecticTelemetry.NothingRead;
            yield return Terminal(gathered.Evidence);
            yield break;
        }

        if (format is not null)
        {
            yield return Delta(await SynthesizeStructuredAsync(synthesis, format, chat, ct).ConfigureAwait(false));
            chat.Outcome = DialecticTelemetry.Answered;
        }
        else if (gathered.EarlyAnswer is { } early)
        {
            Complete(chat, request.Level, early.FinishReason, early.Text);
            yield return Delta(early.Text);
        }
        else
        {
            RequireFits(synthesis, ct);
            // Blank text is held back until text that is not blank follows, so a blank answer fails before the first frame.
            var held = new StringBuilder();
            var sent = false;
            ChatFinishReason? reason = null;
            await foreach (var update in synthesis.Pipeline.GetStreamingResponseAsync(synthesis.Input, synthesis.Options, ct)
                               .ConfigureAwait(false))
            {
                // A filtered reply stays filtered, whatever reason a later update gives.
                reason = reason == ChatFinishReason.ContentFilter ? reason : update.FinishReason ?? reason;
                if (update.Text is not { Length: > 0 } text || reason == ChatFinishReason.ContentFilter)
                {
                    continue;
                }

                if (!sent && string.IsNullOrWhiteSpace(text))
                {
                    held.Append(text);
                    continue;
                }

                sent = true;
                yield return Delta(held.Append(text).ToString());
                held.Clear();
            }

            Complete(chat, request.Level, reason, sent ? null : "");
        }

        yield return Terminal(gathered.Evidence);
    }

    /// <summary>
    /// The startup floor of <see cref="DialecticSettings.MaxInputTokens"/> (D22): the largest complete fixed request over
    /// every level, with and without a session envelope, rendered with an empty query, empty names, no schema, no
    /// custom instructions and the level's configured tools among <paramref name="tools"/>; plus both custom
    /// instructions at <c>Nachos:Deriver:MaxCustomInstructionsTokens</c> and the request-text reserve.
    /// </summary>
    /// <remarks>
    /// A <see langword="long"/>: options validation accepts any positive instruction limit, so twice it can exceed
    /// <see cref="int.MaxValue"/>, and the startup check must still report that floor.
    /// </remarks>
    public static long MinimumInputTokens(ITokenCounter counter, IReadOnlyList<IDialecticTool> tools, NachosOptions options)
    {
        ArgumentNullException.ThrowIfNull(counter);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(options);
        ChatMessage[] fixedMessages = [SystemMessage([]), SynthesisInstruction(null)];
        long fixedTokens = ModelInputRendering.Count(counter, fixedMessages, null);
        var baseline = 0L;
        foreach (var level in Enum.GetValues<ReasoningLevel>())
        {
            var declarations = ToolNames(level, options.Dialectic.Levels.For(level))
                .Distinct(StringComparer.Ordinal)
                .Select(name => tools.FirstOrDefault(tool => tool.Name == name))
                .OfType<IDialecticTool>()
                .Sum(tool => ModelInputRendering.Declaration(tool.Name, tool.Description, tool.ParametersSchema)
                    .Sum(part => (long)counter.Count(part)));
            foreach (var session in new[] { null, string.Empty })
            {
                var document = new InputDocument(string.Empty, string.Empty, string.Empty, level, session);
                long documentTokens = ModelInputRendering.Count(counter, [new ChatMessage(ChatRole.User, document.Render())], null);
                baseline = Math.Max(baseline, fixedTokens + documentTokens + declarations);
            }
        }

        return baseline + 2L * options.Deriver.MaxCustomInstructionsTokens + RequestTextReserve;
    }

    /// <summary>Steps 1 to 6 of the flow: everything up to the answer, with the synthesis request ready.</summary>
    private async Task<Gathered> GatherAsync(
        DialecticRequest request, ResponseFormatSchema? format, DialecticTelemetry.ChatScope chat, CancellationToken ct)
    {
        var workspace = await _store.Workspaces.GetAsync(request.WorkspaceName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException("Workspace not found.");
        var evidence = new EvidenceCollector(chat.TraceId);
        if (request.Policy.SessionAllowlist is { Count: 0 })
        {
            return new Gathered(evidence, null, null);
        }

        var chatClients = _chatClients ?? throw new ServiceUnavailableException(
            "Chat is unavailable: this host has no chat model. Configure AzureOpenAI:Endpoint and AzureOpenAI:ChatDeployment, " +
            "or register one with UseChatClient, UseAzureOpenAI or UseFakeAI.");
        JsonObject? sessionConfiguration = null;
        if (request.SessionName is { } sessionName)
        {
            var session = await _store.Sessions.GetAsync(request.WorkspaceName, sessionName, ct).ConfigureAwait(false)
                ?? throw new NotFoundException("Session not found.");
            sessionConfiguration = session.Configuration;
        }

        var configuration = _configurationResolver.Resolve(workspace.Configuration, sessionConfiguration);
        var budget = new InputBudget(_settings.MaxInputTokens);
        var context = new DialecticToolContext(
            request.WorkspaceName, request.ObserverName, request.ObservedName, request.Policy, evidence, budget);
        var level = _settings.Levels.For(request.Level);
        var tools = _toolset.For(ToolNames(request.Level, level), context);

        var instructions = Instructions(configuration, ct);
        var system = SystemMessage(instructions.Select(i => i.Text));
        var document = new InputDocument(
            request.Query, request.ObserverName, request.ObservedName, request.Level, request.SessionName);
        var synthesisInstruction = SynthesisInstruction(format);
        var documentTokens = ChargeFixedPart(budget, system, document, synthesisInstruction, tools, instructions, format, ct);

        var entryTokens = await PrefetchAsync(request, context, document, documentTokens, ct).ConfigureAwait(false);
        var historyTokens = await AddSessionHistoryAsync(request, budget, document, ct).ConfigureAwait(false);
        List<ChatMessage> transcript = [system, CountWhole(budget, document, documentTokens + entryTokens + historyTokens, ct)];
        evidence.RecordConclusions([.. document.Explicit, .. document.HigherLevel]);
        evidence.RecordMessages(document.History);
        if (document.Card is not null)
        {
            evidence.RecordPeerCard();
        }

        var options = AgentCallTags.CreateOptions(AgentName, request.WorkspaceName, Prompt);
        options.AdditionalProperties![FallbackPin.PropertyKey] = new FallbackPin();
        options.MaxOutputTokens = level.MaxOutputTokens;
        IChatClient pipeline = new UnavailableModelChatClient(
            level.Profile is { } profile ? chatClients.ForProfile(profile) : chatClients.ForAgent(AgentName), _logger);
        ChatResponse? earlyAnswer = null;
        if (tools.Count > 0)
        {
            options.Tools = [.. tools];
            options.ToolMode = ChatToolMode.Auto;
            earlyAnswer = await RunToolLoopAsync(pipeline, transcript, options, tools, level.MaxToolIterations, context, chat, ct)
                .ConfigureAwait(false);
        }

        return new Gathered(evidence, earlyAnswer,
            new Synthesis(pipeline, [.. transcript, synthesisInstruction], SynthesisOptions(options, format)));
    }

    /// <summary>
    /// Charges budget item 1. A fixed part that does not fit is the caller's (422) when it does not fit even with each
    /// stored custom instruction counted at today's limit, else a stored instruction's (500, logged).
    /// </summary>
    /// <returns>The tokens of the document with no entry, which the fixed part includes.</returns>
    private int ChargeFixedPart(
        InputBudget budget,
        ChatMessage system,
        InputDocument document,
        ChatMessage synthesisInstruction,
        IReadOnlyList<AIFunction> tools,
        IReadOnlyList<Instruction> instructions,
        ResponseFormatSchema? format,
        CancellationToken ct)
    {
        var emptyDocument = new ChatMessage(ChatRole.User, document.Render());
        var fixedTokens = Count([system, emptyDocument, synthesisInstruction], ct, tools);
        if (budget.TryCharge(fixedTokens))
        {
            return Count([emptyDocument], ct);
        }

        var limit = _settings.MaxInputTokens;
        var capped = fixedTokens - instructions.Sum(i => Math.Max(0, i.Tokens - _maxInstructionTokens));
        if (capped > limit)
        {
            var schemaTokens = format is null ? 0 : Count([synthesisInstruction], ct) - Count([SynthesisInstruction(null)], ct);
            var (location, field) = format is not null && capped - schemaTokens <= limit
                ? (new object[] { "body", "response_format" }, "The response_format schema")
                : (new object[] { "body", "query" }, "The query");
            throw new RequestValidationException([new ValidationError(location,
                $"{field} is too large for this deployment's model input limit (Nachos:Dialectic:MaxInputTokens).",
                "value_error")]);
        }

        foreach (var instruction in instructions.Where(i => i.Tokens > _maxInstructionTokens))
        {
            LogStoredInstructionOverLimit(instruction.Setting, instruction.Source, instruction.Tokens, _maxInstructionTokens);
        }

        throw new InvalidOperationException(
            "A stored custom instruction is longer than Nachos:Deriver:MaxCustomInstructionsTokens allows today, and the " +
            "dialectic request does not fit Nachos:Dialectic:MaxInputTokens with it. Shorten the instruction.");
    }

    /// <summary>
    /// Budget item 2 (D10): the card, then the explicit rows, then the higher-level rows, best-ranked first, each admitted
    /// by its own count within half of what remains after the fixed part. The half bounds the rendered share too: the
    /// document's count less <paramref name="emptyDocumentTokens"/> (its count with no entry), which separators and
    /// tokenization across entries can raise above or lower below the sum of their own counts; while it is over, the
    /// last-admitted entry is removed (higher-level rows from the worst-ranked end, then explicit rows, then the card).
    /// The charge is then corrected from the admitted entries' own counts to the kept entries' rendered share, which is
    /// within the half, so the session history, read next, has exactly what remains after them.
    /// </summary>
    /// <remarks>
    /// The higher-level rows are the ranked ones plus the conclusions that cite an explicit row and the ranking left out,
    /// together within the prefetch size: the derived ones are guaranteed half of it, and more when the ranking leaves
    /// slots unused, so a full ranking cannot crowd them out; the ranked ones, best first, fill the remainder.
    /// Both come from the policy's reads, and neither is read under a session allowlist.
    /// The query is embedded once and the vector is shared by every ranked read.
    /// </remarks>
    /// <returns>The tokens charged for the entries kept: their rendered share.</returns>
    private async Task<int> PrefetchAsync(
        DialecticRequest request,
        DialecticToolContext context,
        InputDocument document,
        int emptyDocumentTokens,
        CancellationToken ct)
    {
        var take = request.Level == ReasoningLevel.Minimal ? MinimalPrefetch : Prefetch;
        // Without a generator the reads are newest first; with one, the query's first chunk ranks them, as in S/context.
        // Its first chunk is embedded once, whatever the number of reads that rank by it. A blank query has nothing to
        // search for.
        var search = _embeddings is null || string.IsNullOrWhiteSpace(request.Query)
            ? null
            : _chunker?.FirstChunk(request.Query, ct) ?? request.Query;
        ReadOnlyMemory<float>? vector = search is null ? null : await QueryEmbedding.EmbedAsync(_embeddings, search, ct).ConfigureAwait(false);
        var explicitRows = await RankAsync(request, LevelIs(ConclusionLevelNames.Explicit), take, search, vector, ct).ConfigureAwait(false);
        IReadOnlyList<ConclusionRecord> higherRows = [];
        if (request.Policy.SessionAllowlist is null)
        {
            var ranked = await RankAsync(request, LevelIn(ConclusionLevelNames.Deductive, ConclusionLevelNames.Inductive,
                ConclusionLevelNames.Contradiction), take, search, vector, ct).ConfigureAwait(false);
            // The conclusions drawn from the explicit rows, which the ranking may have left out. The limit leaves room past
            // the rows the ranking already returned, so those cannot crowd out the ones it did not.
            var derived = explicitRows.Count == 0
                ? []
                : await _conclusions.ListDerivedFromAsync(request.WorkspaceName, request.Policy, request.ObserverName,
                    request.ObservedName, [.. explicitRows.Select(c => c.PublicId)], take + ranked.Count, ct).ConfigureAwait(false);
            var listed = new HashSet<string>(explicitRows.Concat(ranked).Select(c => c.PublicId), StringComparer.Ordinal);
            var derivedNew = derived.Where(c => listed.Add(c.PublicId)).ToList();
            // Derived rows are guaranteed half the cap, more when the ranking leaves slots unused; the ranked rows take the rest.
            var derivedTake = Math.Min(derivedNew.Count, Math.Max(take / 2, take - ranked.Count));
            var rankedTake = Math.Min(ranked.Count, take - derivedTake);
            higherRows = [.. ranked.Take(rankedTake), .. derivedNew.Take(derivedTake)];
        }
        var projected = await ToolProjection.ProjectAsync(_conclusions, context, [.. explicitRows, .. higherRows], ct)
            .ConfigureAwait(false);
        var card = await _peerContext.GetCardAsync(
            request.WorkspaceName, request.ObserverName, request.ObservedName, request.Policy, ct).ConfigureAwait(false);

        // A card stored before the card limits, or by another writer, is cut to them before anything counts it.
        if (card is not null)
        {
            card = InputLimits.LeadingCardEntries(card);
        }

        var budget = context.Budget;
        var halfShare = budget.Remaining / 2;
        var share = halfShare;
        var charged = 0;
        bool Admit(string json)
        {
            var tokens = _tokenCounter.Count(json, ct);
            if (tokens > share || !budget.TryCharge(tokens))
            {
                return false;
            }

            share -= tokens;
            charged += tokens;
            return true;
        }

        if (card is { Count: > 0 } && Admit(InputDocument.CardJson(card)))
        {
            document.SetCard(card);
        }

        foreach (var row in projected.Take(explicitRows.Count))
        {
            if (Admit(InputDocument.RowJson(row, includeSourceIds: false)))
            {
                document.AddExplicit(row);
            }
        }

        foreach (var row in projected.Skip(explicitRows.Count))
        {
            if (Admit(InputDocument.RowJson(row, includeSourceIds: true)))
            {
                document.AddHigherLevel(row);
            }
        }

        // With every entry removed the rendered share is zero, so this ends.
        int Rendered() => Count([new ChatMessage(ChatRole.User, document.Render())], ct) - emptyDocumentTokens;
        var rendered = Rendered();
        while (rendered > halfShare)
        {
            document.RemoveLast();
            rendered = Rendered();
        }

        // A tokenizer merge across entry boundaries could make the document with entries count below the empty document;
        // InputBudget.TryCharge rejects negatives.
        rendered = Math.Max(0, rendered);

        // The admitted entries' own counts are returned and the kept entries' rendered share charged instead, so what the
        // history is read against is what the document leaves. The share is within the half of what remained before the
        // first entry, so it fits once the entries' own counts are returned.
        budget.Refund(charged);
        if (!budget.TryCharge(rendered))
        {
            throw new InvalidOperationException(
                $"The prefetch's rendered share of {rendered} tokens did not fit the {budget.Remaining} tokens before it.");
        }

        return rendered;
    }

    private async Task<IReadOnlyList<ConclusionRecord>> RankAsync(
        DialecticRequest request, FilterNode level, int take, string? search, ReadOnlyMemory<float>? vector, CancellationToken ct)
    {
        var ranked = await _representations.RankAsync(request.WorkspaceName, request.ObserverName, request.ObservedName,
            request.Policy, new RepresentationQuery(MaxConclusions: take, SearchQuery: search, SearchTopK: take, Filter: level)
            {
                SearchVector = vector,
            }, ct)
            .ConfigureAwait(false);
        return ranked.Conclusions;
    }

    /// <summary>
    /// Budget item 3 (D9): the session history, read after the card and prefetch so it spends only what they left, within
    /// <see cref="DialecticSettings.SessionHistoryTokens"/>. The reader charges each message it keeps; nothing is recorded
    /// until the whole document is counted, which may remove the oldest of them.
    /// </summary>
    /// <returns>The tokens the reader charged.</returns>
    private async Task<int> AddSessionHistoryAsync(DialecticRequest request, InputBudget budget, InputDocument document, CancellationToken ct)
    {
        var before = budget.Remaining;
        document.SetHistory(await _sessionHistory.ReadAsync(request, budget, ct).ConfigureAwait(false));
        return before - budget.Remaining;
    }

    /// <summary>
    /// Budget item 3: the entries were charged before the document was assembled, and <paramref name="charged"/> is what
    /// the document holds of the budget (its empty form, the card and prefetched rows at their rendered share, and each
    /// history message by its own count). The document is one text part, so it is counted whole and the budget corrected
    /// to that count, removing the last-admitted entry (the oldest history message, then the worst-ranked row, then the
    /// card) while it does not fit. With every entry removed it is the fixed part's document, which fits.
    /// </summary>
    private ChatMessage CountWhole(InputBudget budget, InputDocument document, int charged, CancellationToken ct)
    {
        budget.Refund(charged);
        while (true)
        {
            var message = new ChatMessage(ChatRole.User, document.Render());
            if (budget.TryCharge(Count([message], ct)))
            {
                return message;
            }

            document.RemoveLast();
        }
    }

    /// <summary>Step 6: one model call per round until an answer without calls, the level's cap, or a round that does not fit.</summary>
    /// <returns>The reply that answered early, or null when the last call asked for tools.</returns>
    private async Task<ChatResponse?> RunToolLoopAsync(
        IChatClient pipeline,
        List<ChatMessage> transcript,
        ChatOptions options,
        IReadOnlyList<AIFunction> tools,
        int rounds,
        DialecticToolContext context,
        DialecticTelemetry.ChatScope chat,
        CancellationToken ct)
    {
        var offered = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        for (var round = 0; round < rounds; round++)
        {
            var response = await pipeline.GetResponseAsync(transcript, options, ct).ConfigureAwait(false);
            var reply = LastAssistantMessage(response);
            var calls = reply.Contents.OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                // An answer that does not fit is not sent to a synthesis; without a schema it still answers.
                if (context.Budget.TryCharge(Count([reply], ct)))
                {
                    transcript.Add(reply);
                }

                return response;
            }

            if (response.FinishReason == ChatFinishReason.ContentFilter)
            {
                throw ModelFailure(response.FinishReason);
            }

            var toolMessage = await RunRoundAsync(reply, calls, offered, context, chat, ct).ConfigureAwait(false);
            if (toolMessage is null)
            {
                break;
            }

            transcript.Add(reply);
            transcript.Add(toolMessage);
            if (context.Budget.ToolResultCut || context.Budget.Remaining == 0)
            {
                break;
            }
        }

        return null;
    }

    /// <summary>
    /// Budget item 4: answers every call of <paramref name="reply"/> in order, inside one evidence round, admitting the
    /// round whole or not at all.
    /// </summary>
    /// <returns>The tool message answering every call, or null when the round was dropped.</returns>
    private async Task<ChatMessage?> RunRoundAsync(
        ChatMessage reply,
        List<FunctionCallContent> calls,
        Dictionary<string, AIFunction> offered,
        DialecticToolContext context,
        DialecticTelemetry.ChatScope chat,
        CancellationToken ct)
    {
        var budget = context.Budget;
        var before = budget.Remaining;
        var limit = _settings.MaxToolCallsPerRound;
        // A call that may run is reserved at the longest answer it can get without sending a row.
        var mayRun = BoundDialecticTool.LongestResultWithoutRows(_tokenCounter, ct);
        var planned = calls.Select((call, index) =>
        {
            // A call that will not run is answered with a fixed error; one that may run is held until it does.
            var tool = call.Exception is null && index < limit ? offered.GetValueOrDefault(call.Name) : null;
            var held = tool is not null
                ? mayRun
                : index >= limit
                    ? BoundDialecticTool.OverLimitResult(limit)
                    : BoundDialecticTool.ErrorResult(call.Exception is not null ? InvalidArguments : UnknownTool);
            return (Call: call, Tool: tool, Held: held);
        }).ToList();
        var reserve = new ChatMessage(ChatRole.Tool, [.. planned.Select(p => new FunctionResultContent(p.Call.CallId, p.Held))]);
        if (!budget.TryCharge(Count([reply, reserve], ct)))
        {
            return null;
        }

        context.Evidence.BeginRound();
        var results = new List<AIContent>(planned.Count);
        foreach (var (call, tool, held) in planned)
        {
            chat.ToolCalls++;
            var result = held;
            if (tool is not null && budget.ToolResultCut)
            {
                // Within what the call was reserved at; the round's total is set below.
                result = BoundDialecticTool.NotRunResult;
            }
            else if (tool is not null)
            {
                budget.Refund(_tokenCounter.Count(held, ct));
                result = ModelInputRendering.ResultJson(
                    await tool.InvokeAsync(new AIFunctionArguments(call.Arguments), ct).ConfigureAwait(false));
                // A normal result was charged by the tool on its exact text; an argument error is the loop's to charge.
                if (IsError(result) && !budget.TryCharge(_tokenCounter.Count(result, ct)))
                {
                    return Drop(budget, before, context.Evidence);
                }
            }

            results.Add(new FunctionResultContent(call.CallId, result));
        }

        var toolMessage = new ChatMessage(ChatRole.Tool, results);
        var roundTokens = Count([reply, toolMessage], ct);
        if (roundTokens > before)
        {
            return Drop(budget, before, context.Evidence);
        }

        // The running charges already sum to the round's count; setting it exactly keeps the budget the one measure.
        budget.Refund(before - budget.Remaining);
        budget.TryCharge(roundTokens);
        context.Evidence.CommitRound();
        return toolMessage;
    }

    /// <summary>Returns the round's charges and drops its rows; its executed calls stay evidence (D13).</summary>
    private static ChatMessage? Drop(InputBudget budget, int before, EvidenceCollector evidence)
    {
        budget.Refund(before - budget.Remaining);
        evidence.DiscardRound();
        return null;
    }

    /// <summary>Budget item 5: the structured synthesis, and one retry when its complete request fits (D3).</summary>
    private async Task<string> SynthesizeStructuredAsync(
        Synthesis synthesis, ResponseFormatSchema format, DialecticTelemetry.ChatScope chat, CancellationToken ct)
    {
        RequireFits(synthesis, ct);
        var answer = await StructuredAttemptAsync(synthesis, synthesis.Input, ct).ConfigureAwait(false);
        var verdict = format.Validate(answer);
        if (verdict is StructuredOutputResult.Invalid invalid)
        {
            List<ChatMessage> retry =
            [
                .. synthesis.Input,
                new ChatMessage(ChatRole.Assistant, answer),
                new ChatMessage(ChatRole.User, Render(SynthesisPrompts.Retry, "validation_error", invalid.Reason)),
            ];
            if (Fits(retry, ct, out _))
            {
                answer = await StructuredAttemptAsync(synthesis, retry, ct).ConfigureAwait(false);
                verdict = format.Validate(answer);
            }
        }

        if (verdict is StructuredOutputResult.Valid valid)
        {
            return valid.Content;
        }

        chat.Outcome = DialecticTelemetry.StructuredInvalid;
        throw new NachosValidationException("The model's answer did not match response_format.");
    }

    /// <summary>One structured synthesis call; a reply the model did not finish is a failure, not an invalid document.</summary>
    private static async Task<string> StructuredAttemptAsync(
        Synthesis synthesis, IReadOnlyList<ChatMessage> input, CancellationToken ct)
    {
        var response = await synthesis.Pipeline.GetResponseAsync(input, synthesis.Options, ct).ConfigureAwait(false);
        var reason = response.FinishReason;
        return reason == ChatFinishReason.ContentFilter || reason == ChatFinishReason.Length
            || string.IsNullOrWhiteSpace(response.Text)
            ? throw ModelFailure(reason)
            : response.Text;
    }

    /// <summary>
    /// Sets the outcome of a text answer by how the model ended it. A missing reason is accepted.
    /// <paramref name="text"/> is null when text that is not blank has already been sent.
    /// </summary>
    /// <exception cref="ModelAnswerException">The provider filtered the answer, or it is empty or blank.</exception>
    private void Complete(DialecticTelemetry.ChatScope chat, ReasoningLevel level, ChatFinishReason? reason, string? text)
    {
        if (reason == ChatFinishReason.ContentFilter || (text is not null && string.IsNullOrWhiteSpace(text)))
        {
            throw ModelFailure(reason);
        }

        if (reason == ChatFinishReason.Length)
        {
            LogAnswerCut(level);
            chat.Outcome = DialecticTelemetry.Truncated;
            return;
        }

        chat.Outcome = DialecticTelemetry.Answered;
    }

    /// <summary>A reply that is no answer: 502, or a stream that ends without its terminal frame.</summary>
    private static ModelAnswerException ModelFailure(ChatFinishReason? reason) =>
        new($"The model returned no usable answer (finish reason: {reason?.Value ?? "none"}).");

    /// <summary>
    /// Budget item 5: the synthesis and its retry offer no tools, so each is decided by recounting the complete request
    /// it sends, never by the running balance, which still holds the declarations' charge.
    /// </summary>
    private bool Fits(IReadOnlyList<ChatMessage> request, CancellationToken ct, out int tokens)
    {
        tokens = Count(request, ct);
        return tokens <= _settings.MaxInputTokens;
    }

    /// <summary>
    /// The first synthesis request always fits, because the fixed part reserved its instruction and the declarations it
    /// no longer sends; one that does not is a broken invariant, logged and failed before any synthesis call.
    /// </summary>
    /// <exception cref="InvalidOperationException">The synthesis request is over the budget.</exception>
    private void RequireFits(Synthesis synthesis, CancellationToken ct)
    {
        if (Fits(synthesis.Input, ct, out var tokens))
        {
            return;
        }

        LogSynthesisOverBudget(tokens, _settings.MaxInputTokens);
        throw new InvalidOperationException(
            "The dialectic synthesis request does not fit Nachos:Dialectic:MaxInputTokens although its budget was reserved.");
    }

    /// <summary>
    /// A clone of the loop's options (sharing its pin) with no tools, attributed to the synthesis prompt; with a schema,
    /// JSON-object mode and the normalized schema for the fake AI (D20).
    /// </summary>
    private static ChatOptions SynthesisOptions(ChatOptions loop, ResponseFormatSchema? format)
    {
        var options = loop.Clone();
        options.Tools = null;
        options.ToolMode = null;
        options.AdditionalProperties![AgentCallTags.PromptTag] = SynthesisPromptTag;
        if (format is not null)
        {
            options.ResponseFormat = ChatResponseFormat.Json;
            options.AdditionalProperties[ResponseSchemaKey] = format.ModelSchema;
        }

        return options;
    }

    private static ChatMessage SystemMessage(IEnumerable<string> instructions) =>
        new(ChatRole.System, [new TextContent(SystemPrompt), .. instructions.Select(text => new TextContent(text))]);

    /// <summary>The synthesis instruction, with the normalized schema as a fenced JSON block when there is one.</summary>
    private static ChatMessage SynthesisInstruction(ResponseFormatSchema? format)
    {
        var schema = string.Empty;
        if (format is not null)
        {
            var json = JsonSerializer.Serialize(format.ModelSchema, ModelText);
            // Longer than any run of backticks in the schema's own text, so a description cannot close the block.
            var fence = new string('`', Math.Max(3, LongestBacktickRun(json) + 1));
            schema = $"\n{fence}json\n{json}\n{fence}\n";
        }

        return new ChatMessage(ChatRole.User, Render(SynthesisPrompts.Instruction, "response_schema", schema));
    }

    private static string Render(PromptTemplate template, string placeholder, string value) =>
        template.Render(new Dictionary<string, string> { [placeholder] = value }).TrimEnd();

    private static int LongestBacktickRun(string text)
    {
        var (longest, run) = (0, 0);
        foreach (var character in text)
        {
            run = character == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    /// <summary>The general and the dialectic custom instructions that are set, each its own part of the system message.</summary>
    private List<Instruction> Instructions(ResolvedConfiguration configuration, CancellationToken ct) =>
    [
        .. new[]
            {
                (Setting: "custom_instructions", Value: configuration.CustomInstructions),
                (Setting: "dialectic.custom_instructions", Value: configuration.Dialectic.CustomInstructions),
            }
            .Where(instruction => !string.IsNullOrWhiteSpace(instruction.Value.Value))
            .Select(instruction => new Instruction(instruction.Setting, instruction.Value.Source, instruction.Value.Value!,
                CountInstruction(instruction.Setting, instruction.Value.Source, instruction.Value.Value!, ct))),
    ];

    /// <summary>
    /// The tokens of a stored instruction. Its characters are checked first, as a write checks them: a text stored before that
    /// limit, or by another writer, can be far longer than any that is accepted now.
    /// </summary>
    private int CountInstruction(string setting, string source, string text, CancellationToken ct)
    {
        var maxCharacters = (long)_maxInstructionTokens * InputLimits.MaxInstructionCharactersPerToken;
        if (!InputLimits.Exceeds(text, (int)Math.Min(maxCharacters, int.MaxValue)))
        {
            return _tokenCounter.Count(text, ct);
        }

        LogStoredInstructionTooLong(setting, source, maxCharacters);
        throw new InvalidOperationException(
            $"A stored custom instruction is longer than the {maxCharacters} characters that " +
            "Nachos:Deriver:MaxCustomInstructionsTokens allows. Shorten the instruction.");
    }

    private static IReadOnlyCollection<string> ToolNames(ReasoningLevel level, DialecticLevelOptions options) =>
        options.Tools ?? (level == ReasoningLevel.Minimal ? DialecticToolNames.Minimal : DialecticToolNames.All);

    /// <summary>The response's last assistant message, keeping only the content kinds the budget measures.</summary>
    private static ChatMessage LastAssistantMessage(ChatResponse response)
    {
        var last = response.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant);
        return new ChatMessage(ChatRole.Assistant,
            [.. last?.Contents.Where(content => content is TextContent or FunctionCallContent).Select(Writable) ?? []]);
    }

    /// <summary>
    /// A call whose arguments are no JSON text (an escape can name half a surrogate pair) cannot be measured, run or sent
    /// back; it is kept as one whose arguments did not parse.
    /// </summary>
    internal static AIContent Writable(AIContent content)
    {
        if (content is not FunctionCallContent { Arguments: { } arguments } call)
        {
            return content;
        }

        try
        {
            _ = JsonSerializer.Serialize(arguments, AIJsonUtilities.DefaultOptions);
            return content;
        }
        catch (JsonException error)
        {
            return new FunctionCallContent(call.CallId, call.Name) { Exception = error };
        }
    }

    private static bool IsError(string result) => JsonNode.Parse(result) is JsonObject json && json.ContainsKey("error");

    private static FilterNode.Field LevelIs(string level) =>
        new(FilterColumns.Level, FilterOp.Eq, JsonValue.Create(level));

    private static FilterNode.Field LevelIn(params string[] levels) =>
        new(FilterColumns.Level, FilterOp.In, new JsonArray([.. levels.Select(level => JsonValue.Create(level))]));

    private static DialecticStreamFrame Delta(string content) => new(new DialecticDelta(content));

    private static DialecticStreamFrame Terminal(EvidenceCollector evidence) => new(Done: true, Evidence: evidence.ToEvidence());

    private int Count(IEnumerable<ChatMessage> messages, CancellationToken ct, IEnumerable<AITool>? tools = null) =>
        ModelInputRendering.Count(_tokenCounter, messages, tools, ct);

    private static string Tag(PromptTemplate template) => $"{template.Id}@{template.Version}";

    /// <summary>
    /// The synthesis prompt's two sections: the instruction, and from its <c>## Retry</c> heading on, the retry message;
    /// each is parsed with the document's front matter, so both carry its id and version.
    /// </summary>
    private static (PromptTemplate Instruction, PromptTemplate Retry) LoadSynthesisPrompts()
    {
        using var stream = typeof(DialecticService).Assembly.GetManifestResourceStream(SynthesisResource)
            ?? throw new InvalidOperationException($"Embedded prompt resource '{SynthesisResource}' was not found.");
        using var reader = new StreamReader(stream);
        var document = reader.ReadToEnd();
        var frontMatter = FrontMatter().Match(document);
        var retry = RetrySection().Match(document);
        if (!frontMatter.Success || !retry.Success)
        {
            throw new InvalidOperationException($"Prompt '{SynthesisResource}' needs front matter and a '## Retry' section.");
        }

        return (PromptTemplate.Parse(document[..retry.Index]), PromptTemplate.Parse(frontMatter.Value + document[retry.Index..]));
    }

    [GeneratedRegex(@"\A---\r?\n.*?\r?\n---\r?\n", RegexOptions.Singleline)]
    private static partial Regex FrontMatter();

    [GeneratedRegex(@"^## Retry\r?$", RegexOptions.Multiline)]
    private static partial Regex RetrySection();

    [LoggerMessage(Level = LogLevel.Warning, Message = "A dialectic answer at the {Level} level was cut at the model's output limit and returned as it is.")]
    private partial void LogAnswerCut(ReasoningLevel level);

    [LoggerMessage(Level = LogLevel.Error, Message = "The stored {Setting} at the {Level} level is over the {MaxCharacters} characters that Nachos:Deriver:MaxCustomInstructionsTokens allows; dialectic requests are refused until it is shortened.")]
    private partial void LogStoredInstructionTooLong(string setting, string level, long maxCharacters);

    [LoggerMessage(Level = LogLevel.Error, Message = "The stored {Setting} at the {Level} level is {Tokens} tokens, over today's Nachos:Deriver:MaxCustomInstructionsTokens of {Limit}; a dialectic request did not fit Nachos:Dialectic:MaxInputTokens with it.")]
    private partial void LogStoredInstructionOverLimit(string setting, string level, int tokens, int limit);

    [LoggerMessage(Level = LogLevel.Error, Message = "A dialectic synthesis request is {Tokens} tokens, over Nachos:Dialectic:MaxInputTokens of {Limit}, although the fixed part reserved it; no synthesis was sent.")]
    private partial void LogSynthesisOverBudget(int tokens, int limit);

    private sealed record Instruction(string Setting, string Source, string Text, int Tokens);

    private sealed record Synthesis(IChatClient Pipeline, IReadOnlyList<ChatMessage> Input, ChatOptions Options);

    /// <summary>What the flow gathered before the answer; the synthesis is null only when an empty allowlist ended it before any read.</summary>
    private sealed record Gathered(EvidenceCollector Evidence, ChatResponse? EarlyAnswer, Synthesis? Synthesis);

    /// <summary>
    /// The first user message (step 5): the query, the peers, the level and the admitted entries, always rendering every
    /// envelope, so with no entry it is exactly the document the fixed part counted.
    /// </summary>
    private sealed class InputDocument(string query, string observer, string observed, ReasoningLevel level, string? sessionName)
    {
        private readonly List<ProjectedConclusion> _explicit = [];
        private readonly List<ProjectedConclusion> _higherLevel = [];
        private readonly List<MessageRecord> _history = [];
        private readonly Stack<Action> _admitted = new();

        public IReadOnlyList<string>? Card { get; private set; }

        public IReadOnlyList<ProjectedConclusion> Explicit => _explicit;

        public IReadOnlyList<ProjectedConclusion> HigherLevel => _higherLevel;

        /// <summary>The session history messages, oldest first.</summary>
        public IReadOnlyList<MessageRecord> History => _history;

        public static string RowJson(ProjectedConclusion row, bool includeSourceIds) =>
            ToolProjection.Conclusion(row, includeSourceIds).ToJsonString(ModelText);

        public static string CardJson(IReadOnlyList<string> card) => CardNode(card).ToJsonString(ModelText);

        public void SetCard(IReadOnlyList<string> card)
        {
            Card = card;
            _admitted.Push(() => Card = null);
        }

        public void AddExplicit(ProjectedConclusion row)
        {
            _explicit.Add(row);
            _admitted.Push(() => _explicit.RemoveAt(_explicit.Count - 1));
        }

        public void AddHigherLevel(ProjectedConclusion row)
        {
            _higherLevel.Add(row);
            _admitted.Push(() => _higherLevel.RemoveAt(_higherLevel.Count - 1));
        }

        /// <summary>
        /// Sets the history, oldest first. Its messages were admitted newest first, so the oldest is the last admitted and
        /// the first removed.
        /// </summary>
        public void SetHistory(IReadOnlyList<MessageRecord> chronological)
        {
            _history.AddRange(chronological);
            foreach (var _ in chronological)
            {
                _admitted.Push(() => _history.RemoveAt(0));
            }
        }

        /// <summary>Removes the entry admitted last.</summary>
        /// <exception cref="InvalidOperationException">No entry is left.</exception>
        public void RemoveLast() => _admitted.Pop()();

        public string Render() =>
            new JsonObject
            {
                ["query"] = query,
                ["observer"] = observer,
                ["observed"] = observed,
                ["reasoning_level"] = ReasoningLevels.Name(level),
                ["explicit_conclusions"] = new JsonArray([.. _explicit.Select(row => ToolProjection.Conclusion(row, false))]),
                ["higher_level_conclusions"] = new JsonArray([.. _higherLevel.Select(row => ToolProjection.Conclusion(row, true))]),
                ["peer_card"] = Card is null ? null : CardNode(Card),
                ["session"] = sessionName is null
                    ? null
                    : new JsonObject
                    {
                        ["id"] = sessionName,
                        ["messages"] = new JsonArray([.. _history.Select(ToolProjection.Message)]),
                    },
            }.ToJsonString(ModelText);

        private static JsonArray CardNode(IReadOnlyList<string> card) => new([.. card.Select(entry => JsonValue.Create(entry))]);
    }
}
