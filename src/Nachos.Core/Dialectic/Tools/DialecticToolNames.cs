namespace Nachos.Core.Dialectic.Tools;

/// <summary>The names of the dialectic tools, as the model and the reasoning-level settings name them.</summary>
public static class DialecticToolNames
{
    public const string SearchConclusions = "search_conclusions";
    public const string GetReasoningChain = "get_reasoning_chain";
    public const string SearchMessages = "search_messages";
    public const string GrepMessages = "grep_messages";
    public const string GetMessagesByDateRange = "get_messages_by_date_range";
    public const string SearchMessagesTemporal = "search_messages_temporal";
    public const string GetConclusionContext = "get_conclusion_context";

    /// <summary>
    /// Every tool, in a fixed order. <see cref="DialecticToolset.For"/> offers tools in the order its caller lists
    /// them, not in this order.
    /// </summary>
    public static IReadOnlyList<string> All { get; } =
    [
        SearchConclusions,
        GetReasoningChain,
        SearchMessages,
        GrepMessages,
        GetMessagesByDateRange,
        SearchMessagesTemporal,
        GetConclusionContext,
    ];

    /// <summary>The tools of the <c>minimal</c> reasoning level.</summary>
    public static IReadOnlyList<string> Minimal { get; } = [SearchConclusions, SearchMessages];
}
