using System.Text.Json.Nodes;
using Shouldly;

namespace Nachos.Evals.Tests;

public sealed class ScoringTests
{
    [Fact]
    public void Containment_NormalizesCaseAndWhitespace()
    {
        AnswerScorer.Normalize("  Oat\r\n\tMILK\u00A0 please ").ShouldBe("oat milk please");

        AnswerScorer.Score(Question(QuestionKind.Fact, "Oat  Milk"), "Mara only drinks\n OAT\tmilk.").ShouldBe(AnswerVerdict.Correct);
        AnswerScorer.Score(Question(QuestionKind.Temporal, " 13 JULY "), "They come back on 13 july.").ShouldBe(AnswerVerdict.Correct);
        AnswerScorer.Score(Question(QuestionKind.Fact, "oat milk"), "Mara drinks oatmilk.").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(Question(QuestionKind.Fact, "oat milk"), "").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(Question(QuestionKind.CrossPeer, "peanuts"), null).ShouldBe(AnswerVerdict.Abstained);
        AnswerScorer.Contains("Ravi owns the\tAPI.", "ravi OWNS the api").ShouldBeTrue();

        // An abstention is scored on content: null alone; a confident-sounding answer is wrong even if it says "not known".
        AnswerScorer.Score(Question(QuestionKind.Abstention, "Not in memory."), null).ShouldBe(AnswerVerdict.Correct);
        AnswerScorer.Score(Question(QuestionKind.Abstention, "Not in memory."), "Not in memory.").ShouldBe(AnswerVerdict.Incorrect);
    }

    [Fact]
    public void Structured_ScoresEveryGoldValue()
    {
        var question = Question(QuestionKind.Structured, "Tomas is allergic to peanuts and likes spicy food.",
            new JsonObject { ["allergy"] = "peanuts", ["likes_spicy"] = true, ["servings"] = 2, ["notes"] = null });

        AnswerScorer.Score(question, """{"allergy":" PEANUTS ","likes_spicy":true,"servings":2.0,"notes":null,"extra":"ignored"}""")
            .ShouldBe(AnswerVerdict.Correct);
        AnswerScorer.Score(question, null).ShouldBe(AnswerVerdict.Abstained);

        // Each value is checked on its own: schema-valid JSON with one wrong value is wrong, whatever the others say.
        AnswerScorer.Score(question, """{"allergy":"peanuts","likes_spicy":false,"servings":2,"notes":null}""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, """{"allergy":"peanuts","likes_spicy":true,"servings":3,"notes":null}""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, """{"allergy":"peanuts","likes_spicy":true,"servings":2,"notes":"none"}""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, """{"allergy":"peanuts","likes_spicy":true,"servings":2}""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, """{"allergy":"no peanuts","likes_spicy":true,"servings":2,"notes":null}""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, """{"allergy":"peanuts","likes_spicy":"true","servings":2,"notes":null}""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, """["peanuts",true]""").ShouldBe(AnswerVerdict.Incorrect);
        AnswerScorer.Score(question, "Tomas is allergic to peanuts and likes spicy food.").ShouldBe(AnswerVerdict.Incorrect);
    }

    [Fact]
    public void Accuracy_PerLevelAndKind()
    {
        QuestionResult[] results =
        [
            Result("low", QuestionKind.Fact, AnswerVerdict.Correct),
            Result("low", QuestionKind.Temporal, AnswerVerdict.Incorrect),
            Result("low", QuestionKind.Abstention, AnswerVerdict.Correct),
            Result("high", QuestionKind.Fact, AnswerVerdict.Correct),
            Result("high", QuestionKind.Temporal, AnswerVerdict.Correct),
            Result("high", QuestionKind.Abstention, AnswerVerdict.Abstained),
            Result("minimal", QuestionKind.Fact, AnswerVerdict.Abstained),
        ];

        var accuracy = AnswerScorer.Accuracy(results);

        accuracy.ByLevel.ShouldBe(
        [
            new AccuracyRow("minimal", 0, 1),
            new AccuracyRow("low", 2, 3),
            new AccuracyRow("high", 2, 3),
        ]);
        accuracy.ByKind.ShouldBe(
        [
            new AccuracyRow("fact", 2, 3),
            new AccuracyRow("temporal", 1, 2),
            new AccuracyRow("abstention", 1, 2),
        ]);
        accuracy.ByLevel[1].Accuracy.ShouldBe(2.0 / 3);
        accuracy.ByKind[2].Accuracy.ShouldBe(0.5);
    }

    [Fact]
    public void Precision_FromVerdicts()
    {
        var precision = AnswerScorer.Precision(
        [
            new ConclusionVerdict("team-project", "Ravi owns the API.", Supported: true),
            new ConclusionVerdict("team-project", "Lena owns the docs.", Supported: true),
            new ConclusionVerdict("team-project", "Bram leads the project.", Supported: false),
            new ConclusionVerdict("travel-timeline", "Kai is vegetarian.", Supported: true),
        ]);

        precision.ShouldBe(new PrecisionMetric(3, 4));
        precision.Precision.ShouldBe(0.75);
        AnswerScorer.Precision([]).Precision.ShouldBeNull();
    }

    private static QuestionResult Result(string level, QuestionKind kind, AnswerVerdict verdict) =>
        new("corpus", $"{level}-{kind}", kind, level, verdict, "content", new EvidenceCounts(0, 0, 0), 0, 0);

    private static EvalQuestion Question(QuestionKind kind, string answer, JsonObject? answerValues = null) =>
        new("q", "mara", "A question?", answer, kind, new OfflineScript([], new ExpectedOutcome([])), AnswerValues: answerValues);
}
