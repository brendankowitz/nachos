using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>What the list and search tools share: their limits, their texts and the shape of an entry.</summary>
internal static class Listing
{
    public const int DefaultSize = 20;
    public const int MaxSize = 50;
    public const int DefaultLimit = 10;

    /// <summary>REST's limit on a text to search with, which a test compares. Not for a GET route: see <see cref="InUrl"/>.</summary>
    public const int MaxQueryCharacters = 10_000;

    public const string PageText = "The page to read, from 1.";
    public const string SizeText = "The most entries on a page.";
    public const string ReverseText = "Whether to list the newest first instead of the oldest.";
    public const string LimitText = "The most entries to return.";
    /// <summary>For a text that REST takes in the URL, whose length the server limits as a whole and escaped.</summary>
    public const string InUrl = " Up to 400 characters always fit; a far longer text can be refused.";
    public const string LongPage = " When the page is too long for one result, its last entries are left out and omitted says how many; ask with a smaller size to read them all.";
    public const string LongMatches = " When the result is too long, the weakest matches are left out first and omitted says how many.";
    // Exact for each resource, which a test compares with REST: an ignored field widens the answer, so a caller must know.
    /// <summary>
    /// For a tool whose arguments may be larger than <c>/mcp</c> takes in one request. Over stdio only the REST API's own, higher
    /// limit applies.
    /// </summary>
    public const string LargeBatch = " A call that is larger than 2 MiB in all can be refused, so split a larger batch.";

    private const string Ignored = " Any other field is ignored.";
    private const string Operators = " A field takes a value or operators: ne and in (a list); contains and icontains for text; gt, gte, lt and lte for numbers and times.";
    private const string Metadata = " metadata takes an object of its keys, each with a value or operators.";
    private const string Lists = " AND, OR and NOT take lists of filters.";
    private const string RefusedSources = "source_ids and source_message_ids are refused.";
    private const string Level = " level takes a level name (explicit, deductive, inductive, contradiction), ne or in.";

    public const string PeerFilters = "A filter object. Fields: id (or peer_id), created_at, metadata." + Ignored + Operators + Metadata + Lists + " Example: {\"metadata\": {\"team\": \"support\"}}.";
    public const string SessionFilters = "A filter object. Fields: id (or session_id), peer_id (an active member), is_active, created_at, metadata." + Ignored + Operators + " is_active takes true, false or ne." + Metadata + Lists + " Example: {\"peer_id\": \"alice\", \"is_active\": true}.";
    public const string MessageFilters = "A filter object. Fields: id, peer_id, session_id, content, token_count, created_at, metadata." + Ignored + Operators + Metadata + Lists + " Example: {\"peer_id\": \"alice\", \"created_at\": {\"gte\": \"2026-01-01\"}}.";
    public const string ConclusionFilters = "A filter object. Fields: id, observer_id, observed_id, session_id, level, times_derived, created_at. " + RefusedSources + Ignored + Operators + Level + Lists + " Example: {\"observer_id\": \"alice\", \"level\": {\"in\": [\"explicit\", \"deductive\"]}}.";

    /// <summary>For a representation, whose observer and observed peer are arguments of the tool.</summary>
    public const string RepresentationFilters = "A filter object. Fields: id, session_id, level, times_derived, created_at. The peers are set by peer_id and target, so do not filter on observer_id or observed_id. " + RefusedSources + Ignored + Operators + Level + Lists + " Example: {\"level\": {\"in\": [\"explicit\", \"deductive\"]}}.";

    public static PageRequest Page(int page, int size, bool reverse = false) => new(page, AtMost(MaxSize, size, "size"), reverse);

    /// <summary>Holds for the result of one call; what REST itself refuses is left to it.</summary>
    public static int AtMost(int most, int value, string name) =>
        value <= most ? value : throw new NachosValidationException($"{name} must be at most {most}.");

    public static CallToolResult Paged<T>(JsonObject ids, string name, Page<T> page, Func<T, JsonObject> entry)
    {
        ids["page"] = page.PageNumber;
        ids["size"] = page.Size;
        ids["total"] = page.Total;
        ids["pages"] = page.Pages;
        return Entries(ids, name, page.Items, entry);
    }

    public static CallToolResult Entries<T>(JsonObject data, string name, IEnumerable<T> items, Func<T, JsonObject> entry)
    {
        data[name] = new JsonArray([.. items.Select(entry)]);
        return ToolResult.Success(data, name);
    }

    public static JsonObject Peer(Peer peer) => new() { ["id"] = peer.Id, ["created_at"] = peer.CreatedAt };

    public static JsonObject Session(Session session) => new()
    {
        ["id"] = session.Id,
        ["is_active"] = session.IsActive,
        ["created_at"] = session.CreatedAt,
    };

    /// <summary>A message where the result already names its session.</summary>
    public static JsonObject Message(Message message) => new()
    {
        ["id"] = message.Id,
        ["peer_id"] = message.PeerId,
        ["created_at"] = message.CreatedAt,
        ["token_count"] = message.TokenCount,
        ["content"] = message.Content,
    };

    public static JsonObject MessageOfAnySession(Message message)
    {
        var entry = Message(message);
        entry.Insert(1, "session_id", message.SessionId);
        return entry;
    }

    /// <summary>Without its sources, which conclusion_get gives.</summary>
    public static JsonObject Conclusion(Conclusion conclusion) => new()
    {
        ["id"] = conclusion.Id,
        ["observer_id"] = conclusion.ObserverId,
        ["observed_id"] = conclusion.ObservedId,
        ["session_id"] = conclusion.SessionId,
        ["level"] = conclusion.Level,
        ["times_derived"] = conclusion.TimesDerived,
        ["created_at"] = conclusion.CreatedAt,
        ["content"] = conclusion.Content,
    };
}
