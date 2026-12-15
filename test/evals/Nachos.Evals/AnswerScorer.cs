using System.Text;
using Nachos.Core.Dialectic;

namespace Nachos.Evals;

/// <summary>The verdict on one answer: offline by normalized containment, live by the judge.</summary>
internal enum AnswerVerdict
{
    Correct,
    Incorrect,
    Abstained,
}

/// <summary>Scores answers and rolls verdicts up into the run's accuracy and precision metrics.</summary>
internal static class AnswerScorer
{
    /// <summary>Lower-cased (invariant culture), with every run of whitespace one space and none at either end.</summary>
    public static string Normalize(string text)
    {
        var normalized = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = normalized.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                normalized.Append(' ');
                pendingSpace = false;
            }

            normalized.Append(char.ToLowerInvariant(c));
        }

        return normalized.ToString();
    }

    /// <summary>
    /// An abstention is correct exactly when the content is null. Any other kind is abstained on a null content, correct
    /// when the normalized content contains the normalized gold answer, and incorrect otherwise.
    /// </summary>
    public static AnswerVerdict Score(QuestionKind kind, string goldAnswer, string? content) => (kind, content) switch
    {
        (QuestionKind.Abstention, null) => AnswerVerdict.Correct,
        (QuestionKind.Abstention, _) => AnswerVerdict.Incorrect,
        (_, null) => AnswerVerdict.Abstained,
        _ => Normalize(content).Contains(Normalize(goldAnswer), StringComparison.Ordinal) ? AnswerVerdict.Correct : AnswerVerdict.Incorrect,
    };

    /// <summary>Accuracy per reasoning level (minimal to max) and per question kind (in declaration order).</summary>
    public static AccuracyMetrics Accuracy(IReadOnlyList<QuestionResult> results) => new(
        Rows(results.GroupBy(result => result.Level).OrderBy(group => ReasoningLevels.Parse(group.Key) ?? (ReasoningLevel)int.MaxValue)
            .ThenBy(group => group.Key, StringComparer.Ordinal)),
        Rows(results.GroupBy(result => EvalJson.Name(result.Kind)).OrderBy(group => group.First().Kind)));

    /// <summary>The share of judged conclusions the judge found supported by the corpus facts.</summary>
    public static PrecisionMetric Precision(IReadOnlyList<ConclusionVerdict> verdicts) =>
        new(verdicts.Count(verdict => verdict.Supported), verdicts.Count);

    private static List<AccuracyRow> Rows(IEnumerable<IGrouping<string, QuestionResult>> groups) =>
        [.. groups.Select(group => new AccuracyRow(group.Key, group.Count(r => r.Verdict == AnswerVerdict.Correct), group.Count()))];
}

/// <summary>The judge's verdict on one derived explicit conclusion, against the corpus facts.</summary>
internal sealed record ConclusionVerdict(string Corpus, string Content, bool Supported);
