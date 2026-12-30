using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;

namespace Nachos.Evals.Tests;

public sealed class ResultsFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nachos-evals-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task ResultsFile_HasRequiredFields()
    {
        var (jsonPath, markdownPath) = await Sample(EvalMode.Live).WriteAsync(_directory, CancellationToken.None);

        Path.GetFileName(jsonPath).ShouldBe("run-0001.json");
        Path.GetFileName(markdownPath).ShouldBe("run-0001.md");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        json["run_id"]!.GetValue<string>().ShouldBe("run-0001");
        json["mode"]!.GetValue<string>().ShouldBe("live");
        json["git_sha"]!.GetValue<string>().ShouldBe("0123456789abcdef");
        json["started_at"]!.GetValue<DateTimeOffset>().ShouldBe(Started);
        json["completed_at"]!.GetValue<DateTimeOffset>().ShouldBe(Started.AddMinutes(3));
        json["corpora"]!.ToJsonString().ShouldBe("""[{"id":"household-preferences","version":1},{"id":"team-project","version":2}]""");
        json["levels"]!.ToJsonString().ShouldBe("""["low","high"]""");
        json["prompts"]!.ToJsonString().ShouldBe("""["deriver@1","dialectic-synthesis@1","dialectic@1"]""");
        json["model_deployments"]!.ToJsonString().ShouldBe("""{"chat":"chat-deployment","embedding":"embedding-deployment"}""");

        var metrics = json["metrics"]!.AsObject();
        var byLevel = metrics["accuracy"]!["by_level"]!.AsArray();
        byLevel.Select(row => row!["key"]!.GetValue<string>()).ShouldBe(["low", "high"]);
        byLevel[0]!.ToJsonString().ShouldBe("""{"key":"low","correct":2,"total":3,"failed":0,"accuracy":0.6666666666666666}""");
        metrics["accuracy"]!["by_kind"]!.AsArray().Select(row => row!["key"]!.GetValue<string>())
            .ShouldBe(["fact", "cross-session", "abstention"]);
        metrics["conclusion_precision"]!.ToJsonString().ShouldBe("""{"supported":3,"total":4,"failed":0,"precision":0.75}""");
        metrics["dedup_ratio_mean"]!.GetValue<double>().ShouldBe(0.25);

        var usage = json["usage"]!.AsArray();
        usage.Count.ShouldBe(4);
        usage[0]!.ToJsonString().ShouldBe(
            """{"operation":"chat","prompt":"deriver@1","model":"unknown model","calls":2,"input_tokens":100,"output_tokens":10,"cost":null,"incomplete_calls":0}""");
        // Embeddings carry no prompt: their own row, never counted under a prompt.
        usage[3]!.ToJsonString().ShouldBe(
            """{"operation":"embeddings","prompt":null,"model":"embed-test-model","calls":4,"input_tokens":2000,"output_tokens":0,"cost":null,"incomplete_calls":0}""");

        var question = json["questions"]!.AsArray()[0]!.AsObject();
        question.Select(p => p.Key).ShouldBe(
            ["corpus", "question", "kind", "level", "verdict", "content", "evidence", "input_tokens", "output_tokens", "failure"]);
        question["kind"]!.GetValue<string>().ShouldBe("fact");
        question["verdict"]!.GetValue<string>().ShouldBe("correct");
        question["evidence"]!.ToJsonString().ShouldBe("""{"conclusions":2,"messages":1,"tool_calls":1}""");
        json["questions"]!.AsArray().Single(q => q!["question"]!.GetValue<string>() == "hp-never-met")!["content"].ShouldBeNull();

        var offline = JsonNode.Parse(Sample(EvalMode.Offline).ToJson())!.AsObject();
        offline["mode"]!.GetValue<string>().ShouldBe("offline");
        offline.ContainsKey("model_deployments").ShouldBeTrue();
        offline["model_deployments"].ShouldBeNull();
    }

    [Fact]
    public async Task Summary_MatchesJson()
    {
        var results = Sample(EvalMode.Live);
        var (jsonPath, markdownPath) = await results.WriteAsync(_directory, CancellationToken.None);
        var json = await File.ReadAllTextAsync(jsonPath);
        var markdown = await File.ReadAllTextAsync(markdownPath);

        // The summary is a rendering of the recorded JSON, nothing more.
        var recorded = EvalResults.FromJson(json);
        recorded.ToJson().ShouldBe(json);
        recorded.ToMarkdown().ShouldBe(markdown);

        markdown.ShouldContain("run-0001");
        markdown.ShouldContain("0123456789abcdef");
        markdown.ShouldContain("household-preferences v1, team-project v2");
        markdown.ShouldContain("deriver@1, dialectic-synthesis@1, dialectic@1");
        markdown.ShouldContain("chat: chat-deployment, embedding: embedding-deployment");
        markdown.ShouldContain("| low | 2 | 3 | 66.7% |");
        markdown.ShouldContain("| cross-session | 0 | 1 | 0.0% |");
        markdown.ShouldContain("3 / 4 (75.0%)");
        markdown.ShouldContain("0.250");
        markdown.ShouldContain("| chat | dialectic@1 | gpt-test-model | 6 | 6,000 | 300 | not priced |");
        markdown.ShouldContain("| chat | deriver@1 | unknown model | 2 | 100 | 10 | not priced |");
        markdown.ShouldContain("| embeddings | none | embed-test-model | 4 | 2,000 | 0 | not priced |");
        foreach (var row in recorded.Questions)
        {
            markdown.ShouldContain(string.Create(CultureInfo.InvariantCulture,
                $"| {row.Corpus} | {row.Question} | {Kind(row.Kind)} | {row.Level} | {row.Verdict.ToString().ToLowerInvariant()} | {row.Evidence.Conclusions} | {row.Evidence.Messages} | {row.Evidence.ToolCalls} | {row.InputTokens:N0} | {row.OutputTokens:N0} |"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsRenderRunTextAsLiteralMarkdown(bool fromSavedResults)
    {
        const string text = "[Example](https://example.test) ![Diagram](diagram.png) *notes* `code` | <b>text</b> &amp;\r\nNext line";
        const string literal = "&#91;Example&#93;(https&#58;//example&#46;test) !&#91;Diagram&#93;(diagram&#46;png) "
            + "&#42;notes&#42; &#96;code&#96; &#124; &#60;b&#62;text&#60;/b&#62; &#38;amp;&#13;&#10;Next line";

        var sample = Sample(EvalMode.Offline);
        var row = new ConclusionView(text, text, [text]);
        var arm = new DreamArm(text, [row, new ConclusionView("x", "ordinary label", [])], [row], AnswerVerdict.Correct);
        var results = sample with
        {
            Questions = [sample.Questions[0] with { Question = text, Content = "Answer only in JSON: " + text }],
            Usage = [sample.Usage[0] with { Model = text }],
            DreamComparisons = [new DreamComparison(text, text, [text], arm, arm)],
        };
        var expectedJson = Encoding.UTF8.GetBytes(results.ToJson());
        (string JsonPath, string MarkdownPath) output;
        if (fromSavedResults)
        {
            var saved = Path.Combine(_directory, "saved.json");
            var pricing = Path.Combine(_directory, "pricing.json");
            await File.WriteAllBytesAsync(saved, expectedJson);
            await File.WriteAllTextAsync(pricing, "{}");
            output = await EvalResults.ReportAsync(saved, pricing, CancellationToken.None);
            (await File.ReadAllBytesAsync(saved)).ShouldBe(expectedJson);
        }
        else
        {
            output = await results.WriteAsync(_directory, CancellationToken.None);
        }

        (await File.ReadAllBytesAsync(output.JsonPath)).ShouldBe(expectedJson);
        var markdown = await File.ReadAllTextAsync(output.MarkdownPath);
        markdown.ShouldContain($"### Dream comparison: {literal} / {literal}\n");
        markdown.ShouldContain($"#### {literal}\n");
        markdown.ShouldContain($"\n- {literal}\n");
        markdown.ShouldContain($"- &#91;{literal}&#93; {literal} (from: {literal})\n");
        markdown.ShouldContain("- &#91;x&#93; ordinary label\n");
        markdown.ShouldContain($"| chat | deriver@1 | {literal} |");
        markdown.ShouldContain($"| household-preferences | {literal} | fact |");
        markdown.ShouldNotContain("\nNext line");
        markdown.ShouldNotContain("Answer only in JSON");
        WebUtility.HtmlDecode(literal).ShouldBe(text);
    }

    [Fact]
    public async Task Report_RepricesRecordedRun()
    {
        var (jsonPath, markdownPath) = await Sample(EvalMode.Live).WriteAsync(_directory, CancellationToken.None);
        var recordedJson = await File.ReadAllTextAsync(jsonPath);
        var recordedMarkdown = await File.ReadAllTextAsync(markdownPath);
        var pricingPath = Path.Combine(_directory, "pricing.json");
        await File.WriteAllTextAsync(pricingPath, """
            {
              "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 },
              "embed-test-model": { "input_per_million": 0.02, "output_per_million": 0 },
              "unknown model": { "input_per_million": 1, "output_per_million": 1 }
            }
            """);

        var (pricedJsonPath, pricedMarkdownPath) = await EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None);

        Path.GetFileName(pricedJsonPath).ShouldBe("run-0001.priced.json");
        Path.GetFileName(pricedMarkdownPath).ShouldBe("run-0001.priced.md");
        (await File.ReadAllTextAsync(jsonPath)).ShouldBe(recordedJson);
        (await File.ReadAllTextAsync(markdownPath)).ShouldBe(recordedMarkdown);

        var recorded = EvalResults.FromJson(recordedJson);
        var priced = EvalResults.FromJson(await File.ReadAllTextAsync(pricedJsonPath));
        priced.Usage.Select(row => row.Cost).ShouldBe([null, 0.0029m, 0.018m, 0.00004m]);
        priced.Usage.Select(row => (row.Operation, row.Prompt, row.Model, row.Calls, row.InputTokens, row.OutputTokens))
            .ShouldBe(recorded.Usage.Select(row => (row.Operation, row.Prompt, row.Model, row.Calls, row.InputTokens, row.OutputTokens)));
        priced.Questions.Count.ShouldBe(recorded.Questions.Count);
        priced.RunId.ShouldBe(recorded.RunId);

        var pricedMarkdown = await File.ReadAllTextAsync(pricedMarkdownPath);
        pricedMarkdown.ShouldBe(priced.ToMarkdown());
        pricedMarkdown.ShouldContain("| chat | dialectic@1 | gpt-test-model | 6 | 6,000 | 300 | 0.018 |");
        pricedMarkdown.ShouldContain("| chat | deriver@1 | unknown model | 2 | 100 | 10 | not priced |");
        pricedMarkdown.ShouldContain("| embeddings | none | embed-test-model | 4 | 2,000 | 0 | 0.00004 |");
    }

    [Fact]
    public async Task Report_RejectsOverwritingItsInput()
    {
        var (jsonPath, _) = await Sample(EvalMode.Live).WriteAsync(_directory, CancellationToken.None);
        var pricingPath = await WritePricing("""{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""");
        var (pricedJsonPath, pricedMarkdownPath) = await EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None);
        var pricedJson = await File.ReadAllTextAsync(pricedJsonPath);
        var pricedMarkdown = await File.ReadAllTextAsync(pricedMarkdownPath);

        // Re-pricing <run-id>.priced.json in place would write <run-id>.priced.json over it.
        var error = await Should.ThrowAsync<ArgumentException>(() => EvalResults.ReportAsync(pricedJsonPath, pricingPath, CancellationToken.None));
        error.Message.ShouldContain("run-0001.priced.json");
        (await File.ReadAllTextAsync(pricedJsonPath)).ShouldBe(pricedJson);
        (await File.ReadAllTextAsync(pricedMarkdownPath)).ShouldBe(pricedMarkdown);

        // So would a results file kept under the summary's name, and on Windows a path differing only in case.
        var misnamed = Path.Combine(_directory, "run-0001.priced.md");
        await File.WriteAllTextAsync(misnamed, pricedJson);
        await Should.ThrowAsync<ArgumentException>(() => EvalResults.ReportAsync(misnamed, pricingPath, CancellationToken.None));
        (await File.ReadAllTextAsync(misnamed)).ShouldBe(pricedJson);
        if (OperatingSystem.IsWindows())
        {
            await Should.ThrowAsync<ArgumentException>(() => EvalResults.ReportAsync(pricedJsonPath.ToUpperInvariant(), pricingPath, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Report_NeverOverwritesAnExistingOutput()
    {
        var (jsonPath, _) = await Sample(EvalMode.Live).WriteAsync(_directory, CancellationToken.None);
        var pricingPath = await WritePricing("""{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""");
        var existingMarkdown = Path.Combine(_directory, "run-0001.priced.md");
        await File.WriteAllTextAsync(existingMarkdown, "kept");

        var error = await Should.ThrowAsync<IOException>(() => EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None));

        error.Message.ShouldContain("run-0001.priced.md");
        error.Message.ShouldContain("already exists");
        (await File.ReadAllTextAsync(existingMarkdown)).ShouldBe("kept");
        // Nothing is half-written: the JSON the report created before finding the summary taken is removed.
        File.Exists(Path.Combine(_directory, "run-0001.priced.json")).ShouldBeFalse();

        File.Delete(existingMarkdown);
        var existingJson = Path.Combine(_directory, "run-0001.priced.json");
        await File.WriteAllTextAsync(existingJson, "kept");
        (await Should.ThrowAsync<IOException>(() => EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None)))
            .Message.ShouldContain("run-0001.priced.json");
        (await File.ReadAllTextAsync(existingJson)).ShouldBe("kept");
        File.Exists(existingMarkdown).ShouldBeFalse();
    }

    [Fact]
    public async Task Report_RejectsAPricingFileNamedLikeAnOutput()
    {
        var (jsonPath, _) = await Sample(EvalMode.Live).WriteAsync(_directory, CancellationToken.None);
        var pricingPath = Path.Combine(_directory, "run-0001.priced.json");
        const string pricing = """{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""";
        await File.WriteAllTextAsync(pricingPath, pricing);

        var error = await Should.ThrowAsync<ArgumentException>(() => EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None));

        error.ParamName.ShouldBe("pricingPath");
        (await File.ReadAllTextAsync(pricingPath)).ShouldBe(pricing);
        File.Exists(Path.Combine(_directory, "run-0001.priced.md")).ShouldBeFalse();
    }

    [Fact]
    public async Task Report_DoesNotTruncateAResultsFileAliasedToAnOutput()
    {
        var (jsonPath, _) = await Sample(EvalMode.Live).WriteAsync(_directory, CancellationToken.None);
        var recorded = await File.ReadAllTextAsync(jsonPath);
        var pricingPath = await WritePricing("""{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""");
        // A second name for the same file, which no path comparison can see.
        HardLink.Create(Path.Combine(_directory, "run-0001.priced.json"), jsonPath);

        await Should.ThrowAsync<IOException>(() => EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None));

        (await File.ReadAllTextAsync(jsonPath)).ShouldBe(recorded);
    }

    [Fact]
    public async Task Report_RepricesAPricedRun()
    {
        var recorded = Sample(EvalMode.Live);
        recorded = recorded with { Usage = [recorded.Usage[0] with { Model = "gpt-mini-model" }, .. recorded.Usage.Skip(1)] };
        var (jsonPath, _) = await recorded.WriteAsync(_directory, CancellationToken.None);
        var oldPricing = await WritePricing("""
            {
              "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 },
              "gpt-mini-model": { "input_per_million": 1, "output_per_million": 1 }
            }
            """);
        var (firstPricedPath, firstPricedMarkdownPath) = await EvalResults.ReportAsync(jsonPath, oldPricing, CancellationToken.None);
        var stalePath = Path.Combine(_directory, "run-0001.stale-prices.json");
        File.Move(firstPricedPath, stalePath);
        File.Delete(firstPricedMarkdownPath);
        var stale = await File.ReadAllTextAsync(stalePath);
        EvalResults.FromJson(stale).Usage.Select(row => row.Cost).ShouldBe([0.00011m, 0.0029m, 0.018m, null]);
        var newPricing = await WritePricing("""{ "gpt-test-model": { "input_per_million": 5, "output_per_million": 20 } }""");

        var (pricedPath, pricedMarkdownPath) = await EvalResults.ReportAsync(stalePath, newPricing, CancellationToken.None);

        Path.GetFileName(pricedPath).ShouldBe("run-0001.priced.json");
        (await File.ReadAllTextAsync(stalePath)).ShouldBe(stale);
        var priced = EvalResults.FromJson(await File.ReadAllTextAsync(pricedPath));
        // Stale prices are replaced, and a model the new file does not list is no longer priced.
        priced.Usage.Select(row => row.Cost).ShouldBe([null, 0.0058m, 0.036m, null]);
        var markdown = await File.ReadAllTextAsync(pricedMarkdownPath);
        markdown.ShouldContain("| chat | deriver@1 | gpt-mini-model | 2 | 100 | 10 | not priced |");
        markdown.ShouldContain("| 0.0418 (excludes not-priced rows) |");
    }

    [Fact]
    public async Task Report_ReadsARunRecordedBeforeUsageHadOperations()
    {
        // A run recorded before embeddings had rows of their own: every usage row was a chat row and named no operation (nor
        // any incomplete calls, which were not yet counted, so its completeness is unknown and it is not priced).
        var current = Sample(EvalMode.Live);
        var legacy = JsonNode.Parse((current with { Usage = [.. current.Usage.Where(row => row.Operation == UsageOperation.Chat)] }).ToJson())!;
        foreach (var row in legacy["usage"]!.AsArray())
        {
            row!.AsObject().Remove("operation").ShouldBeTrue();
            row.AsObject().Remove("incomplete_calls").ShouldBeTrue();
        }

        var jsonPath = Path.Combine(_directory, "run-0001.json");
        await File.WriteAllTextAsync(jsonPath, legacy.ToJsonString());
        var pricingPath = await WritePricing("""{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""");

        var (pricedPath, pricedMarkdownPath) = await EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None);

        var priced = EvalResults.FromJson(await File.ReadAllTextAsync(pricedPath));
        priced.Usage.Select(row => (row.Operation, row.Prompt, row.IncompleteCalls, row.Cost)).ShouldBe(
        [
            (UsageOperation.Chat, "deriver@1", (int?)null, (decimal?)null),
            (UsageOperation.Chat, "dialectic-synthesis@1", null, null),
            (UsageOperation.Chat, "dialectic@1", null, null),
        ]);
        JsonNode.Parse(await File.ReadAllTextAsync(pricedPath))!["usage"]!.AsArray()
            .ShouldAllBe(row => row!["operation"]!.GetValue<string>() == "chat");
        var markdown = await File.ReadAllTextAsync(pricedMarkdownPath);
        markdown.ShouldContain("| chat | dialectic@1 | gpt-test-model | 6 | 6,000 | 300 | not priced (completeness unknown) |");
        markdown.ShouldContain("| **Total** |  |  | 9 | 7,100 | 350 | not priced |");
    }

    [Fact]
    public async Task Report_NeverPricesARowRecordedBeforeIncompleteCallsWereCounted()
    {
        // Before incomplete calls were counted, the recorder wrote a missing token count as 0, so a row's totals can be nonzero
        // while one of its calls reported nothing: this row looks complete, but nothing in the file says whether every call
        // reported its usage. Its completeness is unknown, so it stays unpriced even though the pricing file lists its model,
        // and it stays unknown once re-priced.
        var recorded = """
            {
              "run_id": "run-0002", "mode": "live", "git_sha": "0123456789abcdef",
              "started_at": "2026-12-15T01:00:00+00:00", "completed_at": "2026-12-15T01:03:00+00:00",
              "corpora": [{ "id": "household-preferences", "version": 1 }], "levels": ["low"],
              "model_deployments": { "chat": "chat-deployment", "embedding": "embedding-deployment" },
              "metrics": { "accuracy": { "by_level": [], "by_kind": [] }, "conclusion_precision": null, "dedup_ratio_mean": null },
              "usage": [
                { "operation": "chat", "prompt": "dialectic@1", "model": "gpt-test-model", "calls": 3, "input_tokens": 3000,
                  "output_tokens": 150, "cost": null }
              ],
              "questions": []
            }
            """;
        var jsonPath = Path.Combine(_directory, "run-0002.json");
        await File.WriteAllTextAsync(jsonPath, recorded);
        var pricingPath = await WritePricing("""{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""");

        var (pricedPath, pricedMarkdownPath) = await EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None);

        var pricedJson = await File.ReadAllTextAsync(pricedPath);
        JsonNode.Parse(pricedJson)!["usage"]![0]!.ToJsonString().ShouldBe(
            """{"operation":"chat","prompt":"dialectic@1","model":"gpt-test-model","calls":3,"input_tokens":3000,"output_tokens":150,"cost":null,"incomplete_calls":null}""");
        EvalResults.FromJson(pricedJson).Reprice(PricingFile.Load(pricingPath)).Usage.Single().Cost.ShouldBeNull();
        var markdown = await File.ReadAllTextAsync(pricedMarkdownPath);
        markdown.ShouldContain("| chat | dialectic@1 | gpt-test-model | 3 | 3,000 | 150 | not priced (completeness unknown) |");
        markdown.ShouldContain("| **Total** |  |  | 3 | 3,000 | 150 | not priced |");
    }

    [Fact]
    public async Task Report_NeverPricesAnIncompleteRow()
    {
        // One of the loop's calls reported no output tokens: its row keeps the tokens that were reported, says so, and is not
        // priced, even though the pricing file lists its model; so is the question whose calls it was.
        var sample = Sample(EvalMode.Live);
        var recorded = sample with
        {
            Usage = [.. sample.Usage.Select(row => row.Prompt == "dialectic@1" ? row with { IncompleteCalls = 1 } : row)],
            Questions = [sample.Questions[0] with { OutputTokens = null }, .. sample.Questions.Skip(1)],
        };
        var (jsonPath, _) = await recorded.WriteAsync(_directory, CancellationToken.None);
        var pricingPath = await WritePricing("""{ "gpt-test-model": { "input_per_million": 2.5, "output_per_million": 10 } }""");

        var (pricedPath, pricedMarkdownPath) = await EvalResults.ReportAsync(jsonPath, pricingPath, CancellationToken.None);

        var json = JsonNode.Parse(await File.ReadAllTextAsync(pricedPath))!;
        json["usage"]![2]!.ToJsonString().ShouldBe(
            """{"operation":"chat","prompt":"dialectic@1","model":"gpt-test-model","calls":6,"input_tokens":6000,"output_tokens":300,"cost":null,"incomplete_calls":1}""");
        json["usage"]![1]!["cost"]!.GetValue<decimal>().ShouldBe(0.0029m);
        json["questions"]![0]!["output_tokens"].ShouldBeNull();
        var markdown = await File.ReadAllTextAsync(pricedMarkdownPath);
        markdown.ShouldContain("| chat | dialectic@1 | gpt-test-model | 6 | 6,000 | 300 | not priced: 1 call reported no usage |");
        markdown.ShouldContain("| 0.0029 (excludes not-priced rows) |");
        markdown.ShouldContain("| hp-milk | fact | low | correct | 2 | 1 | 1 | 1,200 | unknown |");
    }

    [Fact]
    public void ResultsFile_IsReadStrictlyApartFromLegacyUsageFields()
    {
        var json = Sample(EvalMode.Live).ToJson();
        var unknown = JsonNode.Parse(json)!;
        unknown["usage"]![0]!["operation"] = "completion";
        var duplicated = json.Replace("\"git_sha\":", "\"git_sha\": \"twice\",\n  \"git_sha\":", StringComparison.Ordinal);

        EvalResults.FromJson(json).ToJson().ShouldBe(json);
        Should.Throw<InvalidDataException>(() => EvalResults.FromJson(unknown.ToJsonString()));
        Should.Throw<InvalidDataException>(() => EvalResults.FromJson(duplicated));
        Should.Throw<InvalidDataException>(() => EvalResults.FromJson("null"));
    }

    private async Task<string> WritePricing(string json)
    {
        var path = Path.Combine(_directory, $"pricing-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, json);
        return path;
    }

    private static readonly DateTimeOffset Started = new(2026, 12, 15, 1, 0, 0, TimeSpan.Zero);

    private static EvalResults Sample(EvalMode mode)
    {
        QuestionResult[] questions =
        [
            new("household-preferences", "hp-milk", QuestionKind.Fact, "low", AnswerVerdict.Correct, "Mara only drinks oat milk.",
                new EvidenceCounts(2, 1, 1), 1_200, 40),
            new("household-preferences", "hp-milk", QuestionKind.Fact, "high", AnswerVerdict.Correct, "Oat milk.",
                new EvidenceCounts(2, 1, 1), 1_300, 45),
            new("household-preferences", "hp-never-met", QuestionKind.Abstention, "low", AnswerVerdict.Correct, null,
                new EvidenceCounts(0, 0, 1), 800, 10),
            new("team-project", "tp-api-storage", QuestionKind.CrossSession, "low", AnswerVerdict.Incorrect, "Lena owns it.",
                new EvidenceCounts(1, 3, 2), 2_000, 60),
            new("team-project", "tp-never-met", QuestionKind.Abstention, "high", AnswerVerdict.Abstained, "I don't know.",
                new EvidenceCounts(0, 0, 1), 900, 12),
        ];
        UsageRow[] usage =
        [
            new(UsageOperation.Chat, "deriver@1", "unknown model", 2, 100, 10, null, 0),
            new(UsageOperation.Chat, "dialectic-synthesis@1", "gpt-test-model", 1, 1_000, 40, null, 0),
            new(UsageOperation.Chat, "dialectic@1", "gpt-test-model", 6, 6_000, 300, null, 0),
            new(UsageOperation.Embeddings, null, "embed-test-model", 4, 2_000, 0, null, 0),
        ];
        var precision = AnswerScorer.Precision(
        [
            new ConclusionVerdict("team-project", "a", true),
            new ConclusionVerdict("team-project", "b", true),
            new ConclusionVerdict("team-project", "c", true),
            new ConclusionVerdict("team-project", "d", false),
        ]);

        return new EvalResults(
            "run-0001",
            mode,
            "0123456789abcdef",
            Started,
            Started.AddMinutes(3),
            [new CorpusVersion("household-preferences", 1), new CorpusVersion("team-project", 2)],
            ["low", "high"],
            mode == EvalMode.Live ? new Dictionary<string, string> { ["chat"] = "chat-deployment", ["embedding"] = "embedding-deployment" } : null,
            new EvalMetrics(AnswerScorer.Accuracy(questions), precision, 0.25),
            usage,
            questions);
    }

    private static string Kind(QuestionKind kind) => kind switch
    {
        QuestionKind.CrossSession => "cross-session",
        QuestionKind.CrossPeer => "cross-peer",
        _ => kind.ToString().ToLowerInvariant(),
    };
}
