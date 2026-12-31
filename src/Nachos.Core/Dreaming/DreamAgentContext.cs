using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Memory;

namespace Nachos.Core.Dreaming;

/// <summary>
/// What one dream specialist run reads: the collection, the request's optional session scope (D29), the visibility policy
/// every read takes, and the card the agent starts from.
/// </summary>
/// <remarks>
/// The policy is the one the run reads as the observer (M4 D8). The session scope narrows two tools only
/// (<see cref="DreamToolset"/>); it never widens the policy.
/// </remarks>
public sealed class DreamAgentContext
{
    // Model-bound text, as the Deriver writes it: an escape spends budget on no information.
    private static readonly JsonSerializerOptions ModelText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A context over <paramref name="card"/>, the collection's live card (the begin-time card, or the one an earlier phase
    /// committed), or null when there is none.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="card"/> belongs to another workspace or collection.</exception>
    public DreamAgentContext(DreamRequest request, PeerCardRecord? card, VisibilityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        if (card is not null && (card.WorkspaceName != request.WorkspaceName || card.ObserverName != request.ObserverName
            || card.ObservedName != request.ObservedName))
        {
            throw new ArgumentException("The card is not the card of the dream's collection.", nameof(card));
        }

        Request = request;
        Policy = policy;
        // A rebuild starts from no card (§11.10); a card the policy hides (§11.8) never reaches the model.
        CardEntries = request.Rebuild || !policy.IncludesPeerCard ? null : card?.Entries;
    }

    public DreamRequest Request { get; }

    public string WorkspaceName => Request.WorkspaceName;

    public string ObserverName => Request.ObserverName;

    public string ObservedName => Request.ObservedName;

    /// <summary>The session the request is scoped to, or null.</summary>
    public string? SessionName => Request.SessionName;

    public VisibilityPolicy Policy { get; }

    /// <summary>
    /// Whether the specialist may be offered <c>update_peer_card</c>: the run's <see cref="DreamRunContext.MayWriteCard"/>,
    /// the workspace's resolved <c>peer_card.create</c>. It does not change <see cref="ToUserMessage"/>.
    /// </summary>
    public bool MayWriteCard { get; init; } = true;

    /// <summary>The run's <see cref="DreamSnapshot.CoversDeletion"/>: in a card refresh, the entries that lost evidence may then be dropped without evidence.</summary>
    public bool CoversDeletion { get; init; }

    /// <summary>The run's <see cref="DreamSnapshot.CardEntriesLostEvidence"/>.</summary>
    public IReadOnlyList<string> CardEntriesLostEvidence { get; init; } = [];

    /// <summary>
    /// The entries of <see cref="CardEntries"/> that a card refresh covering a deletion must cite again or leave out; empty
    /// for any other run, whose entries all follow the ordinary rules.
    /// </summary>
    internal IReadOnlyList<string> EntriesToReSupport =>
        CoversDeletion && Request.Type == DreamType.CardRefresh && CardEntries is not null
            ? [.. CardEntries.Intersect(CardEntriesLostEvidence, StringComparer.Ordinal)]
            : [];

    /// <summary>
    /// The card entries the agent starts from, or null when it starts from no card: there is none, the request rebuilds it,
    /// or the policy hides cards.
    /// </summary>
    public IReadOnlyList<string>? CardEntries { get; }

    /// <summary>What this run has staged for removal from the card.</summary>
    internal CardRemovalTally CardRemovals { get; init; } = new();

    /// <summary>What this run's read tools have shown the model (<see cref="DreamToolset"/> records it).</summary>
    internal EvidenceCollector Reads { get; } = new(traceId: null);

    /// <summary>
    /// The first user message of the run: one JSON document of the peers, the session scope, the rebuild flag and the card.
    /// It holds nothing else, so it holds nothing the observer could not read.
    /// </summary>
    public string ToUserMessage()
    {
        var message = new JsonObject
        {
            ["observer"] = ObserverName,
            ["observed"] = ObservedName,
            ["session_id"] = SessionName,
            ["rebuild"] = Request.Rebuild,
            ["peer_card"] = CardEntries is null ? null : new JsonArray([.. CardEntries.Select(entry => JsonValue.Create(entry))]),
        };
        if (EntriesToReSupport is { Count: > 0 } lost)
        {
            message["entries_that_lost_evidence"] = new JsonArray([.. lost.Select(entry => JsonValue.Create(entry))]);
        }

        return message.ToJsonString(ModelText);
    }
}
