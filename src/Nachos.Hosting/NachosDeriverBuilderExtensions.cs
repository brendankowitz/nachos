using Microsoft.Extensions.DependencyInjection.Extensions;
using Nachos.Core.Deriver;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

public static class NachosDeriverBuilderExtensions
{
    /// <summary>
    /// Registers the Deriver as the scoped <see cref="IWorkHandler"/> for representation work. It needs a chat client
    /// (<c>UseChatClient</c>, <c>UseAzureOpenAI</c> or <see cref="UseFakeAI"/>) and an embedding generator. Its
    /// <see cref="IDreamTrigger"/> is a <see cref="NoOpDreamTrigger"/> unless <c>AddDreamer</c> registers the scheduler.
    /// </summary>
    public static NachosBuilder AddDeriver(this NachosBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<WorkerMetrics>();
        builder.Services.TryAddSingleton<IDreamTrigger, NoOpDreamTrigger>();
        builder.Services.TryAddScoped<ConclusionDeduplicator>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkHandler, DeriverService>());
        return builder;
    }

    /// <summary>
    /// Offline AI for local runs and demos without a model: the <see cref="DeterministicEmbeddingGenerator"/>, and a chat
    /// client that answers six agents: each Deriver request by returning every target-peer message, verbatim, as one
    /// fact sourced from that message; each Summarizer request with the first characters of the newest messages; each
    /// dialectic request from the conclusions already in its input, never calling a tool (a structured request gets a
    /// minimal instance of its schema); and each request of the dream agents (<see cref="DreamAgentLoop.DeductionAgent"/>,
    /// <see cref="DreamAgentLoop.InductionAgent"/> and <see cref="DreamAgentLoop.CardRefreshAgent"/>) with the final answer
    /// "no changes" and no tool call, so a dream completes and changes nothing. Other agents' requests throw
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    /// <remarks>
    /// This is <b>not a memory-quality mode</b>: nothing is extracted, normalized into third-person facts or filtered, so
    /// conclusions are copies of messages and dialectic answers are quotations. It exists to exercise the pipeline end to
    /// end (queue, dedup, embeddings, commit, query) without network access or credentials.
    /// </remarks>
    public static NachosBuilder UseFakeAI(this NachosBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // Before UseChatClient, whose empty default profile would otherwise be added first.
        builder.Services.PostConfigure<LlmOptions>(options =>
            options.Profiles.TryAdd(LlmOptions.DefaultProfileName, new ModelProfile { Model = "fake" }));
        builder.UseChatClient((_, _) => new FakeChatClient());
        builder.UseEmbeddingGenerator(_ => new DeterministicEmbeddingGenerator(), _ => EmbeddingChunking.Cl100kBase());
        return builder;
    }
}
