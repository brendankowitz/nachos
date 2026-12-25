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
        var dream = question.Offline.Dream!;
        var models = new ScriptedModels(
            Dialectic: () => DialecticScript(question.Offline),
            Dream: premiseIds => DreamModel(dream, premiseIds));
        return DreamComparison.RunAsync(EvalMode.Offline, corpus, question, models, ct);
    }

    private static ScriptedChatClient DialecticScript(OfflineScript offline)
    {
        var client = new ScriptedChatClient("eval-scripted-model");
        foreach (var step in offline.Steps)
        {
            if (step.Calls is { } calls)
            {
                var call = calls.ShouldHaveSingleItem("a scripted round of several calls cannot be queued here");
                client.EnqueueToolCall(call.Tool, call.Arguments.DeepClone().AsObject());
            }
            else
            {
                client.EnqueueText(step.Answer!);
            }
        }

        return client;
    }

    /// <summary>The omni dream: deduction finds nothing, induction records the pattern from the premises.</summary>
    private static ScriptedChatClient DreamModel(DreamScript dream, IReadOnlyList<string> premiseIds) =>
        new ScriptedChatClient("eval-scripted-dream-model")
            .EnqueueText("nothing to deduce")
            .EnqueueToolCall(DreamToolNames.CreateInductiveConclusions, new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject
                {
                    ["content"] = dream.Pattern,
                    ["source_ids"] = new JsonArray([.. premiseIds.Select(id => JsonValue.Create(id))]),
                    ["pattern_type"] = "behavior",
                    ["confidence"] = "high",
                }),
            })
            .EnqueueText("recorded one pattern");
}
