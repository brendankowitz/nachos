using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Nachos.Hosting;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// The comparison inside the ordinary runner and the command line: the scripted questions marked by <c>offline.dream</c>
/// are compared separately from ordinary scoring and ingestion, so the ordinary metrics of an offline run do not depend on
/// whether the comparison corpus is selected, and a live run never reaches that corpus. No test here runs a live run: live
/// selection is pinned through the pure selector and through the command line's refusal, with a live AI that throws if it
/// is ever reached and an approval passed by parameter only (the process environment never holds it).
/// </summary>
public sealed class DreamComparisonRunTests(OfflineRunsFixture runs) : IClassFixture<OfflineRunsFixture>, IDisposable
{
    private const string ComparisonCorpus = "cross-session-dreaming";
    private const string Endpoint = "https://eval-comparison.invalid/";

    private readonly string _directory = Directory.CreateTempSubdirectory("nachos-evals-comparison-").FullName;
    private int _liveAIReached;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void OrdinaryMetricsAreIdenticalWithAndWithoutTheComparisonCorpus()
    {
        var (with, without) = (runs.WithComparisonCorpus, runs.WithoutComparisonCorpus);

        // Everything the ordinary questions measured: scores, evidence counts, tokens, dedup ratio and spend.
        Json(with.Metrics).ShouldBe(Json(without.Metrics));
        Json(with.Questions).ShouldBe(Json(without.Questions));
        Json(with.Usage).ShouldBe(Json(without.Usage));
        with.Questions.ShouldNotContain(question => question.Corpus == ComparisonCorpus);
    }

    [Theory]
    [InlineData("cross-session-dreaming")]
    [InlineData("team-project,cross-session-dreaming")]
    [InlineData("cross-session-dreaming,team-project")]
    public async Task LiveRun_NamingTheComparisonCorpus_IsRefusedBeforeAnythingIsBuilt(string corpora)
    {
        var (exit, error, output) = await RunLiveAsync(corpora);

        exit.ShouldBe(Program.UsageError);
        error.ShouldContain($"'{ComparisonCorpus}'");
        error.ShouldContain("offline-only");
        _liveAIReached.ShouldBe(0);
        Directory.Exists(output).ShouldBeFalse();
    }

    [Fact]
    public async Task LiveRun_RepeatedOrUnknownCorporaAreStillReportedAsSuch()
    {
        var (repeatedExit, repeated, _) = await RunLiveAsync($"{ComparisonCorpus},{ComparisonCorpus}");
        var (unknownExit, unknown, _) = await RunLiveAsync($"{ComparisonCorpus},no-such-corpus");

        repeatedExit.ShouldBe(Program.UsageError);
        repeated.ShouldContain($"--corpus names '{ComparisonCorpus}' twice.");
        repeated.ShouldNotContain("offline-only");
        unknownExit.ShouldBe(Program.UsageError);
        unknown.ShouldContain("no corpus 'no-such-corpus'");
        unknown.ShouldNotContain("offline-only");
        _liveAIReached.ShouldBe(0);
    }

    [Fact]
    public async Task LiveRun_NamingOnlyOrdinaryCorpora_IsNotRefused()
    {
        var (exit, error, _) = await RunLiveAsync("team-project");

        // Past the corpus check: it reaches the live AI, which here throws, and the run fails.
        exit.ShouldBe(Program.Failed);
        error.ShouldNotContain("offline-only");
        _liveAIReached.ShouldBe(1);
    }

    [Fact]
    public void CorpusSelectionForOrdinaryRuns_DropsNothingOffline_AndTheComparisonCorpusLive()
    {
        var all = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory);

        EvalCorpus.ForMode(all, EvalMode.Offline).Select(corpus => corpus.Id).ShouldBe(all.Select(corpus => corpus.Id));
        EvalCorpus.ForMode(all, EvalMode.Live).Select(corpus => corpus.Id)
            .ShouldBe(all.Select(corpus => corpus.Id).Where(id => id != ComparisonCorpus));
    }

    [Fact]
    public void EveryCorpusButTheComparisonCorpusAsksAllItsQuestionsOrdinarily()
    {
        // Independent of the selector: a dream block added to an ordinary question would silently move it out of scoring.
        var ordinary = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Where(corpus => corpus.Id != ComparisonCorpus).ToList();

        ordinary.ShouldNotBeEmpty();
        foreach (var corpus in ordinary)
        {
            corpus.OrdinaryQuestions.ShouldBe(corpus.Questions, $"corpus '{corpus.Id}'");
        }
    }

    [Fact]
    public void LiveRun_OfOnlyComparisonOnlyCorpora_IsRefusedBeforeAnyProviderIsCreated()
    {
        var comparison = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Where(corpus => corpus.Id == ComparisonCorpus).ToList();

        var refusal = Should.Throw<InvalidOperationException>(() => EvalCorpus.ForMode(comparison, EvalMode.Live));

        refusal.Message.ShouldContain(ComparisonCorpus);
        refusal.Message.ShouldContain("offline-only");
        // Offline still takes it, and a live selection of nothing stays nothing.
        EvalCorpus.ForMode(comparison, EvalMode.Offline).ShouldBe(comparison);
        EvalCorpus.ForMode([], EvalMode.Live).ShouldBeEmpty();
    }

    [Fact]
    public async Task LiveRun_OfOnlyComparisonOnlyCorporaByDefault_FailsWithoutCreatingTheLiveAI()
    {
        var directory = Path.Combine(_directory, "corpora");
        Directory.CreateDirectory(directory);
        File.Copy(Path.Combine(CorpusTests.CorporaDirectory, $"{ComparisonCorpus}.json"), Path.Combine(directory, $"{ComparisonCorpus}.json"));

        var (exit, error, output) = await RunLiveAsync(corpora: null, directory);

        exit.ShouldBe(Program.Failed);
        error.ShouldContain("offline-only");
        _liveAIReached.ShouldBe(0);
        Directory.Exists(output).ShouldBeFalse();
    }

    [Fact]
    public void OnlyACorpusWhoseEveryQuestionIsComparedIsComparisonOnly()
    {
        var all = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory);
        var comparison = all.Single(corpus => corpus.Id == ComparisonCorpus);
        var ordinary = all.First(corpus => corpus.Id != ComparisonCorpus);

        comparison.ComparisonOnly.ShouldBeTrue();
        comparison.OrdinaryQuestions.ShouldBeEmpty();
        all.Where(corpus => corpus.Id != ComparisonCorpus).ShouldAllBe(corpus => !corpus.ComparisonOnly);

        // A corpus that also has ordinary questions is run live, without its compared question.
        var mixed = comparison with { Questions = [.. comparison.Questions, .. ordinary.Questions] };
        mixed.ComparisonOnly.ShouldBeFalse();
        mixed.OrdinaryQuestions.ShouldBe(ordinary.Questions);
        EvalCorpus.ForMode([mixed], EvalMode.Live).ShouldHaveSingleItem().ShouldBe(mixed);
    }

    [Fact]
    public void OfflineRunReportsTheComparisonSeparatelyFromOrdinaryScoring()
    {
        var results = runs.WithComparisonCorpus;

        results.Corpora.ShouldContain(corpus => corpus.Id == ComparisonCorpus);
        var comparison = results.DreamComparisons.ShouldNotBeNull().ShouldHaveSingleItem();
        comparison.CorpusId.ShouldBe(ComparisonCorpus);
        comparison.Without.Verdict.ShouldBe(AnswerVerdict.Correct);
        comparison.With.Verdict.ShouldBe(AnswerVerdict.Correct);
        comparison.With.Prefetch.ShouldContain(row => row.Level == "inductive");
        comparison.Without.Prefetch.ShouldNotContain(row => row.Level == "inductive");
        comparison.Premises.ShouldNotBeEmpty();

        var json = JsonNode.Parse(results.ToJson())!.AsObject();
        json["dream_comparisons"]!.AsArray().ShouldHaveSingleItem();
        json["corpora"]!.AsArray().Select(corpus => corpus!["id"]!.GetValue<string>()).ShouldContain(ComparisonCorpus);

        var markdown = results.ToMarkdown();
        markdown.ShouldContain("## Dream comparisons (offline wiring evidence)");
        markdown.ShouldContain("### Dream comparison: cross-session-dreaming / ");
        markdown.ShouldContain("#### With the dream");
        markdown.ShouldContain("does not measure model quality");
        markdown.ShouldNotContain("\r");
        // The comparison section follows every ordinary section, and its question is not a row of the Questions table.
        markdown.IndexOf("## Dream comparisons", StringComparison.Ordinal)
            .ShouldBeGreaterThan(markdown.IndexOf("## Questions", StringComparison.Ordinal));
    }

    [Fact]
    public void ResultsWithoutAComparisonKeepTheirOldShape()
    {
        var results = runs.WithoutComparisonCorpus;

        results.DreamComparisons.ShouldBeNull();
        results.ToJson().ShouldNotContain("dream_comparison");
        results.ToMarkdown().ShouldNotContain("Dream comparison");
        EvalResults.FromJson(results.ToJson()).ToJson().ShouldBe(results.ToJson());
    }

    [Fact]
    public void ResultsFileWrittenBeforeComparisonsExistedStillReads()
    {
        // The with-comparison run's JSON, minus the field: exactly what an older run wrote.
        var json = JsonNode.Parse(runs.WithComparisonCorpus.ToJson())!.AsObject();
        json.Remove("dream_comparisons").ShouldBeTrue();

        var old = EvalResults.FromJson(json.ToJsonString());

        old.DreamComparisons.ShouldBeNull();
        old.ToJson().ShouldNotContain("dream_comparison");
        old.ToMarkdown().ShouldNotContain("Dream comparison");
    }

    [Fact]
    public void ResultsWithAComparisonRoundTripThroughJson()
    {
        var results = runs.WithComparisonCorpus;

        var again = EvalResults.FromJson(results.ToJson());

        again.ToJson().ShouldBe(results.ToJson());
        again.ToMarkdown().ShouldBe(results.ToMarkdown());
        // Repricing keeps the comparison.
        results.Reprice(null).DreamComparisons.ShouldBeSameAs(results.DreamComparisons);
    }

    [Fact]
    public async Task OfflineRunOfOnlyTheComparisonCorpus_AsksNothingOrdinaryAndStillCompares()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var only = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Where(corpus => corpus.Id == ComparisonCorpus).ToList();

        var results = await OfflineRunsFixture.RunAsync(only, test.Token);

        results.Questions.ShouldBeEmpty();
        // Nothing was derived or asked, so the only row is the embedding probe the host makes whatever it ingests.
        results.Usage.ShouldAllBe(row => row.Operation == UsageOperation.Embeddings);
        results.Corpora.ShouldHaveSingleItem().Id.ShouldBe(ComparisonCorpus);
        results.DreamComparisons.ShouldNotBeNull().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OfflineRunOfAFactsOnlyCorpus_StillIngestsItAndMeasuresItsMemory()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var household = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(corpus => corpus.Id == "household-preferences");
        var factsOnly = household with { Questions = [] };
        factsOnly.ComparisonOnly.ShouldBeFalse("no question is not a comparison");

        var results = await OfflineRunsFixture.RunAsync([factsOnly], test.Token);

        results.Questions.ShouldBeEmpty();
        results.Corpora.ShouldHaveSingleItem().Id.ShouldBe(factsOnly.Id);
        // Ingesting the sessions embedded their messages, which a comparison-only run (the probe's calls alone) does not.
        var probe = await OfflineRunsFixture.RunAsync(
            [.. EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Where(corpus => corpus.ComparisonOnly)], test.Token);
        EmbeddingCalls(results).ShouldBeGreaterThan(EmbeddingCalls(probe));
        // The facts are what the worker's batches are measured against.
        results.Metrics.DedupRatioMean.ShouldNotBeNull();
        results.DreamComparisons.ShouldBeNull();
    }

    private static int EmbeddingCalls(EvalResults results) => results.Usage.Where(row => row.Operation == UsageOperation.Embeddings).Sum(row => row.Calls);

    [Fact]
    public async Task ComparisonSectionIsDeterministicAcrossRuns()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var all = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory);

        var again = await OfflineRunsFixture.RunAsync(all, test.Token);

        Json(again.DreamComparisons).ShouldBe(Json(runs.WithComparisonCorpus.DreamComparisons));
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, EvalJson.Options);

    /// <summary>A live run through the command line, approved by parameter only, whose live AI counts being reached and throws.</summary>
    private async Task<(int Exit, string Error, string Output)> RunLiveAsync(string? corpora, string? corporaDirectory = null)
    {
        var output = Path.Combine(_directory, $"out-{Guid.NewGuid():N}");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:Endpoint"] = Endpoint,
            ["AzureOpenAI:ChatDeployment"] = "chat-deployment",
            ["AzureOpenAI:EmbeddingDeployment"] = "embedding-deployment",
        }).Build();
        var error = new StringWriter();
        string[] selection = corpora is null ? [] : ["--corpus", corpora];

        var exit = await Program.RunAsync(
            ["--mode", "live", "--corpora-dir", corporaDirectory ?? CorpusTests.CorporaDirectory, .. selection, "--levels", "low", "--out", output],
            LiveGuard.ApprovalValue, configuration, ReachedLiveAI, new StringWriter(), error, CancellationToken.None);
        return (exit, error.ToString(), output);
    }

    private Action<NachosBuilder> ReachedLiveAI(LiveSettings settings)
    {
        _liveAIReached++;
        throw new InvalidOperationException("The live AI was reached.");
    }
}

/// <summary>Two offline runs shared by the tests that read their results: with every corpus, and without the comparison corpus.</summary>
public sealed class OfflineRunsFixture : IAsyncLifetime
{
    internal EvalResults WithComparisonCorpus { get; private set; } = null!;

    internal EvalResults WithoutComparisonCorpus { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var all = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory);
        WithoutComparisonCorpus = await RunAsync([.. all.Where(corpus => !corpus.ComparisonOnly)], test.Token);
        WithComparisonCorpus = await RunAsync(all, test.Token);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    internal static Task<EvalResults> RunAsync(IReadOnlyList<EvalCorpus> corpora, CancellationToken ct) =>
        EvalRunner.RunAsync(
            new EvalRunSettings(null, corpora, ["low"], null, "test-sha"),
            new ConfigurationBuilder().Build(), FakeAiSmokeRunTests.NoLiveAI, ct);
}
