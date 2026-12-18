using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.Core.Tokens;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The dream agents' tools (D8), bound per specialist run. It binds the read tools itself, through the M4
/// <see cref="BoundDialecticTool"/>, which renders, caps and charges every result; the run supplies its mutation tools, which
/// stage into its <see cref="DreamStagedChanges"/>.
/// </summary>
/// <remarks>
/// Reads take the run's <see cref="DreamAgentContext.Policy"/>, as the observer (M4 D8). A dream's session scope narrows only
/// <c>search_messages</c> and <c>get_recent_conclusions</c> (D29). Scoped, like the services it reads through.
/// </remarks>
public sealed class DreamToolset
{
    private readonly ConclusionService _conclusions;
    private readonly HybridSearchService _search;
    private readonly ITokenCounter _tokenCounter;
    private readonly bool _canEmbed;

    /// <summary>Without <paramref name="embeddings"/> no agent is offered <c>search_conclusions</c>, which needs them.</summary>
    public DreamToolset(
        ConclusionService conclusions,
        HybridSearchService search,
        ITokenCounter tokenCounter,
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(tokenCounter);
        _conclusions = conclusions;
        _search = search;
        _tokenCounter = tokenCounter;
        _canEmbed = embeddings is not null;
    }

    /// <summary>
    /// The tools <paramref name="agent"/> is offered in one run, in the order of <see cref="DreamToolNames.ForAgent"/>: its
    /// read tools, bound to <paramref name="context"/> and charged to <paramref name="budget"/>, and
    /// <paramref name="mutations"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="agent"/> is not a dream agent, or a mutation tool is not one the agent may use, or two share a name.
    /// </exception>
    public IReadOnlyList<AIFunction> For(
        string agent, DreamAgentContext context, InputBudget budget, IReadOnlyList<AIFunction> mutations)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(mutations);
        var allowed = DreamToolNames.ForAgent(agent);
        var bound = new Dictionary<string, AIFunction>(StringComparer.Ordinal);
        foreach (var mutation in mutations)
        {
            if (DreamToolNames.Discovery.Contains(mutation.Name) || !allowed.Contains(mutation.Name))
            {
                throw new ArgumentException($"'{mutation.Name}' is not a mutation tool of '{agent}'.", nameof(mutations));
            }

            if (!bound.TryAdd(mutation.Name, mutation))
            {
                throw new ArgumentException($"More than one mutation tool is named '{mutation.Name}'.", nameof(mutations));
            }
        }

        // BoundDialecticTool records what it renders; a dream reports no evidence, so the collector is the run's and dropped.
        var reads = new DialecticToolContext(
            context.WorkspaceName, context.ObserverName, context.ObservedName, context.Policy, new EvidenceCollector(null), budget);
        return [.. allowed.Select(name => bound.GetValueOrDefault(name) ?? Read(name, reads, context.SessionName)).OfType<AIFunction>()];
    }

    /// <returns>The bound read tool, or null for a name that is not a read tool or that this host cannot serve.</returns>
    private BoundDialecticTool? Read(string name, DialecticToolContext reads, string? sessionName) => name switch
    {
        DreamToolNames.GetRecentConclusions =>
            new BoundDialecticTool(new GetRecentConclusionsTool(_conclusions, sessionName), reads, _tokenCounter),
        DreamToolNames.SearchConclusions when _canEmbed =>
            new BoundDialecticTool(new DreamSearchConclusionsTool(_conclusions), reads, _tokenCounter),
        DreamToolNames.SearchMessages =>
            new BoundDialecticTool(new DreamSearchMessagesTool(_search, sessionName), reads, _tokenCounter),
        _ => null,
    };
}
