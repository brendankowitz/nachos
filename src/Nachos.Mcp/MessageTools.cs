using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Nachos.Mcp;

/// <summary>The tools about the messages of a session.</summary>
internal sealed class MessageTools(ToolClient client)
{
    [McpServerTool(Name = "message_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("POST", Routes.Session + "/messages/list")]
    [Description("Lists the messages of a session, one page at a time, in the order they were added; set reverse for the newest first. Message metadata is not included; message_get reads it." + Listing.LongPage)]
    public async Task<CallToolResult> MessageListAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description(Listing.PageText)] int page = 1,
        [Description(Listing.SizeText), Range(1, Listing.MaxSize)] int size = Listing.DefaultSize,
        [Description(Listing.ReverseText)] bool reverse = false,
        [Description(Listing.MessageFilters)] JsonObject? filters = null,
        CancellationToken cancellationToken = default)
    {
        var request = Listing.Page(page, size, reverse);
        var messages = await client.CallAsync(c => c.ListMessagesAsync(workspace_id, session_id, filters, request, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Paged(new() { ["workspace_id"] = workspace_id, ["session_id"] = session_id }, "messages", messages, Listing.Message);
    }

    [McpServerTool(Name = "message_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [RestRoute("GET", Routes.Session + "/messages/{message_id}")]
    [Description("Reads one message of a session with its full text and its metadata.")]
    public async Task<CallToolResult> MessageGetAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The message id, as the lists and searches give it.")] string message_id,
        CancellationToken cancellationToken = default)
    {
        var message = await client.CallAsync(c => c.GetMessageAsync(workspace_id, session_id, message_id, cancellationToken))
            .ConfigureAwait(false);
        var data = Listing.MessageOfAnySession(message);
        data.Insert(0, "workspace_id", workspace_id);
        data["metadata"] = JsonSerializer.SerializeToNode(message.Metadata);
        return ToolResult.Success(data, "metadata", "content");
    }
}
