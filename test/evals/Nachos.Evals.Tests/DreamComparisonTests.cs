using Nachos.Testing;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// The offline cross-session scenario: the dialectic prefetch and evidence of a question asked before and after a dream,
/// over the same corpus. Both models are scripts, so these show that dream output is wired into the prefetch and cited in
/// evidence, not what a real model would draw from the corpus.
/// </summary>
public sealed class DreamComparisonTests(DreamComparisonFixture fixture) : IClassFixture<DreamComparisonFixture>
{
    private const string Inductive = "inductive";
    private const string Explicit = "explicit";

    // The dialectic's prefetch size at every level but minimal (DialecticService): ranked and derived rows share it.
    private const int PrefetchCap = 25;

    [Fact]
    public void WithoutDreamArmHasNoDreamConclusions()
    {
        var arm = fixture.Comparison.Without;

        arm.Prefetch.ShouldNotBeEmpty();
        arm.Prefetch.ShouldAllBe(row => row.Level == Explicit);
        arm.Evidence.ShouldAllBe(row => row.Level == Explicit);
    }

    [Fact]
    public void WithDreamArmSurfacesDreamConclusions()
    {
        var pattern = fixture.Dream.Pattern;

        var row = fixture.Comparison.With.Prefetch.Where(view => view.Level == Inductive).ShouldHaveSingleItem();

        // In the prefetch the model actually received, not only stored: the rows beyond the explicit ones are the
        // dialectic's ranked and derived rows, which together stay within the prefetch size (D-27).
        row.Content.ShouldBe(pattern);
        fixture.Comparison.With.Prefetch.Count(view => view.Level != Explicit).ShouldBeInRange(1, PrefetchCap);
    }

    [Fact]
    public void WithDreamArmCitesPremisesInEvidence()
    {
        var comparison = fixture.Comparison;
        string[] premises = [.. fixture.Dream.Premises.Order(StringComparer.Ordinal)];

        var dreamed = comparison.With.Evidence.Where(view => view.Level == Inductive).ShouldHaveSingleItem();

        dreamed.Sources.ShouldBe(premises);
        foreach (var premise in premises)
        {
            comparison.With.Evidence.ShouldContain(view => view.Level == Explicit && view.Content == premise);
            comparison.With.Prefetch.ShouldContain(view => view.Level == Explicit && view.Content == premise);
        }
    }

    [Fact]
    public async Task ComparisonIsDeterministicAcrossRuns()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var again = await DreamComparisonFixture.RunAsync(test.Token);

        again.ToMarkdown().ShouldBe(fixture.Comparison.ToMarkdown());
    }

    [Fact]
    public async Task ComparisonRefusesLiveMode()
    {
        var corpus = CrossSessionCorpusTests.Load();
        var question = CrossSessionCorpusTests.DreamQuestion(corpus);
        var modelsUsed = false;
        var models = new ScriptedModels(
            () =>
            {
                modelsUsed = true;
                return new ScriptedChatClient();
            },
            _ =>
            {
                modelsUsed = true;
                return new ScriptedChatClient();
            });

        await Should.ThrowAsync<InvalidOperationException>(
            () => DreamComparison.RunAsync(EvalMode.Live, corpus, question, models, CancellationToken.None));

        modelsUsed.ShouldBeFalse("a refused comparison built a model");
    }

    [Fact]
    public void BothArmsScoreCorrectWithTheRealScorer()
    {
        var corpus = CrossSessionCorpusTests.Load();
        var question = CrossSessionCorpusTests.DreamQuestion(corpus);
        var comparison = fixture.Comparison;

        // The scripted answer is the same in both arms, so the verdict does not show the dream: the prefetch and evidence do.
        comparison.Without.Verdict.ShouldBe(AnswerVerdict.Correct);
        comparison.With.Verdict.ShouldBe(AnswerVerdict.Correct);
        AnswerScorer.Score(question, question.Offline.Steps[^1].Answer).ShouldBe(AnswerVerdict.Correct);
        comparison.Premises.ShouldBe(fixture.Dream.Premises);
    }

    [Fact]
    public void ReportListsThePremisesAndBothArmsPrefetchAndEvidence()
    {
        var report = fixture.Comparison.ToMarkdown();

        report.ShouldContain("The scripted dream cites these conclusions of the memory as its premises:");
        foreach (var premise in fixture.Dream.Premises)
        {
            report.ShouldContain($"\n- {premise}\n");
        }

        foreach (var heading in new[] { "## Without the dream", "## With the dream" })
        {
            report.ShouldContain(heading);
        }

        report.ShouldContain($"- [inductive] {fixture.Dream.Pattern} (from: ");
        report.Split("Prefetch (").Length.ShouldBe(3, "one Prefetch list per arm");
        report.Split("Evidence (").Length.ShouldBe(3, "one Evidence list per arm");
        report.ShouldNotContain("\r", customMessage: "the report uses \\n on every platform");
    }

    [Fact]
    public void ReportHeadingsNestUnderTheGivenLevel()
    {
        var report = fixture.Comparison.ToMarkdown(headingLevel: 3);

        report.ShouldStartWith("### Dream comparison: ");
        report.ShouldContain("\n#### Without the dream\n");
        report.ShouldContain("\n#### With the dream\n");
    }

    [Fact]
    public void ACitedConclusionTheMemoryDoesNotNameIsRefusedNotPrinted()
    {
        const string leaked = "0198e5a0-7c2b-7f3a-9d41-5b6c7d8e9f01";
        var texts = new Dictionary<string, string> { ["known"] = "Ravi swims at 5 am." };

        DreamComparison.Resolve(["known"], texts).ShouldBe(["Ravi swims at 5 am."]);
        var error = Should.Throw<InvalidOperationException>(() => DreamComparison.Resolve(["known", leaked], texts));

        error.Message.ShouldNotContain(leaked);
    }

    [Fact]
    public void ReportCarriesNoGeneratedIdAndNoTimestamp()
    {
        var report = fixture.Comparison.ToMarkdown();

        System.Text.RegularExpressions.Regex.IsMatch(
            report, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|\\b[0-9a-f]{32}\\b|\\d{8}T\\d{6}Z").ShouldBeFalse();
    }

    [Fact]
    public void ComparisonSurvivesAJsonRoundTrip()
    {
        var comparison = fixture.Comparison;

        var json = System.Text.Json.JsonSerializer.Serialize(comparison, EvalJson.Options);
        var again = System.Text.Json.JsonSerializer.Deserialize<DreamComparison>(json, EvalJson.Options)!;

        again.ToMarkdown().ShouldBe(comparison.ToMarkdown());
        json.ShouldContain("\"verdict\": \"correct\"");
    }

    [Fact]
    public void ReportLabelsResultsAsOfflineWiringEvidence()
    {
        var comparison = fixture.Comparison;

        var report = comparison.ToMarkdown();

        report.ShouldContain("Offline wiring evidence");
        report.ShouldContain("does not measure model quality");
        report.ShouldContain("makes no comparison with M4");
        report.ShouldNotContain("improve", Case.Insensitive);
        report.ShouldContain(comparison.CorpusId);
        report.ShouldContain(comparison.QuestionId);
        report.ShouldContain(fixture.Dream.Pattern);
        foreach (var premise in fixture.Dream.Premises)
        {
            report.ShouldContain(premise);
        }
    }
}

/// <summary>Runs the comparison once for the tests that only read its result.</summary>
public sealed class DreamComparisonFixture : IAsyncLifetime
{
    internal DreamComparison Comparison { get; private set; } = null!;

    internal DreamScript Dream { get; } = CrossSessionCorpusTests.DreamQuestion(CrossSessionCorpusTests.Load()).Offline.Dream!;

    public async Task InitializeAsync()
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Comparison = await RunAsync(test.Token);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    internal static Task<DreamComparison> RunAsync(CancellationToken ct)
    {
        var corpus = CrossSessionCorpusTests.Load();
        var question = CrossSessionCorpusTests.DreamQuestion(corpus);
        return DreamComparison.RunAsync(EvalMode.Offline, corpus, question, ScriptedModels.For(question), ct);
    }
}