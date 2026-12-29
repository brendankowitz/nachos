using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The specialist of a card refresh dream (spec §11.10, D8): the <c>dream-card-refresh</c> agent, offered
/// <c>search_conclusions</c>, <c>search_messages</c> and <c>update_peer_card</c>, and nothing that creates or deletes a
/// conclusion. It stages; the run commits.
/// </summary>
/// <remarks>
/// A card entry rests only on a conclusion the agent found, and <c>search_conclusions</c> is its only conclusion read. A host
/// without an embedding generator cannot offer that tool (<see cref="DreamToolset"/>), so the agent is then not offered
/// <c>update_peer_card</c> either: with messages alone it could only guess, so it stages no card and the card stays as it
/// is. Scoped, like the toolset it binds.
/// </remarks>
public sealed class CardRefreshSpecialist
{
    private const string Agent = DreamAgentLoop.CardRefreshAgent;

    private readonly DreamAgentLoop _loop;
    private readonly DreamToolset _toolset;
    private readonly ConclusionService _conclusions;
    private readonly DreamOptions _options;

    public CardRefreshSpecialist(
        DreamAgentLoop loop, DreamToolset toolset, ConclusionService conclusions, IOptions<DreamOptions> options)
    {
        ArgumentNullException.ThrowIfNull(loop);
        ArgumentNullException.ThrowIfNull(toolset);
        ArgumentNullException.ThrowIfNull(conclusions);
        ArgumentNullException.ThrowIfNull(options);
        _loop = loop;
        _toolset = toolset;
        _conclusions = conclusions;
        _options = options.Value;
    }

    /// <summary>Runs the agent over <paramref name="context"/>, within a budget of <see cref="DreamOptions.MaxInputTokens"/>.</summary>
    /// <returns>What the agent staged, at most a card; nothing is written.</returns>
    /// <exception cref="DreamSpecialistException">The agent failed in a way that retrying the same input soon will not fix.</exception>
    public async Task<DreamStagedChanges> RunAsync(DreamAgentContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var staged = new DreamStagedChanges();
        var budget = new InputBudget(_options.MaxInputTokens);
        IReadOnlyList<AIFunction> tools =
            _toolset.For(Agent, context, budget, [new UpdatePeerCardTool(
                _conclusions, context, staged, _options.MaxTargetsPerReplacement, _options.MaxCardRemovalsPerRun)]);
        if (!tools.Any(tool => tool.Name == DreamToolNames.SearchConclusions))
        {
            tools = [.. tools.Where(tool => tool.Name != DreamToolNames.UpdatePeerCard)];
        }

        await _loop.RunAsync(Agent, DreamAgentLoop.Prompt(Agent), context, tools, budget, ct, staged.ExhaustInput)
            .ConfigureAwait(false);
        return staged;
    }
}
