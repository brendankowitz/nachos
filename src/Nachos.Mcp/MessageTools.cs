using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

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
    [Description("Reads one message of a session with its text and its metadata. A very long text can be shortened; cut then names content.")]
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
        data["metadata"] = message.Metadata.DeepClone();
        return ToolResult.Success(data, "metadata", "content");
    }

    [McpServerTool(Name = "message_add", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [RestRoute("POST", Routes.Session + "/messages")]
    [IfUnanswered("message_list with reverse set to true shows the newest messages. Repeating the call stores them twice if they are there, unless this call had an idempotency_key and the next one has the same.")]
    [Description("Adds messages to a session, in the order given: all of them or, if one is refused, none. Conclusions are drawn from them later, in the background. Repeating the call stores the messages twice, unless both calls have the same idempotency_key. The result gives the id of each message, not its text." + Listing.LargeBatch)]
    public async Task<CallToolResult> MessageAddAsync(
        [Description("The workspace id.")] string workspace_id,
        [Description("The session id.")] string session_id,
        [Description("The messages."), Length(1, 100)] MessageInput[] messages,
        [Description("A text of your choice, 1 to 255 ASCII characters, that names this call and no other in the workspace. Within 24 hours, the same call with the same key stores nothing more and gives the same result; another call with that key is refused.")] string? idempotency_key = null,
        CancellationToken cancellationToken = default)
    {
        // Such a text cannot be a header, which is how REST takes the key. The other rules are REST's to apply.
        if (idempotency_key is not null && (string.IsNullOrWhiteSpace(idempotency_key) ||
            idempotency_key.Any(character => char.IsControl(character) || !char.IsAscii(character))))
        {
            throw new NachosValidationException("idempotency_key must contain 1 to 255 ASCII characters, not only spaces and no control characters.");
        }

        MessageCreate[] batch = [.. ToolInputs.Entries(messages, "messages")
            .Select(message => new MessageCreate(message.Content, message.PeerId, message.Metadata, CreatedAt: message.Moment()))];
        var stored = await client.CallAsync(c => c.CreateMessagesAsync(workspace_id, session_id, batch, idempotency_key, cancellationToken))
            .ConfigureAwait(false);
        return Listing.Entries(new() { ["workspace_id"] = workspace_id, ["session_id"] = session_id }, "messages", stored, message => new()
        {
            ["id"] = message.Id,
            ["peer_id"] = message.PeerId,
            ["created_at"] = message.CreatedAt,
            ["token_count"] = message.TokenCount,
        });
    }
}
