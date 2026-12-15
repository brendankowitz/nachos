using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Core.Llm;
using Shouldly;

namespace Nachos.Evals.Tests;

public sealed class EvalHostTests
{
    [Fact]
    public async Task Ingest_FailsWhenAnEmbeddingIsGivenUp()
    {
        var corpus = EvalCorpus.LoadDirectory(CorpusTests.CorporaDirectory).Single(c => c.Id == "household-preferences");
        var messages = corpus.Sessions.SelectMany(session => session.Messages).Select(message => message.Content).ToHashSet(StringComparer.Ordinal);
        // Tiny chunks, so the reconciler embeds pieces of messages while the Deriver embeds whole messages (the fake AI's
        // facts): only the reconciler's pieces mentioning basil fail. One counted failure marks a chunk failed, and the
        // reconciler then drops it from the backlog, so the queue drains with those vectors missing.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Embeddings:ChunkTokens"] = "4",
            ["Reconciler:EmbeddingMaxAttempts"] = "1",
        }).Build();
        var generator = new FailingEmbeddingGenerator(input => input.Contains("basil", StringComparison.Ordinal) && !messages.Contains(input));
        await using var host = EvalHost.Create(configuration, EvalRunner.NewRunId(DateTimeOffset.UtcNow),
            nachos => nachos.UseFakeAI().UseEmbeddingGenerator(_ => generator, _ => EmbeddingChunking.Cl100kBase()));

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => host.IngestAsync([corpus], EvalRunner.QueueTimeout(EvalMode.Offline), CancellationToken.None));

        generator.Failures.ShouldBeGreaterThan(0);
        error.Message.ShouldContain("household-preferences");
        error.Message.ShouldContain("embedding");
    }

    /// <summary>The deterministic embeddings, except that a request holding any input <paramref name="fails"/> picks fails.</summary>
    private sealed class FailingEmbeddingGenerator(Func<string, bool> fails)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(new DeterministicEmbeddingGenerator())
    {
        private int _failures;

        public int Failures => Volatile.Read(ref _failures);

        public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var inputs = values.ToList();
            if (inputs.Any(fails))
            {
                Interlocked.Increment(ref _failures);
                throw new InvalidOperationException("The embedding provider rejected this input.");
            }

            return base.GenerateAsync(inputs, options, cancellationToken);
        }
    }
}
