using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Llm;
using Nachos.Testing;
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

    [Fact]
    public async Task Judge_GradesAnswersAndConclusionsStrictly()
    {
        var model = new ScriptedChatClient()
            .EnqueueText("""{"verdict":"correct"}""")
            .EnqueueText("""{"verdict":"abstained"}""")
            .EnqueueText("""{"verdict":"abstained"}""")
            .EnqueueText("""{"supported":true}""");
        var judge = new LlmJudge(model);
        var fact = Question(QuestionKind.Fact, "oat milk");

        (await judge.GradeAnswerAsync("ws", fact, "Mara drinks oat milk.", CancellationToken.None)).ShouldBe(AnswerVerdict.Correct);
        (await judge.GradeAnswerAsync("ws", fact, "Memory does not say.", CancellationToken.None)).ShouldBe(AnswerVerdict.Abstained);
        // For an abstention question, declining to answer is the correct answer.
        (await judge.GradeAnswerAsync("ws", Question(QuestionKind.Abstention, "Not in memory."), "I do not know.", CancellationToken.None))
            .ShouldBe(AnswerVerdict.Correct);
        (await judge.IsSupportedAsync("ws", "mara", "tomas", "Tomas is allergic to peanuts.",
            [new EvalFact("mara", "tomas", "Tomas is allergic to peanuts.")], CancellationToken.None)).ShouldBeTrue();

        // Every call is a JSON-schema request carrying the judge prompt, and the graded document names the reference answer.
        model.Requests.ShouldAllBe(request => request.Options!.ResponseFormat is ChatResponseFormatJson);
        model.Requests[0].Options!.AdditionalProperties![AgentCallTags.PromptTag].ShouldBe("eval-judge@1");
        model.Requests[0].Options!.AdditionalProperties![AgentCallTags.AgentTag].ShouldBe(LlmJudge.AgentName);
        model.Requests[0].Messages[^1].Text.ShouldContain(fact.Answer);
    }

    [Theory]
    [InlineData("team-project", "tp-api-storage", "Ravi", "append-only log")]
    [InlineData("travel-timeline", "tt-stay-and-day-trip", "by the harbour", "Lake Ostra")]
    public async Task Judge_GetsTheCompleteReference(string corpusId, string questionId, string firstPart, string secondPart)
    {
        var question = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == corpusId)
            .Questions.Single(q => q.Id == questionId);
        var model = new ScriptedChatClient().EnqueueText("""{"verdict":"correct"}""");

        await new LlmJudge(model).GradeAnswerAsync("ws", question, "an answer", CancellationToken.None);

        // The question asks for two things, and the judge grades against a reference giving both: the corpus answer,
        // never the offline containment string, which checks only part of a scripted answer.
        var document = JsonNode.Parse(model.Requests.ShouldHaveSingleItem().Messages[^1].Text)!.AsObject();
        var gold = document["gold_answer"]!.GetValue<string>();
        gold.ShouldBe(question.Answer);
        AnswerScorer.Contains(gold, firstPart).ShouldBeTrue(gold);
        AnswerScorer.Contains(gold, secondPart).ShouldBeTrue(gold);
        gold.ShouldNotBe(question.Offline.Expected.AnswerContains);
    }

    [Theory]
    [InlineData("household-preferences", "hp-milk", "oat milk", "only")]
    [InlineData("household-preferences", "hp-cooking-oil", "olive oil", "butter")]
    [InlineData("household-preferences", "hp-saturday-chat", "19 degrees", "sleeping")]
    [InlineData("household-preferences", "hp-basil-watering", "Tomas will water", "Saturday")]
    [InlineData("team-project", "tp-api-owner", "Lantern API", "load tests")]
    [InlineData("team-project", "tp-ship-date", "6 June", "30 May")]
    [InlineData("team-project", "tp-feedback-style", "written feedback", "calls")]
    [InlineData("travel-timeline", "tt-departure", "9 July", "08:40")]
    [InlineData("travel-timeline", "tt-return", "13 July", "12 July")]
    [InlineData("travel-timeline", "tt-stay-and-day-trip", "Lake Ostra", "11 July")]
    [InlineData("travel-timeline", "tt-seat", "window seat", "coast")]
    public async Task Judge_GetsAReferenceGivingOnlyWhatWasAsked(string corpusId, string questionId, string asked, string unasked)
    {
        var question = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == corpusId)
            .Questions.Single(q => q.Id == questionId);
        var model = new ScriptedChatClient().EnqueueText("""{"verdict":"correct"}""");

        await new LlmJudge(model).GradeAnswerAsync("ws", question, "an answer", CancellationToken.None);

        // The judge marks an answer giving only part of the reference incorrect, so a reference detail the question did not
        // ask for would fail a correct answer: the reference leaves it out, and the judge is told not to require one anyway.
        var request = model.Requests.ShouldHaveSingleItem();
        var gold = JsonNode.Parse(request.Messages[^1].Text)!["gold_answer"]!.GetValue<string>();
        AnswerScorer.Contains(gold, asked).ShouldBeTrue(gold);
        AnswerScorer.Contains(gold, unasked).ShouldBeFalse(gold);
        request.Messages[0].Text.ShouldContain("did not ask for");
    }

    [Theory]
    [InlineData("""{"verdict":"right"}""")]
    [InlineData("""{"verdict":"correct","why":"it matches"}""")]
    [InlineData("""{"verdict":true}""")]
    [InlineData("""Correct.""")]
    [InlineData("""```json\n{"verdict":"correct"}\n```""")]
    [InlineData("""[{"verdict":"correct"}]""")]
    public async Task Judge_RejectsAnythingButTheVerdictObject(string answer)
    {
        var judge = new LlmJudge(new ScriptedChatClient().EnqueueText(answer));

        var error = await Should.ThrowAsync<InvalidDataException>(() =>
            judge.GradeAnswerAsync("ws", Question(QuestionKind.Fact, "oat milk"), "oat milk", CancellationToken.None));
        error.Message.ShouldContain("judge");
    }

    private static QuestionResult Result(string level, QuestionKind kind, AnswerVerdict verdict) =>
        new("corpus", $"{level}-{kind}", kind, level, verdict, "content", new EvidenceCounts(0, 0, 0), 0, 0);

    /// <summary>A question whose offline containment string is <paramref name="answerContains"/>; its reference answer is unrelated.</summary>
    private static EvalQuestion Question(QuestionKind kind, string? answerContains, JsonObject? answerValues = null) =>
        new("q", "mara", "A question?", "The complete reference answer.", kind,
            new OfflineScript([], new ExpectedOutcome([], answerContains)), AnswerValues: answerValues);
}
