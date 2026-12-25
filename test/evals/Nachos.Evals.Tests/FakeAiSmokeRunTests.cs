using System.ClientModel;
using System.Reflection;
using System.Text.Json.Nodes;
using Azure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        questions.Count.ShouldBe(2 * corpora.Sum(c => c.OrdinaryQuestions.Count));
        questions.Select(q => q!["level"]!.GetValue<string>()).Distinct().ShouldBe(["minimal", "high"], ignoreOrder: true);
        foreach (var corpus in corpora)
        {
            foreach (var question in corpus.OrdinaryQuestions)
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

        CorpusIds(all).ShouldBe(["cross-session-dreaming", "household-preferences", "team-project", "travel-timeline"]);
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

    public static TheoryData<string> ProviderFailures() =>
    [
        "client-result",
        "Azure.Identity:AuthenticationFailedException",
        "Azure.Identity:CredentialUnavailableException",
        "Azure.Core:AuthenticationFailedException",
        "Azure.Core:CredentialUnavailableException",
        "request-failed",
        "http-request",
        "http-timeout",
    ];

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task LiveRun_ProviderFailureInTheJudge_ExitsFailed(string failure)
    {
        const string message = "the provider failed this judge call";
        Exception error = failure switch
        {
            "client-result" => new ClientResultException(message),
            "request-failed" => new RequestFailedException(403, message),
            "http-request" => new HttpRequestException(message),
            // How HttpClient, under the OpenAI and Azure SDK pipelines, reports a request that ran out of time.
            "http-timeout" => new TaskCanceledException(message, new TimeoutException(message)),
            // Azure.Identity and the newer Azure.Core both define the credential failures, so each is thrown in both forms.
            _ => AzureCredentialFailure(failure, message),
        };
        // The fake AI answers the Deriver and the dialectic; only the judge's provider calls throw. No call leaves the process.
        await using var fake = EvalHost.Create(new ConfigurationBuilder().Build(), "judge-failure-fake", EvalHost.FakeAI);
        var provider = new FailingJudgeClient(fake.ChatClients, error);
        Action<NachosBuilder> liveAI(LiveSettings _) => nachos => nachos.UseFakeAI().UseChatClient((_, _) => provider);
        var output = Path.Combine(_directory, failure);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:Endpoint"] = "https://eval-judge-failure.invalid/",
            ["AzureOpenAI:ChatDeployment"] = "chat-deployment",
            ["AzureOpenAI:EmbeddingDeployment"] = "embedding-deployment",
        }).Build();
        var stderr = new StringWriter();

        // Approved by parameter only; the process environment never holds the approval.
        var exit = await Program.RunAsync(
            ["--mode", "live", "--corpora-dir", CorpusTests.CorporaDirectory, "--corpus", "team-project", "--levels", "low", "--out", output],
            LiveGuard.ApprovalValue, configuration, liveAI, new StringWriter(), stderr, CancellationToken.None);

        exit.ShouldBe(Program.Failed);
        stderr.ToString().ShouldContain(message);
        provider.JudgeCalls.ShouldBe(1);
        Directory.Exists(output).ShouldBeFalse();
    }

    [Fact]
    public async Task OfflineRun_CanceledByTheCaller_PropagatesTheCancellation()
    {
        // The control for the timeout case above: a cancellation the caller asked for is not reported as a failed run.
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var output = Path.Combine(_directory, "canceled");

        await Should.ThrowAsync<OperationCanceledException>(() => Program.RunAsync(
            ["--mode", "offline", "--corpora-dir", CorpusTests.CorporaDirectory, "--levels", "low", "--out", output],
            null, new ConfigurationBuilder().Build(), NoLiveAI, new StringWriter(), new StringWriter(), cancel.Token));
        Directory.Exists(output).ShouldBeFalse();
    }

    [Theory]
    [InlineData("work")]
    [InlineData("stop")]
    public async Task OfflineRun_AHostedServiceThatFailsOnceShutdownBegins_ExitsFailedWithoutResults(string failing)
    {
        // The service fails only once the run has seen its memory complete and asked the services to stop, so the failure
        // cannot race the shutdown: either its work faults after its stopping token fires, or its stop throws an exception
        // of a type the runner does not map. Either way the run cannot be trusted, so it fails and writes nothing.
        var service = new ShutdownFaultingService(workFaults: failing == "work", stopFails: failing == "stop");
        var output = Path.Combine(_directory, $"{failing}-failed");
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        var exit = await Program.RunAsync(
            ["--mode", "offline", "--corpora-dir", CorpusTests.CorporaDirectory, "--corpus", "team-project", "--levels", "low", "--out", output],
            null, new ConfigurationBuilder().Build(), NoLiveAI, stdout, stderr, CancellationToken.None,
            // A factory registration, so the container disposes it with the host.
            services => services.AddSingleton<IHostedService>(_ => service));

        exit.ShouldBe(Program.Failed, stderr.ToString());
        stderr.ToString().ShouldContain($"{nameof(ShutdownFaultingService)}'s {failing} failed");
        stderr.ToString().ShouldContain(failing == "work" ? ShutdownFaultingService.WorkFault : ShutdownFaultingService.StopFault);
        stdout.ToString().ShouldBeEmpty();
        Directory.Exists(output).ShouldBeFalse();
        service.Disposed.ShouldBeTrue();
    }

    private static IEnumerable<string> CorpusIds(JsonObject run) =>
        run["corpora"]!.AsArray().Select(corpus => corpus!["id"]!.GetValue<string>());

    /// <summary>"Azure.Identity:CredentialUnavailableException", say, built from that assembly's own definition.</summary>
    private static Exception AzureCredentialFailure(string failure, string message)
    {
        var parts = failure.Split(':');
        var type = Assembly.Load(parts[0]).GetType($"Azure.Identity.{parts[1]}", throwOnError: true)!;
        return (Exception)Activator.CreateInstance(type, message)!;
    }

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

    /// <summary>
    /// A provider that throws <paramref name="failure"/> for the judge and passes every other agent's call to the fake AI's
    /// pipeline for that agent.
    /// </summary>
    private sealed class FailingJudgeClient(NachosChatClients fake, Exception failure) : IChatClient
    {
        private int _judgeCalls;

        public int JudgeCalls => Volatile.Read(ref _judgeCalls);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Pipeline(options).GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Pipeline(options).GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private IChatClient Pipeline(ChatOptions? options)
        {
            var agent = (string)options!.AdditionalProperties![AgentCallTags.AgentTag]!;
            if (agent == LlmJudge.AgentName)
            {
                Interlocked.Increment(ref _judgeCalls);
                throw failure;
            }

            return fake.ForAgent(agent);
        }
    }
}
