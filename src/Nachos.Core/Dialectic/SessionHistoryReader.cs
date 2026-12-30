using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Search;
using Nachos.Core.Tokens;

namespace Nachos.Core.Dialectic;

/// <summary>
/// The session history a chat that names a session sends the model (D9): the newest messages of that session the
/// observer saw, whole, within <see cref="DialecticSettings.SessionHistoryTokens"/> and what remains of the request's
/// <see cref="InputBudget"/>, in ascending <c>Seq</c> (oldest first). Never the session summary, which cannot be
/// attributed to the observer's membership windows.
/// </summary>
/// <remarks>
/// Messages are read through <see cref="HybridSearchService.ListAsync"/> in the observer's perspective
/// (<see cref="MessageSearchScope.PeerPerspective"/>) under the request policy, so a message the observer did not see is
/// never read. The reader charges each message it keeps, measured on its <see cref="ToolProjection.Message"/> row as the
/// input document renders it; it records no evidence, because the caller may still remove a message when it counts the
/// whole document. Scoped, like the search service it reads through.
/// </remarks>
public sealed class SessionHistoryReader
{
    /// <summary>How many messages one read of the session returns.</summary>
    public const int PageSize = 100;

    // As the input document renders its rows, so the tokens charged are the tokens sent.
    private static readonly JsonSerializerOptions ModelText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IMemoryStore _store;
    private readonly HybridSearchService _search;
    private readonly ITokenCounter _tokenCounter;
    private readonly int _maxTokens;

    public SessionHistoryReader(
        IMemoryStore store, HybridSearchService search, IOptions<NachosOptions> options, ITokenCounter tokenCounter)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenCounter);
        _store = store;
        _search = search;
        _tokenCounter = tokenCounter;
        _maxTokens = options.Value.Dialectic.SessionHistoryTokens;
    }

    /// <summary>
    /// The newest messages of <paramref name="request"/>'s session that the observer saw, in ascending <c>Seq</c>, each
    /// charged to <paramref name="budget"/>. Reading stops at the first message, newest first, that would pass the
    /// history limit or what remains of the budget, so the history is a whole, unbroken tail of what the observer saw.
    /// Without a session it is empty and charges nothing.
    /// </summary>
    /// <exception cref="NotFoundException">The named session does not exist.</exception>
    public async Task<IReadOnlyList<MessageRecord>> ReadAsync(DialecticRequest request, InputBudget budget, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(budget);
        if (request.SessionName is not { } session)
        {
            return [];
        }

        _ = await _store.Sessions.GetAsync(request.WorkspaceName, session, ct).ConfigureAwait(false)
            ?? throw new NotFoundException("Session not found.");
        var inSession = new MessageSearchRequest(request.WorkspaceName, new MessageSearchScope.PeerPerspective(request.ObserverName),
            new FilterNode.Field(FilterColumns.SessionId, FilterOp.Eq, JsonValue.Create(session)));
        var kept = new List<MessageRecord>();
        var spent = 0;
        var window = new MessageWindow.SeqRange(session, 0, long.MaxValue, NewestFirst: true);
        while (true)
        {
            var page = await _search.ListAsync(inSession, window, PageSize, request.Policy, ct).ConfigureAwait(false);
            foreach (var message in page)
            {
                var tokens = _tokenCounter.Count(ToolProjection.Message(message).ToJsonString(ModelText), ct);
                if (spent + tokens > _maxTokens || !budget.TryCharge(tokens))
                {
                    return Chronological(kept);
                }

                spent += tokens;
                kept.Add(message);
            }

            // A short page is the session's oldest; so is one the policy's second check thinned, which only shortens the history.
            // With nothing left of either limit, no row fits (a row is never free), so the next page is not read.
            if (page.Count < PageSize || spent == _maxTokens || budget.Remaining == 0)
            {
                return Chronological(kept);
            }

            window = window with { ToSeq = page[^1].Seq - 1 };
        }
    }

    private static List<MessageRecord> Chronological(List<MessageRecord> newestFirst)
    {
        newestFirst.Reverse();
        return newestFirst;
    }
}
