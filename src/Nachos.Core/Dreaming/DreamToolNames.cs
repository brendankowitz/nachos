namespace Nachos.Core.Dreaming;

/// <summary>
/// The names of the dream agents' tools, as the model calls them, and which agent may be offered which (D8).
/// </summary>
/// <remarks>
/// The table lists every D8 tool, including the mutation tools the omni dream adds; <see cref="DreamToolset.For"/> offers
/// only the tools a run binds, so a name here is the contract, not a promise that the tool is wired.
/// </remarks>
public static class DreamToolNames
{
    public const string GetRecentConclusions = "get_recent_conclusions";
    public const string SearchConclusions = "search_conclusions";
    public const string SearchMessages = "search_messages";
    public const string CreateDeductiveConclusions = "create_deductive_conclusions";
    public const string CreateInductiveConclusions = "create_inductive_conclusions";
    public const string DeleteConclusions = "delete_conclusions";
    public const string UpdatePeerCard = "update_peer_card";

    /// <summary>The read tools <see cref="DreamToolset"/> binds itself, in the order it offers them.</summary>
    public static IReadOnlyList<string> Discovery { get; } = [GetRecentConclusions, SearchConclusions, SearchMessages];

    /// <summary>Every dream tool.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        GetRecentConclusions,
        SearchConclusions,
        SearchMessages,
        CreateDeductiveConclusions,
        CreateInductiveConclusions,
        DeleteConclusions,
        UpdatePeerCard,
    ];

    private static readonly IReadOnlyList<string> Deduction =
        [GetRecentConclusions, SearchConclusions, SearchMessages, CreateDeductiveConclusions, DeleteConclusions, UpdatePeerCard];

    private static readonly IReadOnlyList<string> Induction =
        [GetRecentConclusions, SearchConclusions, SearchMessages, CreateInductiveConclusions, UpdatePeerCard];

    private static readonly IReadOnlyList<string> CardRefresh = [SearchConclusions, SearchMessages, UpdatePeerCard];

    /// <summary>The tools <paramref name="agent"/> may be offered, in the order they are offered (D8).</summary>
    /// <exception cref="ArgumentException"><paramref name="agent"/> is not one of <see cref="DreamAgentLoop.Agents"/>.</exception>
    public static IReadOnlyList<string> ForAgent(string agent) => agent switch
    {
        DreamAgentLoop.DeductionAgent => Deduction,
        DreamAgentLoop.InductionAgent => Induction,
        DreamAgentLoop.CardRefreshAgent => CardRefresh,
        _ => throw new ArgumentException($"'{agent}' is not a dream agent.", nameof(agent)),
    };
}
