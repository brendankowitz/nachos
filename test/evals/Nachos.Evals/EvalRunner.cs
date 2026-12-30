using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Hosting;

namespace Nachos.Evals;

/// <summary>One run's settings, as read from the command line.</summary>
/// <param name="Live">The approved live settings of a live run; null for an offline run.</param>
/// <param name="Levels">The reasoning levels to ask every question at, in the order asked.</param>
/// <param name="GitSha">The revision being evaluated, recorded in the results.</param>
internal sealed record EvalRunSettings(
    LiveSettings? Live, IReadOnlyList<EvalCorpus> Corpora, IReadOnlyList<string> Levels, PricingFile? Pricing, string GitSha)
{
    public EvalMode Mode => Live is null ? EvalMode.Offline : EvalMode.Live;
}

/// <summary>
/// Runs the corpora through Nachos hosted in-process (<see cref="EvalHost"/>): builds each corpus's memory, asks every
/// question at every level through <c>NachosService.ChatAsync</c> with evidence, scores the answers, and records the model
/// calls (<see cref="UsageRecorder"/>) into one <see cref="EvalResults"/>.
/// </summary>
/// <remarks>
/// Offline, the fake AI answers and <see cref="AnswerScorer"/> scores; neither is a quality number. Live, Azure OpenAI answers
/// and the <see cref="LlmJudge"/> grades, and also judges the derived explicit conclusions for precision. The live AI is
/// selected only from <see cref="EvalRunSettings.Live"/>, which <see cref="LiveSettings.Approve"/> alone creates.
/// </remarks>
internal static class EvalRunner
{
    /// <summary>How long a run waits for its memory to be built before it fails.</summary>
    public static TimeSpan QueueTimeout(EvalMode mode) => mode == EvalMode.Offline ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(30);

    /// <summary>A new run id: the start time and a random suffix, always the same length.</summary>
    public static string NewRunId(DateTimeOffset started) =>
        $"{started.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{RandomNumberGenerator.GetHexString(8, lowercase: true)}";

    /// <param name="liveAI">Selects a live run's AI from its approved settings, such as <see cref="EvalHost.AzureOpenAI"/>.</param>
    /// <param name="addServices">Adds to the services of the run's host once its AI is selected; for tests only.</param>
    /// <param name="checkpoint">Given the results so far after each answer.</param>
    /// <remarks>
    /// A model call that fails while asking or judging (<see cref="EvalFailure"/>) is recorded against that answer or
    /// conclusion, and the run goes on. Building the memory has no such allowance: the worker retries, then the run fails.
    /// </remarks>
    /// <exception cref="TimeoutException">The memory was not built in time (<see cref="QueueTimeout"/>).</exception>
    /// <exception cref="InvalidOperationException">A work item was dead-lettered, an embedding given up on, or the host failed.</exception>
    public static async Task<EvalResults> RunAsync(
        EvalRunSettings settings, IConfiguration configuration, Func<LiveSettings, Action<NachosBuilder>> liveAI, CancellationToken ct,
        Action<IServiceCollection>? addServices = null, Func<EvalResults, CancellationToken, Task>? checkpoint = null)
    {
        var started = DateTimeOffset.UtcNow;
        var runId = NewRunId(started);
        Dictionary<string, string>? deployments = settings.Live is { } live
            ? new()
            {
                ["chat"] = live.ChatDeployment,
                ["embedding"] = live.EmbeddingDeployment,
            }
            : null;

        var useAI = settings.Live is null ? EvalHost.FakeAI : liveAI(settings.Live);
        await using var host = EvalHost.Create(configuration, runId, nachos =>
        {
            useAI(nachos);
            addServices?.Invoke(nachos.Services);
        });
        // Before the memory is built, and kept attached while ingestion stops the worker, so the Deriver's calls, the
        // embeddings and every batch's dedup ratio, the last included, are recorded.
        using var recorder = new UsageRecorder(host.Llm, host.WorkerMetrics, host.Embeddings);
        await host.IngestAsync(settings.Corpora, QueueTimeout(settings.Mode), ct).ConfigureAwait(false);
        var judge = deployments is null ? null : new LlmJudge(host.ChatClients.ForAgent(LlmJudge.AgentName));

        var questions = new List<QuestionResult>();
        foreach (var corpus in settings.Corpora)
        {
            foreach (var question in corpus.Questions)
            {
                foreach (var level in settings.Levels)
                {
                    questions.Add(await AskAsync(host, recorder, judge, corpus, question, level, ct).ConfigureAwait(false));
                    if (checkpoint is not null)
                    {
                        await checkpoint(Results(null), ct).ConfigureAwait(false);
                    }
                }
            }
        }

        var precision = judge is null
            ? null
            : AnswerScorer.Precision(await JudgeConclusionsAsync(host, judge, settings.Corpora, ct).ConfigureAwait(false));
        return Results(precision);

        EvalResults Results(PrecisionMetric? judged)
        {
            var workspaces = settings.Corpora.Select(host.Workspace).ToHashSet(StringComparer.Ordinal);
            // Embedding calls carry no workspace; the recorder kept only this host's, so all of them are this run's spend.
            var usage = UsageTotals.Of(recorder.Calls.Where(call => call.Operation == UsageOperation.Embeddings
                    || (call.Workspace is { } workspace && workspaces.Contains(workspace))))
                .Rows(settings.Pricing);
            return new EvalResults(
                runId,
                settings.Mode,
                settings.GitSha,
                started,
                DateTimeOffset.UtcNow,
                [.. settings.Corpora.Select(corpus => new CorpusVersion(corpus.Id, corpus.Version))],
                settings.Levels,
                deployments,
                new EvalMetrics(AnswerScorer.Accuracy(questions), judged, recorder.DedupRatioMean),
                usage,
                [.. questions]);
        }
    }

    private static async Task<QuestionResult> AskAsync(
        EvalHost host, UsageRecorder recorder, LlmJudge? judge, EvalCorpus corpus, EvalQuestion question, string level, CancellationToken ct)
    {
        var workspace = host.Workspace(corpus);
        var before = recorder.Calls.Count;
        DialecticResponse? response = null;
        AnswerVerdict? verdict = null;
        string? failure = null;
        try
        {
            response = await host.AskAsync(corpus, question, level, ct).ConfigureAwait(false);
            verdict = response.Content is { } content && judge is not null
                ? await judge.GradeAnswerAsync(workspace, question, content, ct).ConfigureAwait(false)
                : AnswerScorer.Score(question, response.Content);
        }
        catch (NachosValidationException ex) when (question.ResponseFormat is not null && EvalFailure.Category(ex, ct) is null)
        {
            // The answer did not match response_format even after the retry (the API's 422): the question was answered wrongly.
            verdict = AnswerVerdict.Incorrect;
        }
        catch (InvalidDataException) when (response is not null)
        {
            failure = EvalFailure.UnreadableJudgeReply;
        }
        catch (Exception ex) when (EvalFailure.Category(ex, ct) is { } category)
        {
            failure = category;
        }

        // Questions are asked one at a time and the worker has stopped, so every dialectic call since `before` is this question's.
        var calls = recorder.Calls.Skip(before)
            .Where(call => call.Workspace == workspace && call.Agent == DialecticService.AgentName)
            .ToList();
        var evidence = response?.Evidence;
        return new QuestionResult(
            corpus.Id,
            question.Id,
            question.Kind,
            level,
            verdict ?? AnswerVerdict.Failed,
            response?.Content,
            new EvidenceCounts(evidence?.Conclusions.Count ?? 0, evidence?.Messages.Count ?? 0, evidence?.ToolCalls.Count ?? 0),
            Total(calls.Select(call => call.InputTokens)),
            Total(calls.Select(call => call.OutputTokens)),
            failure);
    }

    /// <summary>The sum, or null when any count is unknown: a partial sum would understate the question's tokens.</summary>
    private static long? Total(IEnumerable<long?> tokens)
    {
        var counts = tokens.ToList();
        return counts.Any(count => count is null) ? null : counts.Sum(count => count!.Value);
    }

    /// <summary>Judges every explicit conclusion derived for each corpus against that corpus's facts of the same pair.</summary>
    private static async Task<List<ConclusionVerdict>> JudgeConclusionsAsync(
        EvalHost host, LlmJudge judge, IReadOnlyList<EvalCorpus> corpora, CancellationToken ct)
    {
        var verdicts = new List<ConclusionVerdict>();
        foreach (var corpus in corpora)
        {
            foreach (var conclusion in await host.ExplicitConclusionsAsync(corpus, ct).ConfigureAwait(false))
            {
                var facts = corpus.Facts
                    .Where(fact => fact.Observer == conclusion.ObserverId && fact.Observed == conclusion.ObservedId)
                    .ToList();
                bool? supported = null;
                try
                {
                    supported = await judge.IsSupportedAsync(host.Workspace(corpus), conclusion.ObserverId, conclusion.ObservedId,
                        conclusion.Content, facts, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidDataException || EvalFailure.Category(ex, ct) is not null)
                {
                    // Left null: counted as not judged, apart from the unsupported ones.
                }
                verdicts.Add(new ConclusionVerdict(corpus.Id, conclusion.Content, supported));
            }
        }

        return verdicts;
    }
}
