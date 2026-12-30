using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>The <c>cross-session-dreaming</c> corpus: a pattern that only shows across sessions, for the dream comparison.</summary>
public sealed class CrossSessionCorpusTests
{
    internal static EvalCorpus Load() =>
        EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(corpus => corpus.Id == "cross-session-dreaming");

    internal static EvalQuestion DreamQuestion(EvalCorpus corpus) =>
        corpus.Questions.Single(question => question.Offline.Dream is not null);

    [Fact]
    public void CorpusLoadsAndHasCrossSessionQuestions()
    {
        var corpus = Load();

        corpus.Sessions.Count.ShouldBeGreaterThanOrEqualTo(2);
        var question = DreamQuestion(corpus);
        question.Kind.ShouldBe(QuestionKind.CrossSession);

        // The dream's two premises come from different sessions, and neither session states the pattern itself.
        var dream = question.Offline.Dream!;
        dream.Premises.Distinct(StringComparer.Ordinal).Count().ShouldBeGreaterThanOrEqualTo(2);
        var sessionsOfPremises = dream.Premises
            .Select(premise => corpus.Sessions.Single(session => session.Messages.Any(message => message.Content == premise)).Id)
            .Distinct(StringComparer.Ordinal);
        sessionsOfPremises.Count().ShouldBeGreaterThanOrEqualTo(2);
        corpus.Sessions.SelectMany(session => session.Messages)
            .ShouldNotContain(message => message.Content.Contains(dream.Pattern, StringComparison.OrdinalIgnoreCase));
        corpus.Sessions.SelectMany(session => session.Messages)
            .ShouldNotContain(message => message.Content.Contains(question.Offline.Expected.AnswerContains!, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PatternClaimsNoFrequencyTheMessagesDoNotSupport()
    {
        // Three separated mornings show that Ravi exercises before work, not how often he does.
        var corpus = Load();
        var question = DreamQuestion(corpus);
        var dream = question.Offline.Dream!;

        foreach (var text in new[] { dream.Pattern, question.Answer })
        {
            foreach (var claim in new[] { "most mornings", "every morning", "each morning", "daily", "usually", "always", "habitually" })
            {
                text.ShouldNotContain(claim, Case.Insensitive);
            }
        }

        dream.Pattern.ShouldContain("exercises early before work");
    }

    [Fact]
    public void CorpusIsSyntheticAndCarriesAuthorship()
    {
        var authorship = Load().Authorship;

        authorship.ShouldContain("Nachos's eval harness", Case.Sensitive);
        authorship.ShouldContain("Synthetic", Case.Insensitive);
        authorship.ShouldContain("no text is taken from any third-party", Case.Insensitive);
    }
}
