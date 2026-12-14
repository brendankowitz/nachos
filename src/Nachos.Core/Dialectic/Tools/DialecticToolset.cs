using Microsoft.Extensions.AI;
using Nachos.Core.Tokens;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>The registered dialectic tools, bound per request to what that request may offer the model.</summary>
public sealed class DialecticToolset
{
    private readonly Dictionary<string, IDialecticTool> _tools = new(StringComparer.Ordinal);
    private readonly ITokenCounter _tokenCounter;
    private readonly bool _canEmbed;

    /// <exception cref="ArgumentException">Two tools share a name, or a name is not in <see cref="DialecticToolNames.All"/>.</exception>
    public DialecticToolset(
        IEnumerable<IDialecticTool> tools,
        ITokenCounter tokenCounter,
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(tokenCounter);
        foreach (var tool in tools)
        {
            if (!DialecticToolNames.All.Contains(tool.Name, StringComparer.Ordinal))
            {
                throw new ArgumentException($"'{tool.Name}' is not a dialectic tool name.", nameof(tools));
            }

            if (!_tools.TryAdd(tool.Name, tool))
            {
                throw new ArgumentException($"More than one dialectic tool is named '{tool.Name}'.", nameof(tools));
            }
        }

        _tokenCounter = tokenCounter;
        _canEmbed = embeddings is not null;
    }

    /// <summary>
    /// The registered tools among <paramref name="toolNames"/>, in that order, bound to <paramref name="context"/>. It
    /// leaves out <c>get_reasoning_chain</c> under a session allowlist, where traversal is unavailable, and
    /// <c>search_conclusions</c> when no embedding generator is registered. The list can be empty.
    /// </summary>
    public IReadOnlyList<AIFunction> For(IReadOnlyCollection<string> toolNames, DialecticToolContext context)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        ArgumentNullException.ThrowIfNull(context);
        return
        [
            .. toolNames
                .Distinct(StringComparer.Ordinal)
                .Where(name => Offered(name, context))
                .Select(name => new BoundDialecticTool(_tools[name], context, _tokenCounter)),
        ];
    }

    private bool Offered(string name, DialecticToolContext context) => _tools.ContainsKey(name) && name switch
    {
        DialecticToolNames.GetReasoningChain => context.Policy.SessionAllowlist is null,
        DialecticToolNames.SearchConclusions => _canEmbed,
        _ => true,
    };
}
