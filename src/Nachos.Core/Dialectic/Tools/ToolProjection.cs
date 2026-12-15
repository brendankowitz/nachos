using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Memory;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// The only shape in which a stored row reaches the model or the evidence: never an embedding, internal metadata, or a
/// premise id outside the request's collection and policy.
/// </summary>
public static class ToolProjection
{
    /// <summary>
    /// <paramref name="conclusions"/> with only the premises the request may read: those one authorized read of the
    /// observer→observed collection, under the request policy, returns.
    /// </summary>
    public static Task<IReadOnlyList<ProjectedConclusion>> ProjectAsync(
        ConclusionService service,
        DialecticToolContext context,
        IReadOnlyList<ConclusionRecord> conclusions,
        CancellationToken ct) =>
        ProjectKnownAsync(service, context, conclusions, new Dictionary<string, bool>(), ct);

    /// <summary>
    /// As <see cref="ProjectAsync"/>, trusting <paramref name="checkedIds"/>: an id in it is readable when its value is
    /// true and is not read again.
    /// </summary>
    internal static async Task<IReadOnlyList<ProjectedConclusion>> ProjectKnownAsync(
        ConclusionService service,
        DialecticToolContext context,
        IReadOnlyList<ConclusionRecord> conclusions,
        IReadOnlyDictionary<string, bool> checkedIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conclusions);
        var unknown = conclusions.SelectMany(c => c.SourceIds).Where(id => !checkedIds.ContainsKey(id));
        var readable = await ReadAuthorizedAsync(service, context, unknown, ct).ConfigureAwait(false);
        bool Readable(string id) => checkedIds.TryGetValue(id, out var known) ? known : readable.ContainsKey(id);
        return [.. conclusions.Select(c => new ProjectedConclusion(c, [.. c.SourceIds.Where(Readable)]))];
    }

    /// <summary>A conclusion row: <c>{ id, level, content, created_at, session_id }</c>, and <c>source_ids</c> when asked.</summary>
    public static JsonObject Conclusion(ProjectedConclusion conclusion, bool includeSourceIds)
    {
        ArgumentNullException.ThrowIfNull(conclusion);
        var record = conclusion.Record;
        var row = new JsonObject
        {
            ["id"] = record.PublicId,
            ["level"] = ConclusionLevelNames.Of(record.Level),
            ["content"] = record.Content,
            ["created_at"] = JsonValue.Create(record.CreatedAt),
            ["session_id"] = record.SessionName,
        };
        if (includeSourceIds)
        {
            row["source_ids"] = new JsonArray([.. conclusion.SourceIds.Select(id => JsonValue.Create(id))]);
        }

        return row;
    }

    /// <summary>A message row: <c>{ id, session_id, peer_id, created_at, content }</c>.</summary>
    public static JsonObject Message(MessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new JsonObject
        {
            ["id"] = message.PublicId,
            ["session_id"] = message.SessionName,
            ["peer_id"] = message.PeerName,
            ["created_at"] = JsonValue.Create(message.CreatedAt),
            ["content"] = message.Content,
        };
    }

    /// <summary>
    /// The conclusions among <paramref name="ids"/> that are in the observer→observed collection and visible under the
    /// request policy, by id. An id it leaves out is missing, deleted, in another collection or not visible.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, ConclusionRecord>> ReadAuthorizedAsync(
        ConclusionService service, DialecticToolContext context, IEnumerable<string> ids, CancellationToken ct)
    {
        var readable = new Dictionary<string, ConclusionRecord>(StringComparer.Ordinal);
        // One page holds a whole chunk, because each id matches at most one conclusion.
        foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(PageRequest.MaxSize))
        {
            var listed = new FilterNode.Field(FilterColumns.PublicId, FilterOp.In, new JsonArray([.. chunk.Select(id => JsonValue.Create(id))]));
            var page = await service.ListAsync(context.WorkspaceName, context.Policy,
                    ConclusionCollection.Filter(context.ObserverName, context.ObservedName, listed),
                    new PageRequest(Size: PageRequest.MaxSize), ct)
                .ConfigureAwait(false);
            foreach (var conclusion in page.Items)
            {
                readable[conclusion.PublicId] = conclusion;
            }
        }

        return readable;
    }
}
