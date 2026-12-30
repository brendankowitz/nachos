using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Configuration;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.Core.Tokens;
using Nachos.Core.Worker;

namespace Nachos.Core.Deriver;

/// <summary>
/// The <see cref="WorkTaskType.Representation"/> handler: turns one leased batch of a sender's messages into explicit
/// conclusions in every observer's collection (spec §11.2).
/// </summary>
/// <remarks>
/// <para>
/// Nothing is written until the end: every insert, corroboration and replacement of the batch, and the completion of its
/// items, go to the store in one <see cref="IConclusionStore.CommitDerivationAsync"/>. A failure anywhere before that,
/// including a lost lease, leaves no trace, so a retry recomputes the batch from scratch and cannot count a fact twice.
/// </para>
/// <para>
/// Each work item's snapshot (<see cref="RepresentationPayload"/>) is authoritative: its observers, never the current
/// memberships, and its message-level <c>reasoning</c>, which overrides the session and workspace as they are now. A
/// message whose reasoning is now disabled is shown as context only. A fact reaches an observer only if that observer is in
/// the snapshot of every message the fact is sourced from.
/// </para>
/// <para>
/// The model may word a fact with anything it was shown, cited or not, so an observer also receives facts only from a model
/// input whose every message it could read. Observers that could read the same messages share one model call; the others
/// get their own, up to a bound (<see cref="ExtractionPlan"/>). The visibility read only narrows what an input holds: it
/// never adds an observer, and never takes a target from an observer in its snapshot.
/// </para>
/// <para>
/// A fact whose text the embedding provider refuses is stored without a vector, so it costs neither the batch nor the
/// other facts anything: only its exact text is recognised as a duplicate, and the reconciler tries to embed it a bounded
/// number of times. Any other embedding failure fails the attempt.
/// </para>
/// <para>
/// When the workspace or session is gone (<see cref="NotFoundException"/> while reading), the batch completes with no
/// changes instead of failing until it is dead-lettered. Deleted messages are skipped rather than thrown on; a batch
/// left with no messages completes the same way.
/// </para>
/// <para>Scoped, because it resolves configuration through the scoped <see cref="IConfigurationResolver"/>.</para>
/// </remarks>
public sealed partial class DeriverService : IWorkHandler
{
    public const string AgentName = "deriver";

    /// <summary>
    /// Sizes the context window: the last batch size plus this many session Seq values, ending at the last target. Messages
    /// in the window that are not targets (any speaker, including reasoning-disabled ones) are context, budget permitting.
    /// Also the most context messages of an extraction that serves one target alone (see <see cref="ExtractionPlan"/>).
    /// </summary>
    private const int ContextMessages = 10;

    private const string PromptResource = "Nachos.Core.Deriver.Prompts.deriver.v1.md";

    private static readonly PromptTemplate Prompt = PromptTemplate.LoadEmbedded(typeof(DeriverService).Assembly, PromptResource);

    // The transcript is model input, not HTML, so non-ASCII text stays readable instead of becoming \u escapes. Quotes and
    // backslashes are still escaped, so message content can never break out of its JSON string.
    private static readonly JsonSerializerOptions TranscriptJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Messages per visibility read: the most one <see cref="IMessageSearch.ListAsync"/> returns.</summary>
    private const int VisibilityReadSize = 100;

    /// <summary>
    /// The most facts one embedding request holds. A batch can make many model calls, and providers limit the inputs and the
    /// tokens of a request.
    /// </summary>
    private const int MaxEmbeddingInputs = 64;

    private readonly IMemoryStore _store;
    private readonly HybridSearchService _search;
    private readonly NachosChatClients _chatClients;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddings;
    private readonly IConfigurationResolver _configurationResolver;
    private readonly ITokenCounter _tokenCounter;
    private readonly ConclusionDeduplicator _deduplicator;
    private readonly DeriverOptions _options;
    private readonly WorkerMetrics _metrics;
    // Poked after each commit, so the dream scheduler can look at the new activity (D7).
    private readonly IDreamTrigger _dreamTrigger;
    private readonly ILogger<DeriverService> _logger;
    private readonly string _embeddingModel;

    public DeriverService(
        IMemoryStore store,
        HybridSearchService search,
        NachosChatClients chatClients,
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        IConfigurationResolver configurationResolver,
        ITokenCounter tokenCounter,
        ConclusionDeduplicator deduplicator,
        IOptions<NachosOptions> options,
        WorkerMetrics metrics,
        IDreamTrigger dreamTrigger,
        ILogger<DeriverService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(chatClients);
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(configurationResolver);
        ArgumentNullException.ThrowIfNull(tokenCounter);
        ArgumentNullException.ThrowIfNull(deduplicator);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(dreamTrigger);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _search = search;
        _chatClients = chatClients;
        _embeddings = embeddings;
        _configurationResolver = configurationResolver;
        _tokenCounter = tokenCounter;
        _deduplicator = deduplicator;
        _options = options.Value.Deriver;
        _metrics = metrics;
        _dreamTrigger = dreamTrigger;
        _logger = logger;
        _embeddingModel = EmbeddingModelName.Of(embeddings);
        BatchPolicy = new WorkBatchPolicy(_options.EligibilityTokens, _options.MaxAge, _options.BatchTokenTarget);
    }

    public WorkTaskType TaskType => WorkTaskType.Representation;

    public WorkBatchPolicy BatchPolicy { get; }

    /// <exception cref="ArgumentException">The lease has no items or is not a representation unit.</exception>
    /// <exception cref="InvalidOperationException">
    /// A work item is malformed, the model's answer is not an <see cref="ExtractionResult"/>, or the embedding generator
    /// returned the wrong number or size of vectors.
    /// </exception>
    /// <exception cref="ModelAnswerException">
    /// The provider marked an answer of the batch as filtered or cut short; nothing was written, and the attempt counts.
    /// </exception>
    /// <exception cref="LeaseLostException">The lease was lost; nothing was written.</exception>
    /// <exception cref="ConflictException">
    /// A conclusion the batch replaces was deleted after it was read; nothing was written, and a retry derives the batch again.
    /// </exception>
    public async Task HandleAsync(WorkLease lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var batch = WorkBatch.From(lease);

        Derivation derivation;
        try
        {
            derivation = await DeriveAsync(lease.WorkUnitKey, batch, cancellationToken).ConfigureAwait(false);
        }
        catch (NotFoundException ex)
        {
            LogSourceGone(lease.WorkUnitKey, ex.Message);
            derivation = new Derivation(batch.Nothing(), 0, 0);
        }

        await _store.Conclusions.CommitDerivationAsync(lease, derivation.Changes, cancellationToken).ConfigureAwait(false);
        _dreamTrigger.Poke();
        _metrics.RecordDerivation(derivation.Facts, derivation.ObserverFacts, derivation.Changes.Inserts.Count);
        LogCommitted(
            lease.WorkUnitKey,
            derivation.Facts,
            derivation.Changes.Inserts.Count,
            derivation.Changes.Corroborations.Count,
            derivation.Changes.Replacements.Count);
    }

    /// <summary>Computes the batch's changes without writing anything.</summary>
    private async Task<Derivation> DeriveAsync(string workUnitKey, WorkBatch batch, CancellationToken ct)
    {
        var configuration = await ResolveConfigurationAsync(batch, ct).ConfigureAwait(false);
        var sessionEnabled = configuration.Reasoning.Enabled.Value ?? true;
        var targetIds = batch.MessageIds
            .Where(id => batch.WorkOf(id).ReasoningEnabled ?? sessionEnabled)
            .ToHashSet(StringComparer.Ordinal);
        if (targetIds.Count == 0)
        {
            LogReasoningDisabled(workUnitKey, batch.MessageIds.Count);
            return new Derivation(batch.Nothing(), 0, 0);
        }

        // A blank message states nothing, so it is never a target (it may still appear as context); its item completes with the batch.
        var targets = (await LoadTargetsAsync(batch, targetIds, ct).ConfigureAwait(false))
            .Where(message => !string.IsNullOrWhiteSpace(message.Content))
            .ToList();
        if (targets.Count == 0)
        {
            return new Derivation(batch.Nothing(), 0, 0);
        }

        var target = targets[0].PeerName;
        if (targets.Any(message => !string.Equals(message.PeerName, target, StringComparison.Ordinal)))
        {
            throw FailureReasons.With(
                new InvalidOperationException(
                    $"Work unit '{workUnitKey}' holds messages from more than one sender; a representation unit has one."),
                FailureReasons.MalformedWorkItem);
        }

        var system = Prompt.Render(new Dictionary<string, string>
        {
            ["target_peer"] = target,
            ["custom_instructions"] = RenderCustomInstructions(configuration),
        });
        var costs = new TextCosts(_tokenCounter, ct);
        var facts = new List<ExtractedStatement>();
        foreach (var extraction in await PlanAsync(batch, targets, ct).ConfigureAwait(false))
        {
            var transcript = BuildTranscript(extraction, target, MessageInstructions(batch, extraction.Targets), system, costs);
            var answer = await ExtractAsync(workUnitKey, batch.WorkspaceName, system, transcript, ct).ConfigureAwait(false);
            facts.AddRange(Validate(workUnitKey, answer, extraction.Targets).Select(fact => new ExtractedStatement(
                fact.Content,
                fact.Sources,
                [.. extraction.Observers.Where(observer => fact.Sources.All(id => batch.IsObserver(observer, id)))])));
        }

        var embeddings = await EmbedAsync(workUnitKey, facts, ct).ConfigureAwait(false);
        var (changes, observerFacts) = await BuildChangesAsync(batch, target, facts, embeddings, ct).ConfigureAwait(false);
        return new Derivation(changes, embeddings.Count, observerFacts);
    }

    private async Task<ResolvedConfiguration> ResolveConfigurationAsync(WorkBatch batch, CancellationToken ct)
    {
        var workspace = await _store.Workspaces.GetAsync(batch.WorkspaceName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Workspace '{batch.WorkspaceName}' not found.");
        var session = await _store.Sessions.GetAsync(batch.WorkspaceName, batch.SessionName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Session '{batch.SessionName}' not found in workspace '{batch.WorkspaceName}'.");
        // Message-level reasoning is not stored with the message; each item's snapshot applies it per message.
        return _configurationResolver.Resolve(workspace.Configuration, session.Configuration);
    }

    /// <summary>
    /// The target messages in <c>Seq</c> order, read in one filtered list (paged at the store's maximum page size). A
    /// message deleted since it was enqueued is left out.
    /// </summary>
    private async Task<List<MessageRecord>> LoadTargetsAsync(WorkBatch batch, HashSet<string> targetIds, CancellationToken ct)
    {
        var filter = WithIds(targetIds);
        var targets = new List<MessageRecord>();
        for (var page = 1; ; page++)
        {
            var result = await _store.Messages.ListAsync(
                batch.WorkspaceName, batch.SessionName, filter, new PageRequest(page, PageRequest.MaxSize), ct).ConfigureAwait(false);
            targets.AddRange(result.Items);
            if (result.Items.Count < PageRequest.MaxSize)
            {
                return targets;
            }
        }
    }

    private static FilterNode.Field WithIds(IEnumerable<string> ids) =>
        new(FilterColumns.PublicId, FilterOp.In, new JsonArray([.. ids.Select(id => JsonValue.Create(id))]));

    /// <summary>
    /// The model calls of the batch, over the targets and the non-target messages in a window of the last
    /// <c>batch size + <see cref="ContextMessages"/></c> Seq values ending at the last target.
    /// </summary>
    private async Task<IReadOnlyList<Extraction>> PlanAsync(WorkBatch batch, List<MessageRecord> targets, CancellationToken ct)
    {
        var targetIds = targets.Select(message => message.PublicId).ToHashSet(StringComparer.Ordinal);
        var lastSeq = targets[^1].Seq;
        // Seq values are unique per session, so this range holds at most batch size + ContextMessages messages.
        var window = await _store.Messages.ListRangeAsync(
            batch.WorkspaceName,
            batch.SessionName,
            Math.Max(1, lastSeq - batch.MessageIds.Count - ContextMessages + 1),
            lastSeq,
            ct).ConfigureAwait(false);
        var context = window.Where(message => !targetIds.Contains(message.PublicId)).ToList();

        var candidates = targets.Concat(context).OrderBy(message => message.Seq).ToList();
        var visible = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var all = candidates.Select(message => message.PublicId).ToHashSet(StringComparer.Ordinal);
        foreach (var observer in targetIds.SelectMany(id => batch.WorkOf(id).Observers).Distinct(StringComparer.Ordinal))
        {
            // A scope's observer is no member, so no window applies: it reads all of a session its scope held.
            visible[observer] = ScopeRecord.IsObserverName(observer)
                ? all
                : await ReadVisibleAsync(batch, observer, candidates, ct).ConfigureAwait(false);
        }

        return ExtractionPlan.Create(batch, targets, context, visible, ContextMessages);
    }

    /// <summary>The ids of the <paramref name="candidates"/> (in <c>Seq</c> order) that <paramref name="observer"/> can read.</summary>
    /// <remarks>
    /// A join or leave written by this build during the batch never shows the observer more: a message's Seq never changes,
    /// and membership windows open and close only at the session's next Seq. At worst a stale window left by an earlier
    /// build is discarded, which shows the observer less. An earlier build's rejoin could reactivate such a window; the
    /// mandatory drain before an upgrade (spec §9.4 entry 19) rules that out.
    /// </remarks>
    private async Task<IReadOnlySet<string>> ReadVisibleAsync(
        WorkBatch batch, string observer, List<MessageRecord> candidates, CancellationToken ct)
    {
        var policy = VisibilityPolicy.Create([batch.SessionName], null);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in candidates.Chunk(VisibilityReadSize))
        {
            var read = await _search.ListAsync(
                new MessageSearchRequest(
                    batch.WorkspaceName, new MessageSearchScope.PeerPerspective(observer), WithIds(chunk.Select(message => message.PublicId))),
                new MessageWindow.SeqRange(batch.SessionName, chunk[0].Seq, chunk[^1].Seq, NewestFirst: false),
                VisibilityReadSize,
                policy,
                ct).ConfigureAwait(false);
            visible.UnionWith(read.Select(message => message.PublicId));
        }

        return visible;
    }

    /// <summary>
    /// The user message: the message-level instructions, the extraction's targets marked <c>target</c>, plus its context
    /// messages, taken newest first while they fit <see cref="DeriverOptions.MaxInputTokens"/>. The targets are always
    /// included, even over budget, because they are the subject of the request; context stops at the first message that
    /// does not fit. The result is ordered by Seq but not necessarily contiguous.
    /// </summary>
    private string BuildTranscript(
        Extraction extraction, string target, IReadOnlyList<string> instructions, string system, TextCosts costs)
    {
        var remaining = _options.MaxInputTokens
            - costs.Of(system)
            - costs.OfEnvelope(target, instructions);
        var included = extraction.Targets.Select(message => (message.Seq, Entry: Entry(message, isTarget: true))).ToList();
        // Each entry after the first brings the comma before it.
        remaining -= included.Sum(e => costs.Of(e.Entry)) + included.Count - 1;

        foreach (var message in extraction.Context.OrderByDescending(message => message.Seq))
        {
            var entry = Entry(message, isTarget: false);
            var cost = costs.Of(entry) + 1;
            if (cost > remaining)
            {
                break;
            }

            remaining -= cost;
            included.Add((message.Seq, entry));
        }

        return Transcript(target, instructions, [.. included.OrderBy(e => e.Seq).Select(e => e.Entry)]);
    }

    private static JsonObject Entry(MessageRecord message, bool isTarget)
    {
        var entry = new JsonObject();
        if (isTarget)
        {
            entry["id"] = message.PublicId;
        }

        entry["speaker"] = message.PeerName;
        entry["role"] = isTarget ? "target" : "context";
        entry["sent_at"] = message.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
        entry["content"] = message.Content;
        return entry;
    }

    /// <summary>
    /// The user message's JSON. Message-level instructions arrive with each message, from whoever posts it, so they travel
    /// here as data under <c>message_instructions</c> (present only when there are some), never in the system prompt.
    /// </summary>
    private static string Transcript(string target, IReadOnlyList<string> instructions, IReadOnlyList<JsonObject> entries)
    {
        var transcript = new JsonObject { ["target_peer"] = target };
        if (instructions.Count > 0)
        {
            transcript["message_instructions"] = new JsonArray([.. instructions.Select(text => JsonValue.Create(text))]);
        }

        transcript["messages"] = new JsonArray([.. entries]);
        return transcript.ToJsonString(TranscriptJson);
    }

    /// <summary>Each distinct non-blank message-level instruction of <paramref name="targets"/>, in ordinal order.</summary>
    private static List<string> MessageInstructions(WorkBatch batch, IReadOnlyList<MessageRecord> targets) =>
        targets
            .Select(message => batch.WorkOf(message.PublicId).CustomInstructions)
            .OfType<string>()
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>The resolved workspace/session general and reasoning instructions, for the system prompt.</summary>
    private static string RenderCustomInstructions(ResolvedConfiguration configuration)
    {
        var present = new[] { configuration.CustomInstructions.Value, configuration.Reasoning.CustomInstructions.Value }
            .OfType<string>()
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToList();
        return present.Count == 0
            ? string.Empty
            : $"\n## Additional instructions\n\n{string.Join("\n\n", present)}\n";
    }

    /// <summary>One model call. A missing finish reason is accepted: not every client reports one.</summary>
    /// <exception cref="ModelAnswerException">The provider marked the answer as filtered or cut short.</exception>
    /// <exception cref="InvalidOperationException">The answer is not an <see cref="ExtractionResult"/>.</exception>
    private async Task<ExtractionResult> ExtractAsync(
        string workUnitKey, string workspaceName, string system, string transcript, CancellationToken ct)
    {
        var response = await _chatClients.ForAgent(AgentName).GetResponseAsync<ExtractionResult>(
            [new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, transcript)],
            AgentCallTags.CreateOptions(AgentName, workspaceName, Prompt),
            cancellationToken: ct).ConfigureAwait(false);
        // Checked before the JSON: a filtered or cut answer can still parse, but facts are missing from it or changed.
        if (response.FinishReason is { } reason && (reason == ChatFinishReason.ContentFilter || reason == ChatFinishReason.Length))
        {
            throw FailureReasons.With(
                new ModelAnswerException(
                    $"The deriver model's answer for work unit '{workUnitKey}' is incomplete (finish reason: {reason.Value}); " +
                    "the unit will be retried."),
                reason == ChatFinishReason.Length ? FailureReasons.CutAtProfileLimit : FailureReasons.ContentFiltered);
        }

        return response.TryGetResult(out var result)
            ? result
            : throw FailureReasons.With(
                new InvalidOperationException(
                    $"The deriver model's answer for work unit '{workUnitKey}' is not a valid ExtractionResult JSON object " +
                    $"(finish reason: {response.FinishReason?.Value ?? "none"}); the unit will be retried."),
                FailureReasons.InvalidJson);
    }

    /// <summary>
    /// Keeps the facts with non-blank content whose sources are all in <paramref name="targets"/>, the extraction's own;
    /// drops and counts the rest. A fact with no sources is ungrounded and dropped too.
    /// </summary>
    private List<(string Content, IReadOnlyList<string> Sources)> Validate(
        string workUnitKey, ExtractionResult extraction, IReadOnlyList<MessageRecord> targets)
    {
        var order = targets.Select((message, index) => (message.PublicId, index))
            .ToDictionary(pair => pair.PublicId, pair => pair.index, StringComparer.Ordinal);
        if (extraction.Facts is null)
        {
            LogFactsMissing(workUnitKey);
        }

        var proposed = extraction.Facts ?? [];
        var valid = new List<(string, IReadOnlyList<string>)>();
        foreach (var fact in proposed)
        {
            var content = fact?.Content is null ? string.Empty : ConclusionDeduplicator.Normalize(fact.Content);
            var sources = fact?.SourceMessageIds;
            if (content.Length == 0 || sources is null || sources.Count == 0 || sources.Any(id => id is null || !order.ContainsKey(id)))
            {
                continue;
            }

            valid.Add((content, [.. sources.Distinct(StringComparer.Ordinal).OrderBy(id => order[id])]));
        }

        if (valid.Count < proposed.Count)
        {
            LogInvalidFactsDropped(workUnitKey, proposed.Count - valid.Count, proposed.Count);
        }

        return valid;
    }

    /// <summary>
    /// The embedding of each distinct fact content, or null for one the embedding provider refuses
    /// (<see cref="ProviderFailure.IsInputRefusal"/>), <see cref="MaxEmbeddingInputs"/> to a request, one request after the
    /// other; no request when there are no facts.
    /// </summary>
    /// <remarks>
    /// One input can make the provider refuse a whole request, so a refused request is halved until each refused fact stands
    /// alone: about 2 log2(n) more requests for one refused fact among n, and never more than 2n - 2. The first refusal sends
    /// a probe text before anything is split. If the provider refuses that too, or fails, the facts are not at fault and the
    /// attempt fails with the probe's error. Any failure that is not a refusal propagates.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, ReadOnlyMemory<float>?>> EmbedAsync(
        string workUnitKey, List<ExtractedStatement> facts, CancellationToken ct)
    {
        var embeddings = new Dictionary<string, ReadOnlyMemory<float>?>(StringComparer.Ordinal);
        var requests = new Queue<string[]>(
            facts.Select(fact => fact.Content).Distinct(StringComparer.Ordinal).Chunk(MaxEmbeddingInputs));
        var refused = 0;
        var probed = false;
        while (requests.TryDequeue(out var contents))
        {
            try
            {
                var vectors = await RequestEmbeddingsAsync(workUnitKey, contents, ct).ConfigureAwait(false);
                foreach (var (content, vector) in contents.Zip(vectors))
                {
                    embeddings.Add(content, vector);
                }

                continue;
            }
            catch (Exception refusal) when (ProviderFailure.IsInputRefusal(refusal))
            {
                // Handled below, and not logged with the exception: a provider's message can echo the input.
            }

            if (!probed)
            {
                await EmbeddingRequests.ProbeAsync(_embeddings, ct).ConfigureAwait(false);
                probed = true;
            }

            if (contents.Length == 1)
            {
                embeddings.Add(contents[0], null);
                refused++;
                continue;
            }

            var half = contents.Length / 2;
            requests.Enqueue(contents[..half]);
            requests.Enqueue(contents[half..]);
        }

        if (refused > 0)
        {
            LogFactsRefused(workUnitKey, refused, embeddings.Count);
        }

        return embeddings;
    }

    /// <summary>One embedding request: the vector of each of <paramref name="contents"/>, in their order.</summary>
    private async Task<IReadOnlyList<ReadOnlyMemory<float>>> RequestEmbeddingsAsync(
        string workUnitKey, string[] contents, CancellationToken ct)
    {
        var embeddings = await _embeddings.GenerateAsync(contents, cancellationToken: ct).ConfigureAwait(false);
        if (embeddings.Count != contents.Length || embeddings.Any(e => e.Vector.Length != VectorSpace.Dimensions))
        {
            throw FailureReasons.With(
                new InvalidOperationException(
                    $"The embedding generator returned {embeddings.Count} vectors for {contents.Length} facts of work unit " +
                    $"'{workUnitKey}', or vectors that are not {VectorSpace.Dimensions} long. Check the Embeddings configuration."),
                FailureReasons.WrongVectors);
        }

        return [.. embeddings.Select(embedding => embedding.Vector)];
    }

    /// <summary>
    /// Deduplicates each observer's facts, gathered over all extractions, against its collection once, so a fact two
    /// extractions state counts once per collection.
    /// </summary>
    /// <returns>The changes, and the facts summed over the observers each one reached.</returns>
    private async Task<(DerivationChanges Changes, int ObserverFacts)> BuildChangesAsync(
        WorkBatch batch,
        string target,
        List<ExtractedStatement> facts,
        IReadOnlyDictionary<string, ReadOnlyMemory<float>?> embeddings,
        CancellationToken ct)
    {
        var inserts = new List<NewConclusion>();
        var corroborations = new List<string>();
        var corroborationSources = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var replacements = new List<ConclusionReplacement>();
        var observerFacts = 0;
        foreach (var observer in facts.SelectMany(fact => fact.Observers).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var observed = facts
                .Where(fact => fact.Observers.Contains(observer, StringComparer.Ordinal))
                .Select(fact => new DerivedFact(fact.Content, embeddings[fact.Content], fact.Sources))
                .ToList();
            observerFacts += observed.Count;
            var result = await _deduplicator.DeduplicateAsync(
                batch.WorkspaceName, observer, target, batch.SessionName, observed, ct).ConfigureAwait(false);
            inserts.AddRange(result.Inserts.Select(fact => new NewConclusion(
                observer, target, batch.SessionName, ConclusionLevel.Explicit, fact.Content, fact.Embedding, [], Provenance(fact))));
            foreach (var corroboration in result.Corroborations)
            {
                corroborations.Add(corroboration.ConclusionId);
                corroborationSources[corroboration.ConclusionId] = [.. corroborationSources
                    .GetValueOrDefault(corroboration.ConclusionId, [])
                    .Union(corroboration.SourceMessageIds, StringComparer.Ordinal)];
            }
            replacements.AddRange(result.Replacements);
        }

        return (new DerivationChanges(batch.WorkspaceName, inserts, corroborations, replacements, corroborationSources), observerFacts);
    }

    private JsonObject Provenance(DerivedFact fact)
    {
        var provenance = new JsonObject
        {
            ["prompt_id"] = Prompt.Id,
            ["prompt_version"] = Prompt.Version,
            ["source_message_ids"] = new JsonArray([.. fact.SourceMessageIds.Select(id => JsonValue.Create(id))]),
        };
        if (fact.Embedding is not null)
        {
            // Names the model of the stored vector, so without one it is left to whoever embeds the fact later.
            provenance[VectorSpace.ModelMetadataKey] = _embeddingModel;
        }

        return provenance;
    }

    /// <summary>
    /// The tokens of one batch's texts. Extractions repeat the system prompt and most messages and instructions, so each
    /// distinct text is counted once however many extractions show it.
    /// </summary>
    private sealed class TextCosts(ITokenCounter counter, CancellationToken ct)
    {
        private readonly Dictionary<string, int> _counted = new(StringComparer.Ordinal);

        public int Of(string text)
        {
            if (!_counted.TryGetValue(text, out var tokens))
            {
                tokens = counter.Count(text, ct);
                _counted.Add(text, tokens);
            }

            return tokens;
        }

        public int Of(JsonObject entry) => Of(entry.ToJsonString(TranscriptJson));

        /// <summary>
        /// The user message without its entries. An empty instruction stands for the list that holds the others, and each
        /// comma between two instructions counts as one token.
        /// </summary>
        public int OfEnvelope(string target, IReadOnlyList<string> instructions) =>
            Of(Transcript(target, instructions.Count == 0 ? [] : [string.Empty], []))
            + instructions.Sum(text => Of(JsonValue.Create(text).ToJsonString(TranscriptJson)))
            + Math.Max(0, instructions.Count - 1);
    }

    /// <summary>A validated fact of one extraction, and the observers it reaches.</summary>
    private sealed record ExtractedStatement(string Content, IReadOnlyList<string> Sources, IReadOnlyList<string> Observers);

    private sealed record Derivation(DerivationChanges Changes, int Facts, int ObserverFacts);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reasoning is disabled for every message; completing work unit {WorkUnitKey} ({Items} items) without derivation.")]
    private partial void LogReasoningDisabled(string workUnitKey, int items);

    [LoggerMessage(Level = LogLevel.Information, Message = "Completing work unit {WorkUnitKey} without derivation: {Reason}")]
    private partial void LogSourceGone(string workUnitKey, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped {Dropped} of {Proposed} facts for work unit {WorkUnitKey}: blank content, no sources, or sources that are not targets of the call.")]
    private partial void LogInvalidFactsDropped(string workUnitKey, int dropped, int proposed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The deriver model's answer for work unit {WorkUnitKey} has no 'facts' field; treating it as no facts.")]
    private partial void LogFactsMissing(string workUnitKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The embedding provider refused {Refused} of {Facts} facts for work unit {WorkUnitKey}; they are stored without a vector.")]
    private partial void LogFactsRefused(string workUnitKey, int refused, int facts);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Committed work unit {WorkUnitKey}: {Facts} facts, {Inserts} inserts, {Corroborations} corroborations, {Replacements} replacements.")]
    private partial void LogCommitted(string workUnitKey, int facts, int inserts, int corroborations, int replacements);
}
