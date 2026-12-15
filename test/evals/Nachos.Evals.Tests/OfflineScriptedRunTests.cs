using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// The scripted run: every corpus question's <c>offline</c> script played by <see cref="ScriptedChatClient"/> through the
/// real dialectic loop, over memory the real Deriver built from the corpus.
/// </summary>
/// <remarks>
/// The fake AI's chat client is internal to Core, so one host cannot answer the Deriver with it and the dialectic with a
/// script. The memory is therefore built once by an offline host (fake AI, real Deriver; <see cref="IngestedCorpora"/>),
/// and each question is asked by a second host over the same in-memory store whose only chat client is the script.
/// </remarks>
public sealed class OfflineScriptedRunTests(IngestedCorpora ingested) : IClassFixture<IngestedCorpora>
{
    private const string LoopPrompt = "dialectic@1";
    private const string SynthesisPrompt = "dialectic-synthesis@1";
    private const string ScriptedModel = "eval-scripted-model";

    // Distinct per role, so a call attributed to the wrong prompt moves tokens between the two totals.
    private static readonly (long Input, long Output) LoopUsage = (101, 7);
    private static readonly (long Input, long Output) SynthesisUsage = (1003, 59);

    public static TheoryData<string, string> Questions()
    {
        var data = new TheoryData<string, string>();
        foreach (var corpus in EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory))
        {
            foreach (var question in corpus.Questions)
            {
                data.Add(corpus.Id, question.Id);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Questions))]
    public async Task ScriptedQuestion_MeetsExpectedOutcome(string corpusId, string questionId)
    {
        var (corpus, question) = ingested.Find(corpusId, questionId);

        var played = await PlayAsync(corpus, question);

        var expected = question.Offline.Expected;
        played.Response.Evidence.ShouldNotBeNull().ToolCalls.Select(call => call.ToolName).ShouldBe(expected.ToolCalls);
        AnswerScorer.Score(question, played.Response.Content).ShouldBe(AnswerVerdict.Correct);
        if (expected.ContentNull)
        {
            played.Response.Content.ShouldBeNull();
        }
        else
        {
            var content = played.Response.Content.ShouldNotBeNull();
            AnswerScorer.Contains(content, expected.AnswerContains!).ShouldBeTrue($"'{content}' lacks '{expected.AnswerContains}'.");
            if (question.AnswerValues is { } values)
            {
                AnswerScorer.MatchesValues(values, content).ShouldBeTrue(content);
            }
        }
    }

    [Fact]
    public async Task Fact_Temporal_CrossSession_Structured_EachCovered()
    {
        string[] timeWindowTools = [DialecticToolNames.GetMessagesByDateRange, DialecticToolNames.SearchMessagesTemporal];
        foreach (var kind in new[] { QuestionKind.Fact, QuestionKind.Temporal, QuestionKind.CrossSession, QuestionKind.Structured })
        {
            var questions = ingested.Corpora.SelectMany(c => c.Questions.Where(q => q.Kind == kind).Select(q => (Corpus: c, Question: q))).ToList();
            questions.ShouldNotBeEmpty($"no {kind} question");
            var plays = new List<Played>();
            foreach (var (corpus, question) in questions)
            {
                var played = await PlayAsync(corpus, question);
                AnswerScorer.Score(question, played.Response.Content).ShouldBe(AnswerVerdict.Correct, $"{question.Id}");
                played.Response.Evidence!.ToolCalls.ShouldNotBeEmpty($"{question.Id} ran no tool");
                plays.Add(played);
            }

            var evidence = plays.Select(p => p.Response.Evidence!).ToList();
            switch (kind)
            {
                case QuestionKind.Temporal:
                    evidence.ShouldAllBe(e => e.ToolCalls.Any(call => timeWindowTools.Contains(call.ToolName)));
                    break;
                case QuestionKind.CrossSession:
                    evidence.ShouldAllBe(e => SessionsRead(e) >= 2);
                    break;
                case QuestionKind.Structured:
                    // At least one structured script plays the retry, and the loop, synthesis and retry were each called.
                    plays.ShouldContain(p => p.Question.Offline.PlaysRetry && p.Requests == p.Question.Offline.Steps.Count);
                    break;
            }
        }
    }

    [Fact]
    public async Task Abstention_ContentNull_IsCorrect()
    {
        var abstentions = ingested.Corpora
            .SelectMany(c => c.Questions.Where(q => q.Kind == QuestionKind.Abstention).Select(q => (Corpus: c, Question: q)))
            .ToList();
        abstentions.ShouldNotBeEmpty();
        foreach (var (corpus, question) in abstentions)
        {
            var played = await PlayAsync(corpus, question);

            // The script's loop does answer in prose, but nothing was read, so the service answers content: null (D7).
            question.Offline.Steps[^1].Answer.ShouldNotBeNull();
            played.Response.Content.ShouldBeNull();
            played.Response.Evidence!.Conclusions.ShouldBeEmpty();
            played.Response.Evidence.Messages.ShouldBeEmpty();
            AnswerScorer.Score(question, played.Response.Content).ShouldBe(AnswerVerdict.Correct);
            AnswerScorer.Score(question, question.Offline.Steps[^1].Answer).ShouldBe(AnswerVerdict.Incorrect);
        }
    }

    [Fact]
    public async Task ScriptedRun_ExactUsageTotals()
    {
        var calls = new List<LlmCall>();
        var (loopCalls, synthesisCalls) = (0, 0);
        foreach (var corpus in ingested.Corpora)
        {
            foreach (var question in corpus.Questions)
            {
                calls.AddRange((await PlayAsync(corpus, question)).Calls);
                // Declared by the script, never read from the recorded tags.
                loopCalls += question.Offline.CallsIn(StepRole.Loop);
                synthesisCalls += question.Offline.CallsIn(StepRole.Synthesis) + question.Offline.CallsIn(StepRole.Retry);
            }
        }

        var totals = UsageTotals.Of(calls).ByPromptAndModel;
        totals.Keys.ShouldBe([(LoopPrompt, ScriptedModel), (SynthesisPrompt, ScriptedModel)], ignoreOrder: true);
        totals[(LoopPrompt, ScriptedModel)].ShouldBe(
            new TokenCount(loopCalls, loopCalls * LoopUsage.Input, loopCalls * LoopUsage.Output));
        totals[(SynthesisPrompt, ScriptedModel)].ShouldBe(
            new TokenCount(synthesisCalls, synthesisCalls * SynthesisUsage.Input, synthesisCalls * SynthesisUsage.Output));
        synthesisCalls.ShouldBeGreaterThan(0);
    }

    private static int SessionsRead(Evidence evidence) =>
        evidence.Conclusions.Select(c => c.SessionId).Concat(evidence.Messages.Select(m => m.SessionId))
            .OfType<string>().Distinct(StringComparer.Ordinal).Count();

    /// <summary>
    /// Plays <paramref name="question"/>'s script through a host whose only chat client is the script, over the ingested
    /// memory, and checks the loop made exactly the scripted calls.
    /// </summary>
    private async Task<Played> PlayAsync(EvalCorpus corpus, EvalQuestion question)
    {
        var script = Script(question.Offline);
        await using var host = EvalHost.Create(
            IngestedCorpora.Configuration, ingested.RunId,
            nachos => nachos.UseFakeAI().UseChatClient((_, _) => script),
            ingested.Host.Store);
        using var recorder = new UsageRecorder(host.Llm, host.WorkerMetrics, embeddings: null);

        var response = await host.AskAsync(corpus, question, OfflineScript.Level, CancellationToken.None);

        script.Requests.Count.ShouldBe(question.Offline.Steps.Count, $"{question.Id}: the loop did not make exactly the scripted calls");
        var workspace = host.Workspace(corpus);
        var calls = recorder.Calls.Where(call => call.Workspace == workspace && call.Agent == DialecticService.AgentName).ToList();
        return new Played(question, response, script.Requests.Count, calls);
    }

    private static ScriptedChatClient Script(OfflineScript offline)
    {
        var client = new ScriptedChatClient(ScriptedModel);
        foreach (var step in offline.Steps)
        {
            var usage = step.Role == StepRole.Loop ? Usage(LoopUsage) : Usage(SynthesisUsage);
            if (step.Calls is { } calls)
            {
                // ScriptedChatClient takes a usage override only for a round of one call.
                var call = calls.ShouldHaveSingleItem("a scripted round of several calls cannot carry a known usage");
                client.EnqueueToolCall(call.Tool, call.Arguments.DeepClone().AsObject(), usage);
            }
            else
            {
                client.EnqueueText(step.Answer!, usage);
            }
        }

        return client;
    }

    private static UsageDetails Usage((long Input, long Output) tokens) => new()
    {
        InputTokenCount = tokens.Input,
        OutputTokenCount = tokens.Output,
        TotalTokenCount = tokens.Input + tokens.Output,
    };

    private sealed record Played(EvalQuestion Question, DialecticResponse Response, int Requests, IReadOnlyList<LlmCall> Calls);
}

/// <summary>The three corpora ingested once by an offline host (fake AI, real Deriver), whose store the scripted hosts share.</summary>
public sealed class IngestedCorpora : IAsyncLifetime
{
    internal static IConfiguration Configuration { get; } = new ConfigurationBuilder().Build();

    internal string RunId { get; } = EvalRunner.NewRunId(DateTimeOffset.UtcNow);

    internal IReadOnlyList<EvalCorpus> Corpora { get; } = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory);

    internal EvalHost Host { get; private set; } = null!;

    internal (EvalCorpus Corpus, EvalQuestion Question) Find(string corpusId, string questionId)
    {
        var corpus = Corpora.Single(c => c.Id == corpusId);
        return (corpus, corpus.Questions.Single(q => q.Id == questionId));
    }

    public async Task InitializeAsync()
    {
        Host = EvalHost.Create(Configuration, RunId, EvalHost.FakeAI);
        await Host.IngestAsync(Corpora, EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None);
    }

    public async Task DisposeAsync() => await Host.DisposeAsync();
}
