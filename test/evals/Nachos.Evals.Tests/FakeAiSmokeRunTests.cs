using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Nachos.Core.Llm;
using Nachos.Hosting;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// The fake-AI smoke: <c>--mode offline</c> end to end through <see cref="Program"/>'s command line, proving the harness and
/// the results format. Its verdicts are not a quality number.
/// </summary>
public sealed class FakeAiSmokeRunTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nachos-evals-smoke-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task SmokeRun_IsDeterministic()
    {
        var first = await RunAsync("first", "--levels", "low");
        var second = await RunAsync("second", "--levels", "low");

        first["run_id"]!.GetValue<string>().ShouldNotBe(second["run_id"]!.GetValue<string>());
        foreach (var run in new[] { first, second })
        {
            run.Remove("run_id");
            run.Remove("started_at");
            run.Remove("completed_at");
        }

        // Token totals included: the usage rows are part of the compared document.
        var usage = first["usage"]!.AsArray();
        var chat = usage.Where(row => row!["operation"]!.GetValue<string>() == "chat").ToList();
        chat.ShouldNotBeEmpty();
        chat.Select(row => row!["model"]!.GetValue<string>()).ShouldAllBe(model => model == "nachos-fake-chat");
        chat.Select(row => row!["prompt"]!.GetValue<string>()).ShouldContain("dialectic@1");
        // The run's embedding calls, which carry no workspace, are its spend too.
        var embeddings = usage.Except(chat).ShouldHaveSingleItem()!;
        embeddings["operation"]!.GetValue<string>().ShouldBe("embeddings");
        embeddings["prompt"].ShouldBeNull();
        embeddings["model"]!.GetValue<string>().ShouldBe(DeterministicEmbeddingGenerator.ModelId);
        embeddings["calls"]!.GetValue<int>().ShouldBeGreaterThan(0);
        first.ToJsonString().ShouldBe(second.ToJsonString());
    }

    [Fact]
    public async Task SmokeRun_CoversEveryLevelRequested()
    {
        var run = await RunAsync("levels", "--levels", "minimal,high");

        run["levels"]!.AsArray().Select(level => level!.GetValue<string>()).ShouldBe(["minimal", "high"]);
        var questions = run["questions"]!.AsArray();
        var corpora = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory);
        questions.Count.ShouldBe(2 * corpora.Sum(c => c.Questions.Count));
        questions.Select(q => q!["level"]!.GetValue<string>()).Distinct().ShouldBe(["minimal", "high"], ignoreOrder: true);
        foreach (var corpus in corpora)
        {
            foreach (var question in corpus.Questions)
            {
                questions.Where(q => q!["corpus"]!.GetValue<string>() == corpus.Id && q["question"]!.GetValue<string>() == question.Id)
                    .Select(q => q!["level"]!.GetValue<string>()).ShouldBe(["minimal", "high"]);
            }
        }

        run["metrics"]!["accuracy"]!["by_level"]!.AsArray().Select(row => row!["key"]!.GetValue<string>()).ShouldBe(["minimal", "high"]);
    }

    [Fact]
    public async Task CorpusSelection_AllAndSubset()
    {
        var all = await RunAsync("all", "--levels", "low");
        var subset = await RunAsync("subset", "--levels", "low", "--corpus", "team-project,travel-timeline");

        CorpusIds(all).ShouldBe(["household-preferences", "team-project", "travel-timeline"]);
        CorpusIds(subset).ShouldBe(["team-project", "travel-timeline"]);
        subset["questions"]!.AsArray().Select(q => q!["corpus"]!.GetValue<string>()).Distinct()
            .ShouldBe(["team-project", "travel-timeline"]);

        var error = new StringWriter();
        var exit = await Program.RunAsync(
            ["--mode", "offline", "--corpora-dir", CorpusTests.CorporaDirectory, "--levels", "low", "--out",
             Path.Combine(_directory, "unknown"), "--corpus", "no-such-corpus"],
            null, new ConfigurationBuilder().Build(), NoLiveAI, new StringWriter(), error, CancellationToken.None);
        exit.ShouldBe(Program.UsageError);
        error.ToString().ShouldContain("no-such-corpus");
        Directory.Exists(Path.Combine(_directory, "unknown")).ShouldBeFalse();
    }

    /// <summary>The live AI of an offline run: never selected.</summary>
    internal static Action<NachosBuilder> NoLiveAI(LiveSettings settings) =>
        throw new InvalidOperationException("An offline run selected the live AI.");

    private static IEnumerable<string> CorpusIds(JsonObject run) =>
        run["corpora"]!.AsArray().Select(corpus => corpus!["id"]!.GetValue<string>());

    /// <summary>Runs the console app's offline mode into its own directory and returns the one results file it wrote.</summary>
    private async Task<JsonObject> RunAsync(string name, params string[] arguments)
    {
        var output = Path.Combine(_directory, name);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var exit = await Program.RunAsync(
            ["--mode", "offline", "--corpora-dir", CorpusTests.CorporaDirectory, "--out", output, .. arguments],
            null, new ConfigurationBuilder().Build(), NoLiveAI, stdout, stderr, CancellationToken.None);

        exit.ShouldBe(Program.Succeeded, stderr.ToString());
        var json = Directory.GetFiles(output, "*.json").ShouldHaveSingleItem();
        File.Exists(Path.ChangeExtension(json, ".md")).ShouldBeTrue();
        stdout.ToString().ShouldContain(json);
        var results = JsonNode.Parse(await File.ReadAllTextAsync(json))!.AsObject();
        results["mode"]!.GetValue<string>().ShouldBe("offline");
        results["model_deployments"].ShouldBeNull();
        results["metrics"]!["conclusion_precision"].ShouldBeNull();
        return results;
    }
}
