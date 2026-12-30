using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

/// <summary>The tools about what was concluded from messages.</summary>
internal sealed class ConclusionTools(ToolClient client)
{
    private const string Sources = " The sources of each conclusion are not included; conclusion_get reads them.";

    [McpServerTool(Name = "conclusion_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/conclusions/list")]
    [Description("Lists the conclusions of a workspace, one page at a time, in the order they were created. A conclusion is a statement that one peer (observer_id) holds about another or itself (observed_id)." + Sources + Listing.LongPage)]
    public async Task<CallToolResult> ConclusionListAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description(Listing.PageText)] int page = 1,
        [Description(Listing.SizeText), Range(1, Listing.MaxSize)] int size = Listing.DefaultSize,
        [Description(Listing.ReverseText)] bool reverse = false,
        [Description(Listing.ConclusionFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = Listing.Page(page, size, reverse);
        var conclusions = await client.CallAsync(c => c.ListConclusionsAsync(workspace_id, filters, request, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Paged(new() { ["workspace_id"] = workspace_id }, "conclusions", conclusions, Listing.Conclusion);
    }

    [McpServerTool(Name = "conclusion_query", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/conclusions/query")]
    [Description("Finds the conclusions of a workspace closest in meaning to a text, closest first. Use filters to search what one peer holds (observer_id) or what is held about one peer (observed_id)." + Sources + Listing.LongMatches)]
    public async Task<CallToolResult> ConclusionQueryAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The text to compare the conclusions with."), MaxLength(Listing.MaxQueryCharacters)] string query,
        [Description(Listing.LimitText), Range(1, Listing.MaxSize)] int limit = Listing.DefaultLimit,
        [Description(Listing.ConclusionFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ConclusionQuery(query, Listing.AtMost(Listing.MaxSize, limit, "limit"), Filters: filters);
        var found = await client.CallAsync(c => c.QueryConclusionsAsync(workspace_id, request, cancellationToken), renamed: ("top_k", "limit"))
            .ConfigureAwait(false);
        return Listing.Entries(new() { ["workspace_id"] = workspace_id }, "conclusions", found, Listing.Conclusion);
    }

    [McpServerTool(Name = "conclusion_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Workspace + "/conclusions/{conclusion_id}")]
    [Description("Reads one conclusion with its sources: source_ids are the conclusions it was reasoned from, and source_message_ids the messages it was drawn from (null when they are not known).")]
    public async Task<CallToolResult> ConclusionGetAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The conclusion id, as conclusion_list and conclusion_query give it.")] string conclusion_id,
        CancellationToken cancellationToken = default)
    {
        var conclusion = await client.CallAsync(c => c.GetConclusionAsync(workspace_id, conclusion_id, cancellationToken))
            .ConfigureAwait(false);
        var data = Listing.Conclusion(conclusion);
        data.Insert(0, "workspace_id", workspace_id);
        data["source_ids"] = JsonSerializer.SerializeToNode(conclusion.SourceIds);
        data["source_message_ids"] = JsonSerializer.SerializeToNode(conclusion.SourceMessageIds);
        return ToolResult.Success(data, "source_message_ids", "source_ids", "content");
    }

    [McpServerTool(Name = "conclusion_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/conclusions")]
    [IfUnanswered("conclusion_list with reverse set to true shows the newest conclusions. Repeating the call stores them twice if they are there.")]
    [Description("Stores conclusions that you state yourself, instead of having them drawn from messages: all of them or, if one is refused, none. The peers and sessions they name must exist. Repeating the call stores them again. The result gives the ids in the order of your list, not the text." + Listing.LargeBatch)]
    public async Task<CallToolResult> ConclusionCreateAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The conclusions."), Length(1, 100)] ConclusionInput[] conclusions,
        CancellationToken cancellationToken = default)
    {
        ConclusionCreate[] batch = [.. ToolInputs.Entries(conclusions, "conclusions")
            .Select(conclusion => new ConclusionCreate(conclusion.Content, conclusion.ObserverId, conclusion.ObservedId, conclusion.SessionId))];
        var stored = await client.CallAsync(c => c.CreateConclusionsAsync(workspace_id, batch, cancellationToken)).ConfigureAwait(false);
        return Listing.Entries(new() { ["workspace_id"] = workspace_id }, "conclusions", stored, conclusion => new()
        {
            ["id"] = conclusion.Id,
            ["created_at"] = conclusion.CreatedAt,
        });
    }

    [McpServerTool(Name = "conclusion_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [RestRoute("DELETE", Routes.Workspace + "/conclusions/{conclusion_id}")]
    [OffByDefault(ToolSwitch.Deletes)]
    [IfUnanswered("conclusion_get finds no conclusion that is deleted. Repeating the call changes nothing more.")]
    [Description("Deletes a conclusion for good, and with it every conclusion that was reasoned only from it. A model may then update the peer cards concerned, in the background, which costs tokens. A conclusion that does not exist is no error: the result is the same.")]
    public async Task<CallToolResult> ConclusionDeleteAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The conclusion id, as conclusion_list and conclusion_query give it.")] string conclusion_id,
        CancellationToken cancellationToken = default)
    {
        await client.CallAsync(c => c.DeleteConclusionAsync(workspace_id, conclusion_id, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new() { ["workspace_id"] = workspace_id, ["conclusion_id"] = conclusion_id });
    }
}
