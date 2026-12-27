using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dreaming;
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
                return new ReplayChatClient("unused");
            },
            _ =>
            {
                modelsUsed = true;
                return new ReplayChatClient("unused");
            });

        await Should.ThrowAsync<InvalidOperationException>(
            () => DreamComparison.RunAsync(EvalMode.Live, corpus, question, models, CancellationToken.None));

        modelsUsed.ShouldBeFalse("a refused comparison built a model");
    }

    [Fact]
    public async Task DreamThatExhaustsItsScript_AndWaitsInRetryBackoff_IsRejected()
    {
        // The induction phase has no answer left: the handler fails, the queue keeps the dream pending in backoff, and the
        // worker drain (which does not wait for a delayed dream) returns without the dream ever having completed.
        var models = Models(ids => new ReplayChatClient("test-dream").EnqueueText("nothing to deduce"));

        var error = await RejectedAsync(models);

        error.Message.ShouldContain("1 pending");
        error.Message.ShouldContain("0 in progress");
    }

    [Fact]
    public async Task DreamWhoseInductionToolCallIsAnError_IsRejected()
    {
        // One source: the tool answers with an error result and stages nothing, and the dream still ends normally.
        var models = Models(ids => Dream(InductiveItem(Pattern, [ids[0]])));

        var error = await RejectedAsync(models);

        error.Message.ShouldContain("With the dream");
        error.Message.ShouldContain("inductive");
    }

    [Fact]
    public async Task DreamThatWritesNoInductiveConclusion_IsRejected()
    {
        var models = Models(ids => new ReplayChatClient("test-dream").EnqueueText("nothing to deduce").EnqueueText("nothing to induce"));

        var error = await RejectedAsync(models);

        error.Message.ShouldContain("With the dream");
        error.Message.ShouldContain("inductive");
    }

    [Fact]
    public async Task DreamThatWritesADifferentPattern_IsRejected()
    {
        var models = Models(ids => Dream(InductiveItem("Ravi does something else entirely.", ids)));

        var error = await RejectedAsync(models);

        error.Message.ShouldContain("With the dream");
        error.Message.ShouldContain(Pattern);
    }

    [Fact]
    public async Task DreamThatWritesTwoInductiveConclusions_IsRejected()
    {
        var models = Models(ids => Dream(InductiveItem(Pattern, ids), InductiveItem("Ravi also does a second thing.", ids)));

        var error = await RejectedAsync(models);

        error.Message.ShouldContain("With the dream");
        error.Message.ShouldContain("inductive");
    }

    [Fact]
    public async Task DreamModelWithAnUnusedAnswer_IsRejectedNamingTheDream()
    {
        var good = GoodModels();
        var models = new ScriptedModels(good.Dialectic, ids =>
        {
            var dream = good.Dream(ids);
            dream.GetService<ReplayChatClient>()!.EnqueueText("never asked for");
            return dream;
        });

        var error = await RejectedAsync(models);

        error.Message.ShouldContain("dream model");
        error.Message.ShouldContain("1 unused");
    }

    [Theory]
    [InlineData(1, "Without the dream")]
    [InlineData(2, "With the dream")]
    public async Task DialecticModelWithAnUnusedAnswer_IsRejectedNamingItsArm(int arm, string phase)
    {
        var good = GoodModels();
        var asked = 0;
        var models = new ScriptedModels(
            () =>
            {
                var dialectic = good.Dialectic();
                if (++asked == arm)
                {
                    dialectic.GetService<ReplayChatClient>()!.EnqueueText("never asked for");
                }

                return dialectic;
            },
            good.Dream);

        var error = await RejectedAsync(models);

        error.Message.ShouldContain(phase);
        error.Message.ShouldContain("1 unused");
    }

    private static string Pattern => CrossSessionCorpusTests.DreamQuestion(CrossSessionCorpusTests.Load()).Offline.Dream!.Pattern;

    private static ScriptedModels GoodModels() => ScriptedModels.For(CrossSessionCorpusTests.DreamQuestion(CrossSessionCorpusTests.Load()));

    /// <summary>The real dialectic script, with the given dream model.</summary>
    private static ScriptedModels Models(Func<IReadOnlyList<string>, ReplayChatClient> dream) => new(GoodModels().Dialectic, dream);

    private static ReplayChatClient Dream(params JsonObject[] inductive) =>
        new ReplayChatClient("test-dream")
            .EnqueueText("nothing to deduce")
            .EnqueueToolCalls([(DreamToolNames.CreateInductiveConclusions, new JsonObject { ["items"] = new JsonArray([.. inductive]) })])
            .EnqueueText("recorded");

    private static JsonObject InductiveItem(string content, IReadOnlyList<string> sourceIds) => new()
    {
        ["content"] = content,
        ["source_ids"] = new JsonArray([.. sourceIds.Select(id => JsonValue.Create(id))]),
        ["pattern_type"] = "behavior",
        ["confidence"] = "high",
    };

    private static async Task<InvalidOperationException> RejectedAsync(ScriptedModels models)
    {
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var corpus = CrossSessionCorpusTests.Load();
        var question = CrossSessionCorpusTests.DreamQuestion(corpus);
        return await Should.ThrowAsync<InvalidOperationException>(
            () => DreamComparison.RunAsync(EvalMode.Offline, corpus, question, models, test.Token));
    }

    [Fact]
    public void InductivePrefetchRowMustCiteExactlyThePremises()
    {
        string[] premises = ["first premise", "second premise"];
        ConclusionView Row(params string[] sources) => new(Inductive, "pattern", sources);

        // Order is not significant: the report sorts the sources.
        DreamComparison.RequireInductiveRow([Row("second premise", "first premise")], "pattern", premises);
        Should.Throw<InvalidOperationException>(() => DreamComparison.RequireInductiveRow([Row("first premise")], "pattern", premises))
            .Message.ShouldContain("not the dream's premises");
        Should.Throw<InvalidOperationException>(
            () => DreamComparison.RequireInductiveRow([Row("first premise", "second premise", "third premise")], "pattern", premises));
        Should.Throw<InvalidOperationException>(
            () => DreamComparison.RequireInductiveRow([Row("first premise", "other premise")], "pattern", premises));
    }

    [Fact]
    public async Task ReplayClientReportsAnUnusedAnswerNamingItsPhase()
    {
        var client = new ReplayChatClient("model").EnqueueText("one").EnqueueText("two");

        Should.Throw<InvalidOperationException>(() => client.RequireConsumed("Phase A")).Message.ShouldContain("Phase A: 2 unused");
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")]);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")]);
        client.RequireConsumed("Phase A");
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

        report.ShouldContain($"- &#91;inductive&#93; {fixture.Dream.Pattern} (from: ");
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