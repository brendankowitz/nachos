using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Core.Dialectic;

namespace Nachos.Evals;

/// <summary>
/// The verdict on one answer: offline by normalized containment (per gold value for a structured answer), live by the judge.
/// </summary>
internal enum AnswerVerdict
{
    Correct,
    Incorrect,
    Abstained,

    /// <summary>No verdict: a model call failed (<see cref="QuestionResult.Failure"/>).</summary>
    Failed,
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
    /// The offline verdict on <paramref name="content"/> as the answer to <paramref name="question"/>. An abstention is
    /// correct exactly when the content is null. Any other kind is abstained on a null content. A structured answer is
    /// correct when it holds every gold value (<see cref="MatchesValues"/>), and any other when it contains the question's
    /// offline containment string, <c>answer_contains</c> (<see cref="Contains"/>). The complete reference answer
    /// (<see cref="EvalQuestion.Answer"/>) is the live judge's.
    /// </summary>
    public static AnswerVerdict Score(EvalQuestion question, string? content) => (question.Kind, content) switch
    {
        (QuestionKind.Abstention, null) => AnswerVerdict.Correct,
        (QuestionKind.Abstention, _) => AnswerVerdict.Incorrect,
        (_, null) => AnswerVerdict.Abstained,
        (QuestionKind.Structured, _) => Verdict(MatchesValues(question.AnswerValues!, content)),
        _ => Verdict(Contains(content, question.Offline.Expected.AnswerContains!)),
    };

    /// <summary>Whether the normalized <paramref name="content"/> contains the normalized <paramref name="expected"/>.</summary>
    public static bool Contains(string content, string expected) =>
        Normalize(content).Contains(Normalize(expected), StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="content"/> is a JSON object whose property for each of <paramref name="expected"/>'s equals
    /// it: a string after <see cref="Normalize"/>, a number by value, an array in order, an object property by property,
    /// and every other value exactly. Properties <paramref name="expected"/> does not name are not checked.
    /// </summary>
    public static bool MatchesValues(JsonObject expected, string content)
    {
        JsonNode? answer;
        try
        {
            answer = JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            return false;
        }

        return answer is JsonObject actual
            && expected.All(pair => actual.TryGetPropertyValue(pair.Key, out var value) && ValueEquals(pair.Value, value));
    }

    private static bool ValueEquals(JsonNode? expected, JsonNode? actual) => (expected, actual) switch
    {
        (JsonObject e, JsonObject a) => e.Count == a.Count
            && e.All(pair => a.TryGetPropertyValue(pair.Key, out var value) && ValueEquals(pair.Value, value)),
        (JsonArray e, JsonArray a) => e.Count == a.Count && e.Zip(a).All(pair => ValueEquals(pair.First, pair.Second)),
        (JsonValue e, JsonValue a) when e.GetValueKind() == JsonValueKind.String && a.GetValueKind() == JsonValueKind.String =>
            Normalize(e.GetValue<string>()) == Normalize(a.GetValue<string>()),
        // Numbers compare by value (2 equals 2.0); null, true and false compare exactly.
        _ => JsonNode.DeepEquals(expected, actual),
    };

    private static AnswerVerdict Verdict(bool correct) => correct ? AnswerVerdict.Correct : AnswerVerdict.Incorrect;

    /// <summary>Accuracy per reasoning level (minimal to max) and per question kind (in declaration order).</summary>
    public static AccuracyMetrics Accuracy(IReadOnlyList<QuestionResult> results) => new(
        Rows(results.GroupBy(result => result.Level).OrderBy(group => ReasoningLevels.Parse(group.Key) ?? (ReasoningLevel)int.MaxValue)
            .ThenBy(group => group.Key, StringComparer.Ordinal)),
        Rows(results.GroupBy(result => EvalJson.Name(result.Kind)).OrderBy(group => group.First().Kind)));

    /// <summary>The share of judged conclusions the judge found supported by the corpus facts.</summary>
    public static PrecisionMetric Precision(IReadOnlyList<ConclusionVerdict> verdicts) =>
        new(verdicts.Count(verdict => verdict.Supported == true), verdicts.Count(verdict => verdict.Supported is not null),
            verdicts.Count(verdict => verdict.Supported is null));

    private static List<AccuracyRow> Rows(IEnumerable<IGrouping<string, QuestionResult>> groups) =>
        [.. groups.Select(group => new AccuracyRow(group.Key, group.Count(r => r.Verdict == AnswerVerdict.Correct),
            group.Count(r => r.Verdict != AnswerVerdict.Failed), group.Count(r => r.Verdict == AnswerVerdict.Failed)))];
}

/// <summary>The judge's verdict on one derived explicit conclusion, against the corpus facts.</summary>
/// <param name="Supported">Null when the judge's call failed.</param>
internal sealed record ConclusionVerdict(string Corpus, string Content, bool? Supported);
