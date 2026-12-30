using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static Nachos.Evals.MarkdownText;

namespace Nachos.Evals;

internal enum EvalMode
{
    Offline,
    Live,
}

/// <summary>
/// One run's results: written as <c>&lt;run-id&gt;.json</c> and rendered from that same record as the Markdown summary
/// <c>&lt;run-id&gt;.md</c>, so the two always agree.
/// </summary>
/// <param name="RunId">Names the run's files, so it is restricted to <c>[a-zA-Z0-9_-]</c>.</param>
/// <param name="ModelDeployments">
/// The live run's approved deployments by role (<c>chat</c>, <c>embedding</c>); null offline. <c>chat</c> is the default a
/// profile without its own model uses, not every deployment the run called (<see cref="UsageRow.Model"/> shows those).
/// </param>
/// <param name="DreamComparisons">
/// The offline dream comparisons (<see cref="DreamComparison"/>): wiring evidence from scripted models, not quality. Null,
/// and then omitted from the JSON and the Markdown, when the run compared none: every live run, and an offline run of corpora
/// without a dream question, which is also what a results file written before comparisons existed reads as.
/// </param>
internal sealed record EvalResults(
    string RunId,
    EvalMode Mode,
    string GitSha,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    IReadOnlyList<CorpusVersion> Corpora,
    IReadOnlyList<string> Levels,
    IReadOnlyDictionary<string, string>? ModelDeployments,
    EvalMetrics Metrics,
    IReadOnlyList<UsageRow> Usage,
    IReadOnlyList<QuestionResult> Questions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DreamComparison>? DreamComparisons = null)
{
    /// <summary>The prompt ids and versions the run's chat calls carried, from <see cref="Usage"/>.</summary>
    public IReadOnlyList<string> Prompts => [.. Usage.Select(row => row.Prompt).OfType<string>().Distinct().Order(StringComparer.Ordinal)];

    public string ToJson() => JsonSerializer.Serialize(this, EvalJson.Options);

    /// <summary>
    /// Reads a results file, including one recorded before usage rows named their operation or counted incomplete calls:
    /// every row of such a run was a chat row, so a row without <c>operation</c> is read as <see cref="UsageOperation.Chat"/>,
    /// and its recorder wrote a missing token count as 0, so a row without <c>incomplete_calls</c> is read as of unknown
    /// completeness (null). Otherwise strict.
    /// </summary>
    /// <exception cref="InvalidDataException">The JSON is not a results file.</exception>
    public static EvalResults FromJson(string json)
    {
        try
        {
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (node is JsonObject run && run["usage"] is JsonArray rows)
            {
                foreach (var row in rows.OfType<JsonObject>())
                {
                    if (!row.ContainsKey("operation"))
                    {
                        row.Insert(0, "operation", EvalJson.Name(UsageOperation.Chat));
                    }

                    if (!row.ContainsKey("incomplete_calls"))
                    {
                        row.Add("incomplete_calls", null);
                    }
                }
            }

            return JsonSerializer.Deserialize<EvalResults>(node, EvalJson.Options)
                ?? throw new InvalidDataException("The results file is JSON null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The results file does not match the results format: {ex.Message}", ex);
        }
    }

    public string ToMarkdown()
    {
        var md = new MarkdownBuilder();
        md.Line($"# Nachos eval run {Literal(RunId)}").Line();
        md.Header("Field", "Value");
        md.Row("Mode", EvalJson.Name(Mode));
        md.Row("Git SHA", Literal(GitSha));
        md.Row("Started", StartedAt.ToString("O", CultureInfo.InvariantCulture));
        md.Row("Completed", CompletedAt.ToString("O", CultureInfo.InvariantCulture));
        md.Row("Corpora", string.Join(", ", Corpora.Select(corpus => $"{Literal(corpus.Id)} v{Number(corpus.Version)}")));
        md.Row("Levels", string.Join(", ", Levels.Select(Literal)));
        md.Row("Prompts", string.Join(", ", Prompts.Select(Literal)));
        md.Row("Model deployments", ModelDeployments is null
            ? "none (offline)"
            : string.Join(", ", ModelDeployments.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{Literal(pair.Key)}: {Literal(pair.Value)}")));

        md.Line().Line("## Metrics").Line();
        md.Header("Metric", "Value");
        md.Row("Conclusion precision", Metrics.ConclusionPrecision is { Total: > 0 } precision
            ? $"{Number(precision.Supported)} / {Number(precision.Total)} ({Percent(precision.Precision!.Value)})"
            : "not judged");
        md.Row("Conclusions that could not be judged", Number(Metrics.ConclusionPrecision?.Failed ?? 0));
        md.Row("Failed answers", $"{Number(Questions.Count(row => row.Verdict == AnswerVerdict.Failed))} of {Number(Questions.Count)}");
        md.Row("Dedup ratio (mean)", Metrics.DedupRatioMean is { } ratio
            ? ratio.ToString("0.000", CultureInfo.InvariantCulture)
            : "no batches recorded");
        AccuracyTable(md, "Accuracy by level", "Level", Metrics.Accuracy.ByLevel);
        AccuracyTable(md, "Accuracy by kind", "Kind", Metrics.Accuracy.ByKind);

        md.Line().Line("## Tokens and cost").Line();
        md.Header("Operation", "Prompt", "Model", "Calls", "Input tokens", "Output tokens", "Cost");
        foreach (var row in Usage)
        {
            md.Row(EvalJson.Name(row.Operation), row.Prompt is { } prompt ? Literal(prompt) : "none", Literal(row.Model), Number(row.Calls),
                Number(row.InputTokens), Number(row.OutputTokens), RowCost(row));
        }

        md.Row("**Total**", "", "", Number(Usage.Sum(row => row.Calls)), Number(Usage.Sum(row => row.InputTokens)),
            Number(Usage.Sum(row => row.OutputTokens)), TotalCost());

        md.Line().Line("## Questions").Line();
        md.Header("Corpus", "Question", "Kind", "Level", "Verdict", "Conclusions", "Messages", "Tool calls", "Input tokens", "Output tokens");
        foreach (var row in Questions)
        {
            var verdict = row.Failure is { } failure ? $"{EvalJson.Name(row.Verdict)} ({Literal(failure)})" : EvalJson.Name(row.Verdict);
            md.Row(Literal(row.Corpus), Literal(row.Question), EvalJson.Name(row.Kind), Literal(row.Level), verdict,
                Number(row.Evidence.Conclusions), Number(row.Evidence.Messages), Number(row.Evidence.ToolCalls),
                Tokens(row.InputTokens), Tokens(row.OutputTokens));
        }

        if (DreamComparisons is { } comparisons)
        {
            md.Line().Line("## Dream comparisons (offline wiring evidence)").Line();
            md.Line("Scripted models, so these show what the dialectic received and cited before and after a dream, not model "
                + "quality. They are not part of the ordinary metrics above.");
            foreach (var comparison in comparisons)
            {
                md.Line().Line(comparison.ToMarkdown(headingLevel: 3).TrimEnd('\n'));
            }
        }

        return md.ToString();
    }

    /// <summary>The same run with every usage row priced from <paramref name="pricing"/>; tokens are unchanged.</summary>
    public EvalResults Reprice(PricingFile? pricing) => this with { Usage = [.. Usage.Select(row => row.Price(pricing))] };

    /// <summary>
    /// Writes <c>&lt;run-id&gt;.json</c> and <c>&lt;run-id&gt;.md</c> into <paramref name="directory"/>, creating it. Results are
    /// records, so neither file may exist yet.
    /// </summary>
    /// <exception cref="IOException">One of the files already exists; nothing is written.</exception>
    public Task<(string JsonPath, string MarkdownPath)> WriteAsync(string directory, CancellationToken ct) =>
        WriteAsync(directory, RunId, ct);

    /// <summary>
    /// Writes what a run has so far into <c>&lt;run-id&gt;.partial.json</c>, replacing the previous one, so a run that stops
    /// early still leaves the answers it paid for.
    /// </summary>
    public async Task WritePartialAsync(string directory, CancellationToken ct)
    {
        var path = PartialPath(directory);
        Directory.CreateDirectory(directory);
        // Written aside and moved, so a run killed mid-write keeps the previous file whole.
        var next = $"{path}.tmp";
        await File.WriteAllTextAsync(next, ToJson(), ct).ConfigureAwait(false);
        File.Move(next, path, overwrite: true);
    }

    /// <summary>Removes the partial file once the run's results are written.</summary>
    public void DeletePartial(string directory) => File.Delete(PartialPath(directory));

    private string PartialPath(string directory)
    {
        RequireFileSafeRunId();
        return Path.Combine(directory, $"{RunId}.partial.json");
    }

    /// <summary>
    /// The <c>report</c> operation: re-prices the recorded run at <paramref name="resultsPath"/> with the pricing file at
    /// <paramref name="pricingPath"/> and writes <c>&lt;run-id&gt;.priced.json</c> and <c>.priced.md</c> beside it, leaving
    /// the recorded run untouched. A run priced before is re-priced as written: every cost is replaced, and a model the
    /// pricing file does not list is no longer priced.
    /// </summary>
    /// <exception cref="InvalidDataException">The results or the pricing file is invalid.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resultsPath"/> or <paramref name="pricingPath"/> is one of the files the report would write, such as a
    /// <c>&lt;run-id&gt;.priced.json</c> re-priced in place; nothing is written.
    /// </exception>
    /// <exception cref="IOException">
    /// An output already exists, under that name or as another name for it (a link); nothing is written or truncated.
    /// </exception>
    public static async Task<(string JsonPath, string MarkdownPath)> ReportAsync(string resultsPath, string pricingPath, CancellationToken ct)
    {
        var recorded = FromJson(await File.ReadAllTextAsync(resultsPath, ct).ConfigureAwait(false));
        var priced = recorded.Reprice(PricingFile.Load(pricingPath));
        recorded.RequireFileSafeRunId();
        var directory = Path.GetDirectoryName(Path.GetFullPath(resultsPath))!;
        var baseName = $"{recorded.RunId}.priced";
        var outputs = OutputPaths(directory, baseName);
        RequireNotAnOutput(resultsPath, nameof(resultsPath), outputs);
        RequireNotAnOutput(pricingPath, nameof(pricingPath), outputs);
        return await priced.WriteAsync(directory, baseName, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Names the collision plainly before the write would refuse it. Compared ignoring case, as the default file systems of
    /// Windows and macOS do; a link under another name is caught by the write, which never opens an existing file.
    /// </summary>
    private static void RequireNotAnOutput(string inputPath, string parameterName, (string JsonPath, string MarkdownPath) outputs)
    {
        var input = Path.GetFullPath(inputPath);
        if (string.Equals(input, outputs.JsonPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(input, outputs.MarkdownPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Re-pricing would write {Path.GetFileName(outputs.JsonPath)} and {Path.GetFileName(outputs.MarkdownPath)} over "
                + $"'{inputPath}'; copy it to another name and pass that copy.",
                parameterName);
        }
    }

    private static (string JsonPath, string MarkdownPath) OutputPaths(string directory, string baseName) =>
        (Path.GetFullPath(Path.Combine(directory, $"{baseName}.json")), Path.GetFullPath(Path.Combine(directory, $"{baseName}.md")));

    /// <exception cref="InvalidDataException">The run id cannot name a file.</exception>
    private void RequireFileSafeRunId()
    {
        var problems = new List<string>();
        EvalCorpus.RequireName(problems, "run_id", RunId);
        if (problems.Count > 0)
        {
            throw new InvalidDataException(problems[0]);
        }
    }

    private async Task<(string JsonPath, string MarkdownPath)> WriteAsync(string directory, string baseName, CancellationToken ct)
    {
        RequireFileSafeRunId();
        Directory.CreateDirectory(directory);
        var (jsonPath, markdownPath) = OutputPaths(directory, baseName);
        await WriteNewFileAsync(jsonPath, ToJson(), ct).ConfigureAwait(false);
        try
        {
            await WriteNewFileAsync(markdownPath, ToMarkdown(), ct).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(jsonPath);
            throw;
        }

        return (jsonPath, markdownPath);
    }

    /// <summary>
    /// Creates <paramref name="path"/> exclusively, so an existing file, or a link to one such as an input, is never truncated;
    /// a file this method created but could not finish is deleted.
    /// </summary>
    /// <exception cref="IOException">The file already exists.</exception>
    private static async Task WriteNewFileAsync(string path, string text, CancellationToken ct)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        }
        catch (IOException ex) when (File.Exists(path))
        {
            throw new IOException($"'{path}' already exists and results are never overwritten; delete or rename it and run again.", ex);
        }

        try
        {
            await using (stream.ConfigureAwait(false))
            {
                var writer = new StreamWriter(stream);
                await using (writer.ConfigureAwait(false))
                {
                    await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private string TotalCost()
    {
        var priced = Usage.Where(row => row.Cost is not null).ToList();
        if (priced.Count == 0)
        {
            return "not priced";
        }

        var total = Cost(priced.Sum(row => row.Cost));
        return priced.Count == Usage.Count ? total : $"{total} (excludes not-priced rows)";
    }

    private static void AccuracyTable(MarkdownBuilder md, string title, string keyHeader, IReadOnlyList<AccuracyRow> rows)
    {
        md.Line().Line($"### {title}").Line();
        md.Header(keyHeader, "Correct", "Total", "Accuracy", "Failed");
        foreach (var row in rows)
        {
            md.Row(Literal(row.Key), Number(row.Correct), Number(row.Total), row.Accuracy is { } share ? Percent(share) : "none scored",
                Number(row.Failed));
        }
    }

    private static string Cost(decimal? cost) =>
        cost is { } value ? value.ToString("0.########", CultureInfo.InvariantCulture) : "not priced";

    /// <summary>The row's cost, or why it has none when its usage is incomplete or of unknown completeness.</summary>
    private static string RowCost(UsageRow row) => row.IncompleteCalls switch
    {
        null => "not priced (completeness unknown)",
        0 => Cost(row.Cost),
        1 => "not priced: 1 call reported no usage",
        { } calls => $"not priced: {Number(calls)} calls reported no usage",
    };

    private static string Tokens(long? tokens) => tokens is { } value ? Number(value) : "unknown";

    private static string Percent(double share) => (share * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Builds Markdown with <c>\n</c> line endings, so a summary is byte-identical on every platform.</summary>
    private sealed class MarkdownBuilder
    {
        private readonly StringBuilder _text = new();

        public MarkdownBuilder Line(string text = "")
        {
            _text.Append(text).Append('\n');
            return this;
        }

        public void Header(params string[] cells)
        {
            Row(cells);
            Row([.. cells.Select(_ => "---")]);
        }

        public void Row(params string[] cells) => Line($"| {string.Join(" | ", cells)} |");

        public override string ToString() => _text.ToString();
    }
}

internal sealed record CorpusVersion(string Id, int Version);

/// <param name="ConclusionPrecision">Null when no conclusion was judged (every offline run).</param>
/// <param name="DedupRatioMean">Null when the worker committed no batch with observer facts.</param>
internal sealed record EvalMetrics(AccuracyMetrics Accuracy, PrecisionMetric? ConclusionPrecision, double? DedupRatioMean);

internal sealed record AccuracyMetrics(IReadOnlyList<AccuracyRow> ByLevel, IReadOnlyList<AccuracyRow> ByKind);

/// <param name="Key">The level or kind name.</param>
/// <param name="Total">The answers scored, which the failed ones are not among.</param>
/// <param name="Failed">The answers without a verdict (<see cref="AnswerVerdict.Failed"/>).</param>
internal sealed record AccuracyRow(string Key, int Correct, int Total, int Failed = 0)
{
    /// <summary>Null when every answer failed.</summary>
    public double? Accuracy => Total == 0 ? null : (double)Correct / Total;
}

/// <param name="Total">The conclusions judged.</param>
/// <param name="Failed">The conclusions the judge could not be asked about; not in <paramref name="Total"/>.</param>
internal sealed record PrecisionMetric(int Supported, int Total, int Failed = 0)
{
    /// <summary>Null when nothing was judged.</summary>
    public double? Precision => Total == 0 ? null : (double)Supported / Total;
}

/// <param name="Prompt">The prompt the calls carried; null exactly for <see cref="UsageOperation.Embeddings"/>, which have none.</param>
/// <param name="InputTokens">The tokens the calls reported; a call that reported none (see <paramref name="IncompleteCalls"/>) adds nothing.</param>
/// <param name="Cost">Tokens × the pricing file's prices; null when not priced.</param>
/// <param name="IncompleteCalls">
/// How many of the calls left a token count unreported. Their usage is unknown, not 0, so a row with any is never priced.
/// Null when unknown: a row recorded before incomplete calls were counted, whose missing counts were written as 0.
/// </param>
internal sealed record UsageRow(
    UsageOperation Operation, string? Prompt, string Model, int Calls, long InputTokens, long OutputTokens, decimal? Cost,
    int? IncompleteCalls)
{
    /// <summary>
    /// This row priced from <paramref name="pricing"/>: not priced without a file, for a model it does not list, or unless the
    /// row is known to be complete.
    /// </summary>
    public UsageRow Price(PricingFile? pricing) =>
        this with { Cost = IncompleteCalls == 0 ? pricing?.CostOf(Model, InputTokens, OutputTokens) : null };
}

/// <param name="Content">The answer as returned; null when it was <c>content: null</c>.</param>
/// <param name="InputTokens">The question's dialectic calls' input tokens; null when any of them reported none.</param>
/// <param name="OutputTokens">The question's dialectic calls' output tokens; null when any of them reported none.</param>
/// <param name="Failure">Why the verdict is <see cref="AnswerVerdict.Failed"/> (an <see cref="EvalFailure"/> category); else null.</param>
internal sealed record QuestionResult(
    string Corpus,
    string Question,
    QuestionKind Kind,
    string Level,
    AnswerVerdict Verdict,
    string? Content,
    EvidenceCounts Evidence,
    long? InputTokens,
    long? OutputTokens,
    string? Failure = null);

internal sealed record EvidenceCounts(int Conclusions, int Messages, int ToolCalls);
