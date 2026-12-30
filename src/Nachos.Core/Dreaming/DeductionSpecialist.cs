using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The Deduction phase of an omni dream (spec §11.10, D8): the <c>dream-deduction</c> agent, offered the read tools,
/// <c>create_deductive_conclusions</c>, <c>delete_conclusions</c> and, when <see cref="DreamAgentContext.MayWriteCard"/>,
/// <c>update_peer_card</c>. It stages; the run commits.
/// </summary>
/// <remarks>Scoped, like the toolset and the conclusion reads it binds.</remarks>
public sealed class DeductionSpecialist
{
    private const string Agent = DreamAgentLoop.DeductionAgent;

    private readonly DreamAgentLoop _loop;
    private readonly DreamToolset _toolset;
    private readonly ConclusionService _conclusions;
    private readonly DreamOptions _options;

    public DeductionSpecialist(DreamAgentLoop loop, DreamToolset toolset, ConclusionService conclusions, IOptions<DreamOptions> options)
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
    /// <returns>What the agent staged; nothing is written.</returns>
    /// <exception cref="DreamSpecialistException">The agent failed in a way that retrying the same input soon will not fix.</exception>
    public async Task<DreamStagedChanges> RunAsync(DreamAgentContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var staged = new DreamStagedChanges();
        var budget = new InputBudget(_options.MaxInputTokens);
        AIFunction[] mutations =
        [
            new CreateDeductiveConclusionsTool(_conclusions, context, staged),
            new DeleteConclusionsTool(_conclusions, context, staged, _options.MaxDeletionsPerSpecialist, _options.MaxTargetsPerReplacement),
            .. context.MayWriteCard ? [new UpdatePeerCardTool(
                _conclusions, context, staged, _options.MaxTargetsPerReplacement, _options.MaxCardRemovalsPerRun)] : Array.Empty<AIFunction>(),
        ];
        var tools = _toolset.For(Agent, context, budget, mutations);
        await _loop.RunAsync(Agent, DreamAgentLoop.Prompt(Agent), context, tools, budget, ct, staged.ExhaustInput)
            .ConfigureAwait(false);
        return staged;
    }
}
