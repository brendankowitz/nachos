namespace Nachos.Evals;

/// <summary>
/// Token totals of a set of calls: chat calls per prompt and model and per prompt, embedding calls per model, and all calls
/// per model.
/// </summary>
internal sealed class UsageTotals
{
    private UsageTotals(IReadOnlyList<LlmCall> calls)
    {
        var chat = calls.Where(call => call.Operation == UsageOperation.Chat).ToList();
        ByPromptAndModel = Sum(chat, call => (call.Prompt!, call.Model));
        ByPrompt = Sum(chat, call => call.Prompt!);
        EmbeddingsByModel = Sum([.. calls.Where(call => call.Operation == UsageOperation.Embeddings)], call => call.Model);
        ByModel = Sum(calls, call => call.Model);
    }

    public IReadOnlyDictionary<(string Prompt, string Model), TokenCount> ByPromptAndModel { get; }

    public IReadOnlyDictionary<string, TokenCount> ByPrompt { get; }

    public IReadOnlyDictionary<string, TokenCount> EmbeddingsByModel { get; }

    public IReadOnlyDictionary<string, TokenCount> ByModel { get; }

    public static UsageTotals Of(IEnumerable<LlmCall> calls) => new([.. calls]);

    /// <summary>
    /// One chat row per prompt and model, ordered by prompt then model (ordinal), then one embeddings row per model, each
    /// priced from <paramref name="pricing"/>.
    /// </summary>
    public IReadOnlyList<UsageRow> Rows(PricingFile? pricing) =>
    [
        .. ByPromptAndModel
            .OrderBy(entry => entry.Key.Prompt, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Model, StringComparer.Ordinal)
            .Select(entry => Row(UsageOperation.Chat, entry.Key.Prompt, entry.Key.Model, entry.Value, pricing)),
        .. EmbeddingsByModel
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => Row(UsageOperation.Embeddings, null, entry.Key, entry.Value, pricing)),
    ];

    private static UsageRow Row(UsageOperation operation, string? prompt, string model, TokenCount count, PricingFile? pricing) =>
        new UsageRow(operation, prompt, model, count.Calls, count.InputTokens, count.OutputTokens, null, count.IncompleteCalls)
            .Price(pricing);

    private static Dictionary<TKey, TokenCount> Sum<TKey>(IReadOnlyList<LlmCall> calls, Func<LlmCall, TKey> key)
        where TKey : notnull =>
        calls.GroupBy(key).ToDictionary(
            group => group.Key,
            group => new TokenCount(
                group.Count(),
                group.Sum(call => call.InputTokens ?? 0),
                group.Sum(call => call.OutputTokens ?? 0),
                group.Count(call => call.IsIncomplete)));
}

/// <param name="InputTokens">The input tokens the calls reported; a call that reported none adds nothing.</param>
/// <param name="IncompleteCalls">How many of the calls left a token count unreported (<see cref="LlmCall.IsIncomplete"/>).</param>
internal sealed record TokenCount(int Calls, long InputTokens, long OutputTokens, int IncompleteCalls = 0);