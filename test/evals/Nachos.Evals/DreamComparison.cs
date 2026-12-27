using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Core.Dreaming;

namespace Nachos.Evals;

/// <summary>The scripted models of a <see cref="DreamComparison"/>.</summary>
/// <param name="Dialectic">The model that answers the question: one script per call, since each arm asks once.</param>
/// <param name="Dream">The model that dreams, given the ids of the explicit conclusions the dream cites.</param>
internal sealed record ScriptedModels(Func<ReplayChatClient> Dialectic, Func<IReadOnlyList<string>, ReplayChatClient> Dream)
{
    /// <summary>
    /// The scripts <paramref name="question"/>'s <c>offline</c> block describes: the dialectic replays its steps, and the omni
    /// dream finds nothing by deduction, then records the dream's pattern as one inductive conclusion citing the premises.
    /// </summary>
    /// <exception cref="InvalidOperationException">The question scripts no dream.</exception>
    public static ScriptedModels For(EvalQuestion question)
    {
        var offline = question.Offline;
        var dream = offline.Dream ?? throw new InvalidOperationException($"Question '{question.Id}' scripts no dream.");
        return new ScriptedModels(
            () =>
            {
                var client = new ReplayChatClient("eval-scripted-model");
                foreach (var step in offline.Steps)
                {
                    if (step.Calls is { } calls)
                    {
                        client.EnqueueToolCalls([.. calls.Select(call => (call.Tool, call.Arguments.DeepClone().AsObject()))]);
                    }
                    else
                    {
                        client.EnqueueText(step.Answer!);
                    }
                }

                return client;
            },
            premiseIds => new ReplayChatClient("eval-scripted-dream-model")
                .EnqueueText("nothing to deduce")
                .EnqueueToolCalls([(DreamToolNames.CreateInductiveConclusions, new JsonObject
                {
                    ["items"] = new JsonArray(new JsonObject
                    {
                        ["content"] = dream.Pattern,
                        ["source_ids"] = new JsonArray([.. premiseIds.Select(id => JsonValue.Create(id))]),
                        ["pattern_type"] = "behavior",
                        ["confidence"] = "high",
                    }),
                })])
                .EnqueueText("recorded one pattern"));
    }
}

/// <summary>A conclusion as the comparison reports it: its level and text, and the text of the conclusions it cites.</summary>
internal sealed record ConclusionView(string Level, string Content, IReadOnlyList<string> Sources);

/// <summary>One arm: the conclusions the dialectic prefetch and the answer's evidence held, and how the answer scored.</summary>
internal sealed record DreamArm(
    string Name, IReadOnlyList<ConclusionView> Prefetch, IReadOnlyList<ConclusionView> Evidence, AnswerVerdict Verdict);

/// <summary>
/// One cross-session question asked of the same memory before and after a dream: what the dialectic prefetch (the
/// conclusions placed in the model's input) and the answer's evidence held in each arm. Offline only, with a scripted
/// dream and a scripted dialectic, so it shows that a dream's conclusions reach the prefetch and the evidence, not what
/// a model would conclude from the corpus.
/// </summary>
/// <param name="Premises">The text of the explicit conclusions the scripted dream cites, in the order the corpus scripts them.</param>
internal sealed record DreamComparison(string CorpusId, string QuestionId, IReadOnlyList<string> Premises, DreamArm Without, DreamArm With)
{
    private static readonly string[] DocumentKeys = ["explicit_conclusions", "higher_level_conclusions"];
    private const string InductiveLevel = "inductive";

    /// <summary>
    /// Builds the memory of <paramref name="corpus"/> with the fake AI, asks <paramref name="question"/> of it, has
    /// <paramref name="models"/>' dream run over the question's observer and observed, and asks again.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="mode"/> is not <see cref="EvalMode.Offline"/> (checked before any host or model is built), the
    /// question scripts no dream, one of its premises is not a conclusion of the memory, or a conclusion cites one the
    /// comparison cannot name (<see cref="Resolve"/>); or the run did not follow its scripts: the dream left work pending or in
    /// progress in the queue, a model's script was not fully consumed (<see cref="ReplayChatClient.RequireConsumed"/>), or the
    /// prefetch after the dream lacks exactly the dream's one inductive conclusion (<see cref="RequireInductiveRow"/>).
    /// </exception>
    public static async Task<DreamComparison> RunAsync(
        EvalMode mode, EvalCorpus corpus, EvalQuestion question, ScriptedModels models, CancellationToken ct)
    {
        if (mode != EvalMode.Offline)
        {
            throw new InvalidOperationException("The dream comparison is offline only: its models are scripts.");
        }

        var dream = question.Offline.Dream
            ?? throw new InvalidOperationException($"Question '{question.Id}' of corpus '{corpus.Id}' scripts no dream.");
        var configuration = new ConfigurationBuilder().Build();
        var runId = EvalRunner.NewRunId(DateTimeOffset.UtcNow);
        var timeout = EvalRunner.QueueTimeout(EvalMode.Offline);

        await using var memory = EvalHost.Create(configuration, runId, EvalHost.FakeAI);
        await memory.IngestAsync([corpus], timeout, ct).ConfigureAwait(false);
        var conclusions = await memory.ExplicitConclusionsAsync(corpus, ct).ConfigureAwait(false);
        var texts = conclusions.ToDictionary(conclusion => conclusion.Id, conclusion => conclusion.Content, StringComparer.Ordinal);
        var premiseIds = dream.Premises.Select(premise => conclusions
            .Where(c => c.ObserverId == question.Observer && c.ObservedId == question.Observed && c.Content == premise)
            .Select(c => c.Id).FirstOrDefault()
            ?? throw new InvalidOperationException($"No conclusion of the memory states the dream's premise '{premise}'.")).ToList();

        var without = await AskAsync("Without the dream", memory, configuration, runId, corpus, question, models, texts, ct).ConfigureAwait(false);

        // One model, made once: what the dream leaves unasked of it is checked below.
        var dreamModel = models.Dream(premiseIds);
        await using (var dreamer = EvalHost.Create(
            configuration, runId, nachos => nachos.UseFakeAI().UseChatClient((_, _) => dreamModel), memory.Store))
        {
            await dreamer.DreamAsync(corpus, question.Observer, question.Observed, timeout, ct).ConfigureAwait(false);

            // The drain does not wait for a dream that failed and is waiting to retry, so a dream that did not complete would
            // otherwise be compared as if it had.
            var queue = (await memory.Store.WorkQueue
                .GetStatusAsync(dreamer.Workspace(corpus), null, null, null, ct).ConfigureAwait(false)).Totals;
            if (queue.Pending != 0 || queue.InProgress != 0)
            {
                throw new InvalidOperationException(
                    $"The dream of corpus '{corpus.Id}' did not complete: its workspace's queue holds {queue.Pending} pending and "
                    + $"{queue.InProgress} in progress work items (a dream that failed waits pending, to retry).");
            }
        }

        dreamModel.RequireConsumed("The dream model");
        var with = await AskAsync("With the dream", memory, configuration, runId, corpus, question, models, texts, ct).ConfigureAwait(false);
        RequireInductiveRow(with.Prefetch, dream.Pattern, dream.Premises);
        return new DreamComparison(corpus.Id, question.Id, dream.Premises, without, with);
    }

    /// <summary>
    /// The dream must reach the dialectic: its prefetch holds exactly one inductive conclusion, the dream's pattern, citing exactly
    /// the dream's premises. Anything else means the dream wrote nothing, or something other than the script says.
    /// </summary>
    /// <exception cref="InvalidOperationException">The prefetch holds no such conclusion, or others besides it.</exception>
    internal static void RequireInductiveRow(IReadOnlyList<ConclusionView> prefetch, string pattern, IReadOnlyList<string> premises)
    {
        var inductive = prefetch.Where(row => row.Level == InductiveLevel).ToList();
        if (inductive.Count != 1)
        {
            throw new InvalidOperationException(
                $"With the dream: the dialectic prefetch holds {inductive.Count} inductive conclusions, not the one the dream records ('{pattern}').");
        }

        var row = inductive[0];
        if (row.Content != pattern)
        {
            throw new InvalidOperationException(
                $"With the dream: the prefetch's inductive conclusion is '{row.Content}', not the dream's pattern '{pattern}'.");
        }

        if (!row.Sources.Order(StringComparer.Ordinal).SequenceEqual(premises.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"With the dream: the prefetch's inductive conclusion '{pattern}' cites [{string.Join("; ", row.Sources)}], "
                + $"not the dream's premises [{string.Join("; ", premises)}].");
        }
    }

    /// <summary>
    /// The comparison as a report: <c>\n</c> line endings, so equal runs give byte-identical text on every platform, and free
    /// of ids and times. <paramref name="headingLevel"/> is the level of the title; the arms' headings are one deeper.
    /// </summary>
    public string ToMarkdown(int headingLevel = 1)
    {
        var title = new string('#', headingLevel);
        var report = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"{title} Dream comparison: {MarkdownText.Literal(CorpusId)} / {MarkdownText.Literal(QuestionId)}\n\n")
            .Append("> **Offline wiring evidence.** Memory is built by the fake AI and the dream and the dialectic are scripts, so this "
                + "does not measure model quality, and it makes no comparison with M4. It shows what the dialectic received and cited "
                + "before and after a dream.\n\n")
            .Append("The scripted dream cites these conclusions of the memory as its premises:\n\n");
        foreach (var premise in Premises)
        {
            report.Append(CultureInfo.InvariantCulture, $"- {MarkdownText.Literal(premise)}\n");
        }

        report.Append('\n');
        Append(report, headingLevel + 1, Without);
        Append(report, headingLevel + 1, With);
        return report.ToString();
    }

    private static void Append(StringBuilder report, int headingLevel, DreamArm arm)
    {
        report.Append(CultureInfo.InvariantCulture, $"{new string('#', headingLevel)} {MarkdownText.Literal(arm.Name)}\n\n")
            .Append(CultureInfo.InvariantCulture, $"Scripted answer scored: {arm.Verdict}\n\n");
        AppendRows(report, "Prefetch", arm.Prefetch);
        AppendRows(report, "Evidence", arm.Evidence);
    }

    private static void AppendRows(StringBuilder report, string title, IReadOnlyList<ConclusionView> rows)
    {
        report.Append(CultureInfo.InvariantCulture, $"{title} ({rows.Count} conclusions):\n\n");
        foreach (var row in rows)
        {
            report.Append(CultureInfo.InvariantCulture, $"- &#91;{MarkdownText.Literal(row.Level)}&#93; {MarkdownText.Literal(row.Content)}");
            if (row.Sources.Count > 0)
            {
                report.Append(" (from: ").AppendJoin("; ", row.Sources.Select(MarkdownText.Literal)).Append(')');
            }

            report.Append('\n');
        }

        report.Append('\n');
    }

    private static async Task<DreamArm> AskAsync(
        string name,
        EvalHost memory,
        IConfiguration configuration,
        string runId,
        EvalCorpus corpus,
        EvalQuestion question,
        ScriptedModels models,
        IReadOnlyDictionary<string, string> texts,
        CancellationToken ct)
    {
        var model = new RequestRecordingClient(models.Dialectic());
        await using var host = EvalHost.Create(configuration, runId, nachos => nachos.UseFakeAI().UseChatClient((_, _) => model), memory.Store);

        var response = await host.AskAsync(corpus, question, OfflineScript.Level, ct).ConfigureAwait(false);
        model.Script.RequireConsumed($"{name} (dialectic model)");

        var evidence = response.Evidence ?? throw new InvalidOperationException("The answer carries no evidence.");
        return new DreamArm(
            name,
            Prefetch(model.FirstRequest, texts),
            Sorted(evidence.Conclusions.Select(c => new ConclusionView(c.Level, c.Content, Resolve(c.SourceIds, texts)))),
            AnswerScorer.Score(question, response.Content));
    }

    /// <summary>The conclusions of the document the dialectic put in the model's first request.</summary>
    private static List<ConclusionView> Prefetch(IReadOnlyList<ChatMessage> request, IReadOnlyDictionary<string, string> texts)
    {
        var document = request
            .Where(message => message.Role == ChatRole.User && message.Text.StartsWith('{'))
            .Select(message => JsonNode.Parse(message.Text)!.AsObject())
            .First(node => node.ContainsKey("explicit_conclusions"));
        return Sorted(DocumentKeys
            .SelectMany(key => document[key]!.AsArray().Select(row => row!.AsObject()))
            .Select(row => new ConclusionView(
                row["level"]!.GetValue<string>(),
                row["content"]!.GetValue<string>(),
                Resolve(row["source_ids"]?.AsArray().Select(id => id!.GetValue<string>()) ?? [], texts))));
    }

    /// <summary>
    /// The cited conclusions' text in a fixed order, so the ids, which differ from run to run, stay out of the report.
    /// An id the memory's explicit conclusions do not name is refused, not printed: it would put a random id in the report.
    /// </summary>
    /// <exception cref="InvalidOperationException">An id names no explicit conclusion of the memory.</exception>
    internal static List<string> Resolve(IEnumerable<string> ids, IReadOnlyDictionary<string, string> texts) =>
        [.. ids.Select(id => texts.TryGetValue(id, out var text)
            ? text
            : throw new InvalidOperationException("A conclusion cites a conclusion the comparison cannot name, so its text cannot be reported without an id."))
            .Order(StringComparer.Ordinal)];

    private static List<ConclusionView> Sorted(IEnumerable<ConclusionView> rows) =>
        [.. rows.OrderBy(row => row.Level, StringComparer.Ordinal).ThenBy(row => row.Content, StringComparer.Ordinal)];

    /// <summary>Keeps the messages of the first request, which carry the dialectic's prefetched document.</summary>
    private sealed class RequestRecordingClient(ReplayChatClient inner) : DelegatingChatClient(inner)
    {
        private IReadOnlyList<ChatMessage>? _first;

        public ReplayChatClient Script => inner;

        public IReadOnlyList<ChatMessage> FirstRequest => _first ?? throw new InvalidOperationException("The model was never called.");

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _first ??= [.. messages];
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
