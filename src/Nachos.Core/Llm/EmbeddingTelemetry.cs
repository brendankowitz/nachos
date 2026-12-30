using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nachos.Core.Llm;

/// <summary>
/// Adds the OpenTelemetry client to an embedding pipeline, keeping exception messages out of its spans. It logs nothing: it
/// would log the exception of a failed call, which its caller logs by type (<see cref="FailureTypes"/>).
/// </summary>
internal static class EmbeddingTelemetry
{
    public static EmbeddingGeneratorBuilder<string, Embedding<float>> UseTracing(
        this EmbeddingGeneratorBuilder<string, Embedding<float>> pipeline) =>
        pipeline
            .Use(inner => new Restoring(inner))
            .UseOpenTelemetry(NullLoggerFactory.Instance, sourceName: NachosChatClients.TelemetrySourceName)
            .Use(inner => new Hiding(inner));

    private sealed class Hiding(IEmbeddingGenerator<string, Embedding<float>> inner)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
        public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            try
            {
                return await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                AgentCallTags.InvocationSpan()?.SetTag(HiddenModelError.TypeTag, error.GetType().FullName);
                throw new HiddenModelError(error);
            }
        }
    }

    private sealed class Restoring(IEmbeddingGenerator<string, Embedding<float>> inner)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
        private readonly ActivitySource? _source = inner.GetService<ActivitySource>();

        public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            // As the chat pipeline does: only the span this call's telemetry starts is tagged, never an enclosing one.
            using var invocation = AgentCallTags.BeginInvocation(_source);
            try
            {
                return await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
            }
            catch (HiddenModelError hidden)
            {
                hidden.Rethrow();
                throw;
            }
        }
    }
}
