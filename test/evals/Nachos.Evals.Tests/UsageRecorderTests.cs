using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// Drives real chat spans through the <see cref="NachosChatClients"/> pipeline over scripted providers, so the recorder reads
/// the tags the product writes. The span listener is process-wide, so each test reads only its own workspace's calls.
/// </summary>
public sealed class UsageRecorderTests
{
    private const string Loop = "dialectic@1";
    private const string Synthesis = "dialectic-synthesis@1";

    [Fact]
    public async Task CountsSynthesisAndRetry()
    {
        var workspace = NewWorkspace();
        var llm = Llm(("default", new ModelProfile { Model = "deploy-a" }));
        var provider = new ScriptedChatClient("model-a")
            .EnqueueText("round 1", Usage(100, 10))
            .EnqueueText("round 2", Usage(100, 10))
            .EnqueueText("""{"drink":7}""", Usage(300, 30))
            .EnqueueText("""{"drink":"tea"}""", Usage(320, 30));
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        using var clients = new NachosChatClients(llm, _ => provider, NullLogger.Instance);

        var pipeline = clients.ForAgent("dialectic");
        await CallAsync(pipeline, workspace, Loop);
        await CallAsync(pipeline, workspace, Loop);
        await CallAsync(pipeline, workspace, Synthesis);
        await CallAsync(pipeline, workspace, Synthesis);

        var totals = UsageTotals.Of(CallsIn(recorder, workspace));
        totals.ByPrompt[Loop].ShouldBe(new TokenCount(2, 200, 20));
        totals.ByPrompt[Synthesis].ShouldBe(new TokenCount(2, 620, 60));
        totals.ByModel.Keys.ShouldBe(["model-a"]);
    }

    [Theory]
    [InlineData(false, "model-b")]
    [InlineData(true, "deploy-b")]
    public async Task FallbackAttributedToAnsweringLink(bool responseOmitsModel, string expectedModel)
    {
        var workspace = NewWorkspace();
        var llm = Llm(
            ("default", new ModelProfile { Model = "deploy-a", Fallback = "backup" }),
            ("backup", new ModelProfile { Model = "deploy-b" }));
        var primary = new ScriptedChatClient("model-a").EnqueueFailure(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests));
        var fallback = new ScriptedChatClient("model-b").EnqueueText("answer", Usage(50, 5));
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        using var clients = new NachosChatClients(llm, profile => profile.Model == "deploy-a"
            ? primary
            : responseOmitsModel ? new NoModelIdClient(fallback) : fallback, NullLogger.Instance);

        await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);

        var call = CallsIn(recorder, workspace).ShouldHaveSingleItem();
        call.Profile.ShouldBe("backup");
        call.Model.ShouldBe(expectedModel);
        (call.InputTokens, call.OutputTokens).ShouldBe((50L, 5L));
        primary.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PerPromptVersionAndModel()
    {
        var workspace = NewWorkspace();
        var llm = Llm(("default", new ModelProfile { Model = "deploy-a" }), ("fast", new ModelProfile { Model = "deploy-f" }));
        llm.Agents["deriver"] = "fast";
        var main = new ScriptedChatClient("model-a")
            .EnqueueText("a", Usage(20, 2))
            .EnqueueText("b", Usage(30, 3))
            .EnqueueText("c", Usage(40, 4));
        var fast = new ScriptedChatClient("model-f").EnqueueText("d", Usage(10, 1));
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        using var clients = new NachosChatClients(llm, profile => profile.Model == "deploy-f" ? fast : main, NullLogger.Instance);

        await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);
        await CallAsync(clients.ForAgent("dialectic"), workspace, "dialectic@2");
        await CallAsync(clients.ForAgent("dialectic"), workspace, Synthesis);
        await CallAsync(clients.ForAgent("deriver"), workspace, "deriver@1", agent: "deriver");

        var calls = CallsIn(recorder, workspace);
        calls.Select(c => (c.Agent, c.Prompt, c.Profile)).ShouldBe(
        [
            ("dialectic", Loop, "default"),
            ("dialectic", "dialectic@2", "default"),
            ("dialectic", Synthesis, "default"),
            ("deriver", "deriver@1", "fast"),
        ]);
        var totals = UsageTotals.Of(calls);
        totals.ByPromptAndModel.ShouldBe(new Dictionary<(string, string), TokenCount>
        {
            [(Loop, "model-a")] = new(1, 20, 2),
            [("dialectic@2", "model-a")] = new(1, 30, 3),
            [(Synthesis, "model-a")] = new(1, 40, 4),
            [("deriver@1", "model-f")] = new(1, 10, 1),
        }, ignoreOrder: true);
        totals.ByModel.ShouldBe(new Dictionary<string, TokenCount>
        {
            ["model-a"] = new(3, 90, 9),
            ["model-f"] = new(1, 10, 1),
        }, ignoreOrder: true);
        totals.Rows(pricing: null).Select(r => (r.Prompt, r.Model)).ShouldBe(
        [
            ("deriver@1", "model-f"),
            (Synthesis, "model-a"),
            (Loop, "model-a"),
            ("dialectic@2", "model-a"),
        ]);
    }

    [Theory]
    [InlineData(false, "deploy-a", "model-a")]
    [InlineData(true, "deploy-a", "deploy-a")]
    [InlineData(true, null, UsageRecorder.UnknownModel)]
    public async Task Model_FromResponseElseProfileModel_NeverProfileName(bool responseOmitsModel, string? profileModel, string expected)
    {
        var workspace = NewWorkspace();
        var llm = Llm(("primary", new ModelProfile { Model = profileModel }));
        llm.Agents["dialectic"] = "primary";
        var provider = new ScriptedChatClient("model-a").EnqueueText("ok", Usage(7, 1));
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        using var clients = new NachosChatClients(
            llm, _ => responseOmitsModel ? new NoModelIdClient(provider) : provider, NullLogger.Instance);

        await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);

        var call = CallsIn(recorder, workspace).ShouldHaveSingleItem();
        call.Profile.ShouldBe("primary");
        call.Model.ShouldBe(expected);
        UsageTotals.Of([call]).ByModel.Keys.ShouldNotContain("primary");
    }

    [Fact]
    public async Task MissingTokenUsage_MarksTheRowIncomplete_AndNeverPricesIt()
    {
        var workspace = NewWorkspace();
        var llm = Llm(("default", new ModelProfile { Model = "deploy-a" }));
        // The second response reports its input tokens but not its output tokens, so the span has no output tag.
        var provider = new ScriptedChatClient("model-a")
            .EnqueueText("counted", Usage(100, 10))
            .EnqueueText("half counted", new UsageDetails { InputTokenCount = 40 });
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        using var clients = new NachosChatClients(llm, _ => provider, NullLogger.Instance);
        await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);
        await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);
        var pricing = PricingFile.Parse("""{ "model-a": { "input_per_million": 2.5, "output_per_million": 10 } }""");

        var row = UsageTotals.Of(CallsIn(recorder, workspace)).Rows(pricing).ShouldHaveSingleItem();

        // The tokens that were reported are kept; the row says how many calls reported none, and is not priced as if 0.
        row.ShouldBe(new UsageRow(UsageOperation.Chat, Loop, "model-a", 2, 140, 10, null, IncompleteCalls: 1));
    }

    [Fact]
    public async Task Cost_KeyedByTheReportedModelOnly_NeverByTheDeploymentAlias()
    {
        // The response names model-a; the profile's deployment is deploy-a. A price listed under the deployment does not apply.
        var workspace = NewWorkspace();
        var llm = Llm(("default", new ModelProfile { Model = "deploy-a" }));
        var provider = new ScriptedChatClient("model-a").EnqueueText("ok", Usage(1_000, 100));
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        using var clients = new NachosChatClients(llm, _ => provider, NullLogger.Instance);
        await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);
        var totals = UsageTotals.Of(CallsIn(recorder, workspace));

        var byDeployment = PricingFile.Parse("""{ "deploy-a": { "input_per_million": 1, "output_per_million": 1 } }""");
        var byModel = PricingFile.Parse("""{ "model-a": { "input_per_million": 1, "output_per_million": 1 } }""");

        totals.Rows(byDeployment).ShouldHaveSingleItem().Cost.ShouldBeNull();
        totals.Rows(byModel).ShouldHaveSingleItem().Cost.ShouldBe(0.0011m);
    }

    [Fact]
    public async Task Cost_FromPricingFile()
    {
        var workspace = NewWorkspace();
        var calls = await RecordAsync(workspace, ("model-a", 400_000, 20_000), ("model-b", 1_000_000, 0), ("model-a", 100_000, 30_000));
        var pricing = PricingFile.Parse("""
            {
              "MODEL-A": { "input_per_million": 2.5, "output_per_million": 10 },
              "model-b": { "input_per_million": 0.5, "output_per_million": 2 }
            }
            """);

        var rows = UsageTotals.Of(calls).Rows(pricing);

        rows.ShouldBe(
        [
            new UsageRow(UsageOperation.Chat, Loop, "model-a", 2, 500_000, 50_000, 1.75m, 0),
            new UsageRow(UsageOperation.Chat, Loop, "model-b", 1, 1_000_000, 0, 0.5m, 0),
        ]);
        pricing.CostOf("model-a", 1_000_000, 1_000_000).ShouldBe(12.5m);
    }

    [Fact]
    public async Task Cost_NotPricedWithoutFileOrModel()
    {
        var workspace = NewWorkspace();
        var calls = await RecordAsync(workspace, ("model-a", 1_000, 10), (null, 2_000, 20));
        var totals = UsageTotals.Of(calls);
        totals.ByModel.Keys.ShouldBe(["model-a", UsageRecorder.UnknownModel], ignoreOrder: true);

        totals.Rows(pricing: null).ShouldAllBe(row => row.Cost == null);

        var unrelated = PricingFile.Parse("""{ "model-x": { "input_per_million": 1, "output_per_million": 1 } }""");
        totals.Rows(unrelated).ShouldAllBe(row => row.Cost == null);

        // Even a file that lists the placeholder never prices it: those tokens have no known model.
        var placeholder = PricingFile.Parse($$"""{ "{{UsageRecorder.UnknownModel}}": { "input_per_million": 1, "output_per_million": 1 } }""");
        totals.Rows(placeholder).Single(row => row.Model == UsageRecorder.UnknownModel).Cost.ShouldBeNull();
        placeholder.CostOf(UsageRecorder.UnknownModel, 1, 1).ShouldBeNull();
    }

    [Fact]
    public async Task EmbeddingCalls_FromTheHostsGeneratorOnly()
    {
        // Wrapped by the hosting pipeline (UseEmbeddingGenerator), as Azure OpenAI's generator is in a live run.
        var generator = new CountingEmbeddingGenerator();
        using var outsider = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new CountingEmbeddingGenerator())
            .UseOpenTelemetry(sourceName: NachosChatClients.TelemetrySourceName)
            .Build();
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory)[0];
        await using var host = EvalHost.Create(new ConfigurationBuilder().Build(), EvalRunner.NewRunId(DateTimeOffset.UtcNow),
            nachos => nachos.UseFakeAI().UseEmbeddingGenerator(_ => generator, _ => EmbeddingChunking.Cl100kBase()));
        using var recorder = new UsageRecorder(host.Llm, host.WorkerMetrics, host.Embeddings);

        // Another generator writing spans under the same source name while the run records: not this run's spend.
        await outsider.GenerateAsync(["another host's text"]);
        await host.IngestAsync([corpus], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None);

        var embeddings = recorder.Calls.Where(call => call.Operation == UsageOperation.Embeddings).ToList();
        generator.Calls.ShouldBeGreaterThan(0);
        embeddings.Count.ShouldBe(generator.Calls);
        embeddings.Sum(call => call.InputTokens).ShouldBe(generator.InputTokens);
        embeddings.ShouldAllBe(call => call.Model == CountingEmbeddingGenerator.ModelId && call.Prompt == null
            && call.OutputTokens == 0 && call.Workspace == null && call.Agent == null);
        // The Deriver's chat calls are still recorded beside them, under their prompt.
        recorder.Calls.ShouldContain(call => call.Operation == UsageOperation.Chat && call.Workspace == host.Workspace(corpus));
    }

    [Fact]
    public void Cost_EmbeddingsInTheirOwnPricedRow()
    {
        LlmCall[] calls =
        [
            new(UsageOperation.Chat, "ws", "dialectic", Loop, "default", "model-a", 400_000, 20_000),
            new(UsageOperation.Embeddings, null, null, null, null, "embed-model", 300_000, 0),
            new(UsageOperation.Embeddings, null, null, null, null, "embed-model", 700_000, 0),
        ];
        var pricing = PricingFile.Parse("""
            {
              "model-a": { "input_per_million": 2.5, "output_per_million": 10 },
              "embed-model": { "input_per_million": 0.02, "output_per_million": 0 }
            }
            """);

        var totals = UsageTotals.Of(calls);

        totals.Rows(pricing).ShouldBe(
        [
            new UsageRow(UsageOperation.Chat, Loop, "model-a", 1, 400_000, 20_000, 1.2m, 0),
            new UsageRow(UsageOperation.Embeddings, null, "embed-model", 2, 1_000_000, 0, 0.02m, 0),
        ]);
        totals.ByPrompt.Keys.ShouldBe([Loop]);
        totals.ByModel["embed-model"].ShouldBe(new TokenCount(2, 1_000_000, 0));
    }

    [Fact]
    public void DedupRatioMean_FromItsOwnWorkerOnly()
    {
        using var worker = new WorkerMetrics();
        using var other = new WorkerMetrics();
        using var recorder = new UsageRecorder(Llm(("default", new ModelProfile())), worker, embeddings: null);
        recorder.DedupRatioMean.ShouldBeNull();

        worker.RecordDerivation(facts: 4, observerFacts: 4, inserts: 3);
        worker.RecordDerivation(facts: 2, observerFacts: 2, inserts: 1);
        worker.RecordDerivation(facts: 0, observerFacts: 0, inserts: 0);
        other.RecordDerivation(facts: 1, observerFacts: 1, inserts: 0);

        recorder.DedupRatioMean.ShouldBe(0.375);
    }

    /// <summary>One loop call per entry, each answered by a provider with that model id (none for a null model).</summary>
    private static async Task<IReadOnlyList<LlmCall>> RecordAsync(string workspace, params (string? Model, long Input, long Output)[] calls)
    {
        var llm = Llm(("default", new ModelProfile()));
        using var recorder = new UsageRecorder(llm, new WorkerMetrics(), embeddings: null);
        foreach (var (model, input, output) in calls)
        {
            var provider = new ScriptedChatClient(model ?? "unused").EnqueueText("ok", Usage(input, output));
            using var clients = new NachosChatClients(
                llm, _ => model is null ? new NoModelIdClient(provider) : provider, NullLogger.Instance);
            await CallAsync(clients.ForAgent("dialectic"), workspace, Loop);
        }

        return CallsIn(recorder, workspace);
    }

    private static async Task CallAsync(IChatClient pipeline, string workspace, string prompt, string agent = "dialectic")
    {
        var options = AgentCallTags.CreateOptions(agent, workspace);
        options.AdditionalProperties![AgentCallTags.PromptTag] = prompt;
        await pipeline.GetResponseAsync([new ChatMessage(ChatRole.User, "question")], options, CancellationToken.None);
    }

    private static List<LlmCall> CallsIn(UsageRecorder recorder, string workspace) =>
        [.. recorder.Calls.Where(call => call.Workspace == workspace)];

    private static LlmOptions Llm(params (string Name, ModelProfile Profile)[] profiles)
    {
        var options = new LlmOptions();
        foreach (var (name, profile) in profiles)
        {
            options.Profiles[name] = profile;
        }

        return options;
    }

    private static UsageDetails Usage(long input, long output) =>
        new() { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output };

    private static string NewWorkspace() => $"ws-{Guid.NewGuid():N}";

    /// <summary>A provider whose responses name no model, as some deployments answer.</summary>
    private sealed class NoModelIdClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            response.ModelId = null;
            return response;
        }
    }

    /// <summary>
    /// The deterministic embeddings, answered as a provider answers: each vector names its model and the response reports its
    /// input tokens (here one per character). Counts what it reported, so the recorder can be checked against it.
    /// </summary>
    private sealed class CountingEmbeddingGenerator() : DelegatingEmbeddingGenerator<string, Embedding<float>>(new DeterministicEmbeddingGenerator())
    {
        public const string ModelId = "eval-embedding-model";

        private int _calls;
        private long _inputTokens;

        public int Calls => Volatile.Read(ref _calls);

        public long InputTokens => Interlocked.Read(ref _inputTokens);

        public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var inputs = values.ToList();
            var embeddings = await base.GenerateAsync(inputs, options, cancellationToken);
            long tokens = inputs.Sum(input => input.Length);
            embeddings.Usage = new UsageDetails { InputTokenCount = tokens, TotalTokenCount = tokens };
            foreach (var embedding in embeddings)
            {
                embedding.ModelId = ModelId;
            }

            Interlocked.Increment(ref _calls);
            Interlocked.Add(ref _inputTokens, tokens);
            return embeddings;
        }
    }
}
