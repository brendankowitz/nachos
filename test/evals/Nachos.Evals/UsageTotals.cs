namespace Nachos.Evals;

/// <summary>Token totals of a set of calls, per prompt and model, per prompt, and per model.</summary>
internal sealed class UsageTotals
{
    private UsageTotals(IReadOnlyList<LlmCall> calls)
    {
        ByPromptAndModel = Sum(calls, call => (call.Prompt, call.Model));
        ByPrompt = Sum(calls, call => call.Prompt);
        ByModel = Sum(calls, call => call.Model);
    }

    public IReadOnlyDictionary<(string Prompt, string Model), TokenCount> ByPromptAndModel { get; }

    public IReadOnlyDictionary<string, TokenCount> ByPrompt { get; }

    public IReadOnlyDictionary<string, TokenCount> ByModel { get; }

    public static UsageTotals Of(IEnumerable<LlmCall> calls) => new([.. calls]);

    /// <summary>One row per prompt and model, ordered by prompt then model (ordinal), each priced from <paramref name="pricing"/>.</summary>
    public IReadOnlyList<UsageRow> Rows(PricingFile? pricing) =>
    [
        .. ByPromptAndModel
            .OrderBy(entry => entry.Key.Prompt, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Model, StringComparer.Ordinal)
            .Select(entry => new UsageRow(
                entry.Key.Prompt, entry.Key.Model, entry.Value.Calls, entry.Value.InputTokens, entry.Value.OutputTokens, null)
                .Price(pricing)),
    ];

    private static Dictionary<TKey, TokenCount> Sum<TKey>(IReadOnlyList<LlmCall> calls, Func<LlmCall, TKey> key)
        where TKey : notnull =>
        calls.GroupBy(key).ToDictionary(
            group => group.Key,
            group => new TokenCount(group.Count(), group.Sum(call => call.InputTokens), group.Sum(call => call.OutputTokens)));
}

internal sealed record TokenCount(int Calls, long InputTokens, long OutputTokens);
