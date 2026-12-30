using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;

namespace Nachos.Mcp;

/// <summary>The tools about a whole workspace.</summary>
internal sealed class WorkspaceTools(ToolClient client)
{
    [McpServerTool(Name = "workspace_queue_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Workspace + "/queue/status")]
    [Description("Shows how much of a workspace's background reasoning is done: total, completed, in-progress and pending work items, overall and per session. Use it to check whether recent messages have been processed into memory yet.")]
    public async Task<CallToolResult> WorkspaceQueueStatusAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("Count only work for this observing peer.")] string? observer_id = null,
        [Description("Count only work on messages this peer sent.")] string? sender_id = null,
        [Description("Count only work in this session.")] string? session_id = null,
        CancellationToken cancellationToken = default)
    {
        var status = await client.CallAsync(c =>
            c.GetQueueStatusAsync(workspace_id, observer_id, sender_id, session_id, cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["total_work_units"] = status.TotalWorkUnits,
            ["completed_work_units"] = status.CompletedWorkUnits,
            ["in_progress_work_units"] = status.InProgressWorkUnits,
            ["pending_work_units"] = status.PendingWorkUnits,
            ["sessions"] = JsonSerializer.SerializeToNode(status.Sessions),
        }, "sessions");
    }

    [McpServerTool(Name = "workspace_inspect", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/peers/list")]
    [RestRoute("POST", Routes.Workspace + "/sessions/list")]
    [RestRoute("POST", Routes.Workspace + "/conclusions/list")]
    [RestRoute("GET", Routes.Workspace + "/queue/status")]
    [Description("Gives an overview of a workspace in numbers: how many peers, sessions and conclusions it holds, and how much background reasoning is done and still to do. The numbers are read one after another, so they can differ a little while the workspace is in use. Metadata and configuration are not included.")]
    public async Task<CallToolResult> WorkspaceInspectAsync(
        [Description("The workspace id.")] string workspace_id,
        CancellationToken cancellationToken = default)
    {
        // Only the totals are wanted, and a page has at least one entry.
        var one = new PageRequest(Size: 1);
        var peers = await client.CallAsync(c => c.ListPeersAsync(workspace_id, null, null, one, cancellationToken)).ConfigureAwait(false);
        var sessions = await client.CallAsync(c => c.ListSessionsAsync(workspace_id, null, one, cancellationToken)).ConfigureAwait(false);
        var conclusions = await client.CallAsync(c => c.ListConclusionsAsync(workspace_id, null, one, cancellationToken)).ConfigureAwait(false);
        var queue = await client.CallAsync(c => c.GetQueueStatusAsync(workspace_id, ct: cancellationToken)).ConfigureAwait(false);
        return ToolResult.Success(new JsonObject
        {
            ["workspace_id"] = workspace_id,
            ["total_peers"] = peers.Total,
            ["total_sessions"] = sessions.Total,
            ["total_conclusions"] = conclusions.Total,
            ["total_work_units"] = queue.TotalWorkUnits,
            ["completed_work_units"] = queue.CompletedWorkUnits,
            ["in_progress_work_units"] = queue.InProgressWorkUnits,
            ["pending_work_units"] = queue.PendingWorkUnits,
        });
    }

    [McpServerTool(Name = "workspace_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/search")]
    [Description("Searches the messages of all sessions in a workspace by meaning and by words, best matches first. Message metadata is not included; message_get reads it." + Listing.LongMatches)]
    public async Task<CallToolResult> WorkspaceSearchAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The text to search for."), MaxLength(Listing.MaxQueryCharacters)] string query,
        [Description(Listing.LimitText), Range(1, Listing.MaxSize)] int limit = Listing.DefaultLimit,
        [Description(Listing.MessageFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var options = new WorkspaceMessageSearchOptions(query, Listing.AtMost(Listing.MaxSize, limit, "limit"), filters);
        var found = await client.CallAsync(c => c.SearchWorkspaceAsync(workspace_id, options, cancellationToken)).ConfigureAwait(false);
        return Listing.Entries(new() { ["workspace_id"] = workspace_id }, "messages", found, Listing.MessageOfAnySession);
    }

    [McpServerTool(Name = "workspace_schedule_dream", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [RestRoute("POST", Routes.Workspace + "/schedule_dream")]
    [OffByDefault(ToolSwitch.Dreams)]
    [IfUnanswered("workspace_queue_status counts a dream as pending or in progress until it has run. Repeating the call queues nothing more until then, and another dream after that.")]
    [Description("Schedules a dream: a model reasons over what one peer knows about another, or about itself. It runs later, in the background, and costs tokens. It can add conclusions, delete conclusions and rewrite the peer card. One dream at most waits for each dream_type, observer and observed, and another request joins it: requests for different sessions become one for all sessions, and a request for one session changes nothing if the waiting dream is for all. Deleting a conclusion with the same observer and observed makes a waiting card_refresh one for all sessions too. A request made while such a dream runs queues nothing. The result says that the request was accepted, not that the dream has run.")]
    public async Task<CallToolResult> WorkspaceScheduleDreamAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("omni reasons over the conclusions and then updates the peer card; card_refresh only updates the peer card."), AllowedValues("omni", "card_refresh")] string dream_type,
        [Description("The peer whose knowledge it is.")] string observer,
        [Description("The peer that the knowledge is about. Leave it out for what the observer knows about itself.")] string? observed = null,
        [Description("Writes the peer card anew from the conclusions there are now, instead of updating it. Only for card_refresh.")] bool rebuild = false,
        [Description("Read only this session's messages and, for omni, its recent conclusions. A search in the conclusions still finds those of every session.")] string? session_id = null,
        CancellationToken cancellationToken = default)
    {
        var type = dream_type switch
        {
            "omni" => DreamType.Omni,
            "card_refresh" => DreamType.CardRefresh,
            _ => throw new NachosValidationException("dream_type must be omni or card_refresh."),
        };
        await client.CallAsync(c => c.ScheduleDreamAsync(workspace_id, type, observer, observed, rebuild, session_id, cancellationToken))
            .ConfigureAwait(false);
        // No session, because the dream that is waiting may be for all of them.
        return ToolResult.Success(new()
        {
            ["workspace_id"] = workspace_id,
            ["dream_type"] = dream_type,
            ["observer"] = observer,
            ["observed"] = observed ?? observer,
            ["accepted"] = true,
        });
    }
}
