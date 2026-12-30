using System.ClientModel;
using System.ClientModel.Primitives;
using System.Reflection;
using System.Text.Json.Nodes;
using Azure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nachos.Core.Dialectic;
using Nachos.Core.Llm;
using Nachos.Hosting;
using NSubstitute;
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
        // What a retry policy throws when every attempt failed: the attempts' exceptions, wrapped.
        "retried-client-result",
        "retried-http-request",
    ];

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task LiveRun_AProviderFailingEveryJudgeCall_RecordsEachFailureAndExitsFailed(string failure)
    {
        const string message = "the provider failed this judge call";
        Exception error = failure switch
        {
            "client-result" => new ClientResultException(message),
            "request-failed" => new RequestFailedException(403, message),
            "http-request" => new HttpRequestException(message),
            "retried-client-result" => Retried(new ClientResultException(message)),
            "retried-http-request" => Retried(new HttpRequestException(message)),
            // How HttpClient, under the OpenAI and Azure SDK pipelines, reports a request that ran out of time.
            "http-timeout" => new TaskCanceledException(message, new TimeoutException(message)),
            // Azure.Identity and the newer Azure.Core both define the credential failures, so each is thrown in both forms.
            _ => AzureCredentialFailure(failure, message),
        };
        // The fake AI answers the Deriver and the dialectic; only the judge's provider calls throw. No call leaves the process.
        await using var fake = EvalHost.Create(new ConfigurationBuilder().Build(), "judge-failure-fake", EvalHost.FakeAI);
        var provider = new FailingJudgeClient(fake.ChatClients, error);
        Action<NachosBuilder> liveAI(LiveSettings _) => nachos => nachos.UseFakeAI().UseChatClient((_, _) => provider);
        // A colon is not allowed in a Windows directory name.
        var output = Path.Combine(_directory, failure.Replace(':', '-'));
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

        exit.ShouldBe(Program.Failed, stderr.ToString());
        var run = await ReadResultsAsync(output);
        var questions = run.Questions;
        // Every question reached the judge (a question with no answer is scored without it), and the run finished.
        var failed = questions.Where(question => question.Verdict == AnswerVerdict.Failed).ToList();
        failed.ShouldNotBeEmpty();
        failed.Count.ShouldBe(questions.Count(question => question.Content is not null));
        failed.ShouldAllBe(question => question.Failure == Category(failure));
        run.Metrics.Accuracy.ByLevel.ShouldHaveSingleItem().Failed.ShouldBe(failed.Count);
        run.Metrics.Accuracy.ByLevel[0].Total.ShouldBe(questions.Count - failed.Count);
        stderr.ToString().ShouldContain($"{failed.Count} of {questions.Count} answers failed: {Category(failure)}.");
        // The provider's text reaches neither the results nor the run's output.
        stderr.ToString().ShouldNotContain(message);
        run.ToJson().ShouldNotContain(message);
    }

    [Fact]
    public async Task LiveRun_ARetriedProviderFailureOutsideAQuestion_ExitsFailedRatherThanCrashing()
    {
        Action<NachosBuilder> liveAI(LiveSettings _) => throw Retried(new HttpRequestException("canary"));
        var stderr = new StringWriter();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:Endpoint"] = "https://eval-retried.invalid/",
            ["AzureOpenAI:ChatDeployment"] = "chat-deployment",
            ["AzureOpenAI:EmbeddingDeployment"] = "embedding-deployment",
        }).Build();

        var exit = await Program.RunAsync(
            ["--mode", "live", "--corpora-dir", CorpusTests.CorporaDirectory, "--corpus", "team-project", "--levels", "low",
                "--out", Path.Combine(_directory, "retried")],
            LiveGuard.ApprovalValue, configuration, liveAI, new StringWriter(), stderr, CancellationToken.None);

        exit.ShouldBe(Program.Failed);
        stderr.ToString().ShouldNotContain("canary");
        stderr.ToString().ShouldContain($"error: {typeof(AggregateException).FullName} <- {typeof(HttpRequestException).FullName}");
    }

    private static AggregateException Retried(Exception attempt) => new("Retry failed after 4 tries.", attempt, attempt);

    private static string Category(string failure) => failure switch
    {
        "client-result" or "retried-client-result" or "request-failed" => "provider-error",
        "http-request" or "retried-http-request" or "http-timeout" => "provider-unavailable",
        _ => "authentication",
    };

    [Theory]
    [InlineData(1, "judge")]
    [InlineData(1, "dialectic")]
    [InlineData(int.MaxValue, "dialectic")]
    public async Task LiveRun_FailedCallsUpToTheShare_AreCountedApartAndTheRunSucceeds(int failures, string agent)
    {
        var made = 0;
        Func<string, string?> fail = called => called == agent && Interlocked.Increment(ref made) <= failures
            ? "the provider failed this call"
            : null;
        var (exit, output, stderr) = await LiveRunAsync($"{agent}-{failures}", fail, agent == "judge"
            ? () => "not the JSON the judge was asked for"
            : null);

        var run = await ReadResultsAsync(output);
        var failed = run.Questions.Where(question => question.Verdict == AnswerVerdict.Failed).ToList();
        if (failures == 1)
        {
            // One failure among all the corpora's questions is within the share.
            run.Questions.Count.ShouldBeGreaterThanOrEqualTo(10);
            exit.ShouldBe(Program.Succeeded, stderr);
            var only = failed.ShouldHaveSingleItem();
            only.Failure.ShouldBe(agent == "judge" ? "unreadable-judge-reply" : "provider-error");
            run.Metrics.Accuracy.ByLevel.ShouldHaveSingleItem().Failed.ShouldBe(1);
        }
        else
        {
            exit.ShouldBe(Program.Failed, stderr);
            failed.Count.ShouldBe(run.Questions.Count);
            run.Metrics.Accuracy.ByLevel.ShouldHaveSingleItem().Accuracy.ShouldBeNull();
        }

        // The finished run replaces its partial file.
        Directory.GetFiles(output, "*.partial.*").ShouldBeEmpty();
    }

    [Fact]
    public async Task LiveRun_ThatStopsMidway_LeavesTheAnswersSoFar()
    {
        // Not a model call's failure, so it ends the run: the third question's dialectic call throws it.
        var calls = 0;
        var (exit, output, stderr) = await LiveRunAsync("stopped", agent =>
            agent == DialecticService.AgentName && Interlocked.Increment(ref calls) == 3
                ? throw new InvalidOperationException("the harness broke")
                : null, null);

        exit.ShouldBe(Program.Failed, stderr);
        var partial = Directory.GetFiles(output).ShouldHaveSingleItem();
        partial.ShouldEndWith(".partial.json");
        EvalResults.FromJson(await File.ReadAllTextAsync(partial)).Questions.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 10, false)]
    [InlineData(2, 19, true)]
    [InlineData(1, 9, true)]
    public void TooMany_IsMoreThanTheShare(int failed, int total, bool tooMany) =>
        EvalFailure.TooMany(failed, total).ShouldBe(tooMany);

    private static async Task<EvalResults> ReadResultsAsync(string output) =>
        EvalResults.FromJson(await File.ReadAllTextAsync(Directory.GetFiles(output, "*.json").ShouldHaveSingleItem()));

    /// <summary>
    /// A live run of every corpus with no call leaving the process: the fake AI answers, and the judge replies that everything
    /// is correct. <paramref name="fail"/> may name a message for the agent's call to fail with; for the judge,
    /// <paramref name="judgeReply"/> then replaces the reply instead of throwing.
    /// </summary>
    [Fact]
    public async Task LiveRun_TooManyConclusionsNotJudged_ExitsFailedThoughEveryAnswerWas()
    {
        var (exit, output, stderr) = await LiveRunAsync(
            "conclusions", agent => agent == "judge-conclusion" ? "the provider failed this call" : null, null);

        exit.ShouldBe(Program.Failed, stderr);
        var run = await ReadResultsAsync(output);
        run.Questions.ShouldNotContain(question => question.Verdict == AnswerVerdict.Failed);
        var precision = run.Metrics.ConclusionPrecision.ShouldNotBeNull();
        precision.Failed.ShouldBeGreaterThan(0);
        stderr.ShouldContain($"{precision.Failed} of {precision.Total + precision.Failed} conclusions could not be judged.");
    }

    [Fact]
    public async Task LiveRun_RefusedStructuredQuestions_AreFailedCallsAndCountAgainstTheShare()
    {
        // The content filter refuses every call that asks for response_format, so only the structured questions fail.
        var (exit, output, stderr) = await LiveRunAsync("refused", _ => null, null, refuseStructured: true);

        var run = await ReadResultsAsync(output);
        var structured = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory)
            .SelectMany(corpus => corpus.Questions).Count(question => question.ResponseFormat is not null);
        var failed = run.Questions.Where(question => question.Verdict == AnswerVerdict.Failed).ToList();
        failed.Count.ShouldBe(structured);
        failed.ShouldAllBe(question => question.Failure == "provider-error");
        EvalFailure.TooMany(structured, run.Questions.Count).ShouldBeTrue("the refusals alone are over the share");
        exit.ShouldBe(Program.Failed, stderr);
    }

    private static ClientResultException ContentFilterRefusal()
    {
        var response = Substitute.For<PipelineResponse>();
        response.Status.Returns(400);
        response.Content.Returns(BinaryData.FromString("""{"error":{"code":"content_filter"}}"""));
        return new ClientResultException("the prompt was refused", response);
    }

    private async Task<(int Exit, string Output, string Error)> LiveRunAsync(
        string name, Func<string, string?> fail, Func<string>? judgeReply, bool refuseStructured = false)
    {
        await using var fake = EvalHost.Create(new ConfigurationBuilder().Build(), $"{name}-fake", EvalHost.FakeAI);
        var provider = new ScriptedProvider(fake.ChatClients, fail, judgeReply, refuseStructured);
        Action<NachosBuilder> liveAI(LiveSettings _) => nachos => nachos.UseFakeAI().UseChatClient((_, _) => provider);
        var output = Path.Combine(_directory, name);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:Endpoint"] = "https://eval-failures.invalid/",
            ["AzureOpenAI:ChatDeployment"] = "chat-deployment",
            ["AzureOpenAI:EmbeddingDeployment"] = "embedding-deployment",
        }).Build();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(
            ["--mode", "live", "--corpora-dir", CorpusTests.CorporaDirectory, "--levels", "low", "--out", output],
            LiveGuard.ApprovalValue, configuration, liveAI, new StringWriter(), stderr, CancellationToken.None);
        return (exit, output, stderr.ToString());
    }

    private sealed class ScriptedProvider(
        NachosChatClients fake, Func<string, string?> fail, Func<string>? judgeReply, bool refuseStructured) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var agent = (string)options!.AdditionalProperties![AgentCallTags.AgentTag]!;
            // The judge grades answers ("judge") and checks conclusions ("judge-conclusion"); a test may fail either.
            var failure = fail(agent != LlmJudge.AgentName ? agent
                : messages.Last().Text.Contains("grade_answer", StringComparison.Ordinal) ? "judge" : "judge-conclusion");
            if (agent != LlmJudge.AgentName)
            {
                if (refuseStructured && agent == DialecticService.AgentName && options.ResponseFormat is ChatResponseFormatJson)
                {
                    throw ContentFilterRefusal();
                }

                return failure is null
                    ? fake.ForAgent(agent).GetResponseAsync(messages, options, cancellationToken)
                    : throw new ClientResultException(failure);
            }

            var verdict = messages.Last().Text.Contains("grade_answer", StringComparison.Ordinal)
                ? """{"verdict":"correct"}"""
                : """{"supported":true}""";
            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant, failure is null ? verdict : judgeReply?.Invoke() ?? throw new ClientResultException(failure))));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("A run asks without streaming.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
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
