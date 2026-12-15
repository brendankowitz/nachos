using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Core.Memory;
using Nachos.Core.Search;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// <c>get_conclusion_context</c>: a conclusion about the observed peer and the conversation it came from, the messages
/// around each message it was drawn from (D8).
/// </summary>
/// <remarks>
/// <para>
/// The conclusion must be in the observer→observed collection and visible under the request policy; any other is
/// reported exactly as a missing one, so the error discloses nothing. Its premises pass through
/// <see cref="ToolProjection.ProjectAsync"/>, so the evidence never lists a premise the request may not read.
/// </para>
/// <para>
/// Its source messages (<c>source_message_ids</c>, internal metadata that never reaches the model) are read in the
/// observer's perspective under the request policy, at most <see cref="MaxSources"/>, oldest first; then the messages
/// within <c>radius</c> of each, a distance in <c>Seq</c> in its session, read the same way. A source outside the
/// perspective is not returned, and neither is its window, even when a message near it is visible. The windows are listed
/// source by source, each in <c>Seq</c> order, not merged into one sorted list; overlapping windows list each message once.
/// </para>
/// </remarks>
public sealed class GetConclusionContextTool(ConclusionService conclusions, HybridSearchService search) : IDialecticTool
{
    /// <summary>The most source messages one call reads a window around.</summary>
    public const int MaxSources = 5;

    private const int MaxIdCharacters = 512;
    private const int MaxRadius = 5;
    private const int DefaultRadius = 2;

    public string Name => DialecticToolNames.GetConclusionContext;

    public string Description =>
        "Returns a conclusion about the peer and the conversation it was drawn from: for each of up to five messages it "
        + "rests on, oldest first,         that message and the messages within `radius` of its Seq in its session, in session "
        + "order. The windows follow one another rather than being merged into one sorted list, and a message in two "
        + "windows is listed once. Each message has its id, session, sender, creation time and content.";

    public JsonElement ParametersSchema { get; } = JsonElement.Parse(
        """
        {"type":"object","properties":{"conclusion_id":{"type":"string","minLength":1,"maxLength":512,"description":"The id of the conclusion to put in context."},"radius":{"type":"integer","minimum":0,"maximum":5,"default":2,"description":"How far from each source message's Seq, in its session, to include messages (Seq distance, before and after)."}},"required":["conclusion_id"],"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        ToolArguments.RejectUnknown(arguments, "conclusion_id", "radius");
        var id = ToolArguments.RequiredString(arguments, "conclusion_id", MaxIdCharacters);
        var radius = ToolArguments.OptionalInt(arguments, "radius", 0, MaxRadius, DefaultRadius);

        var conclusion = await conclusions.GetAsync(context.WorkspaceName, context.Policy, id, ct).ConfigureAwait(false);
        if (conclusion is null || conclusion.ObserverName != context.ObserverName || conclusion.ObservedName != context.ObservedName)
        {
            throw new ToolArgumentException($"No conclusion '{id}' is available.");
        }

        var projected = (await ToolProjection.ProjectAsync(conclusions, context, [conclusion], ct).ConfigureAwait(false)).Single();
        var messages = await ContextAsync(context, SourceMessageIds(conclusion), radius, ct).ConfigureAwait(false);
        return new ToolResult([projected.Record with { SourceIds = projected.SourceIds }], messages);
    }

    private async Task<IReadOnlyList<MessageRecord>> ContextAsync(
        DialecticToolContext context, IReadOnlyList<string> sourceIds, int radius, CancellationToken ct)
    {
        if (sourceIds.Count == 0)
        {
            return [];
        }

        var perspective = new MessageSearchScope.PeerPerspective(context.ObserverName);
        var cited = new FilterNode.Field(FilterColumns.PublicId, FilterOp.In, new JsonArray([.. sourceIds.Select(s => JsonValue.Create(s))]));
        var sources = await search.ListAsync(new MessageSearchRequest(context.WorkspaceName, perspective, cited),
            new MessageWindow.Time(null, null, NewestFirst: false), MaxSources, context.Policy, ct).ConfigureAwait(false);

        var everything = new MessageSearchRequest(context.WorkspaceName, perspective, null);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var messages = new List<MessageRecord>();
        foreach (var source in sources)
        {
            var window = new MessageWindow.SeqRange(source.SessionName, Math.Max(0, source.Seq - radius), source.Seq + radius, NewestFirst: false);
            var around = await search.ListAsync(everything, window, (2 * radius) + 1, context.Policy, ct).ConfigureAwait(false);
            messages.AddRange(around.Where(message => seen.Add(message.PublicId)));
        }

        return messages;
    }

    /// <summary>The ids of the messages the Deriver drew the conclusion from; none for one written through the API.</summary>
    private static IReadOnlyList<string> SourceMessageIds(ConclusionRecord conclusion) =>
        conclusion.InternalMetadata["source_message_ids"] is JsonArray ids
            ? [.. ids.Select(id => id!.GetValue<string>()).Distinct(StringComparer.Ordinal)]
            : [];
}
