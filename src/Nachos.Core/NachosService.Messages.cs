using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Json;
using Nachos.Core.Configuration;
using Nachos.Core.Idempotency;
using Nachos.Core.Memory;
using Nachos.Core.Validation;

namespace Nachos.Core;

public sealed partial class NachosService
{
    // Metadata is independently limited to64 containers. Its envelope adds root, messages array and message object.
    private static readonly JsonSerializerOptions MessageJson = new() { MaxDepth = StrictJsonData.DefaultMaxDepth + 3 };

    /// <summary>
    /// Projects a messages envelope with every declared field (content, peer_id, metadata, configuration, created_at),
    /// including explicit nulls. Configuration likewise includes all its declared nullable fields.
    /// The original metadata is normalized before serialization; this projection shares the captured-response path.
    /// </summary>
    public async Task<IReadOnlyList<Message>> CreateMessagesAsync(string workspaceId, string sessionId,
        IReadOnlyList<MessageCreate> messages, string? idempotencyKey = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        JsonArray? items = null;
        if (messages is not null)
        {
            items = [];
            foreach (var message in messages)
            {
                // Keep typed ID failures domain-shaped before raw wire-schema checks classify nulls and missing fields.
                if (message is not null) IdValidator.Validate(message.PeerId, "peer_id");
                items.Add(message is null ? null : new JsonObject
                {
                    ["content"] = StrictJsonData.ToCanonical(JsonValue.Create(message.Content)),
                    ["peer_id"] = message.PeerId,
                    ["metadata"] = Canonical(message.Metadata),
                    ["configuration"] = ConfigurationJson.Project(message.Configuration),
                    ["created_at"] = message.CreatedAt,
                });
            }
        }
        var body = JsonSerializer.SerializeToElement(new JsonObject { ["messages"] = items }, MessageJson);
        var response = await CreateMessagesResponseAsync(workspaceId, sessionId, body, idempotencyKey, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Message[]>(response.Body, MessageJson)
            ?? throw new InvalidOperationException("The captured message response must be an array.");
    }

    /// <summary>
    /// One validation, token-counting, atomic append and replay path for trusted in-process and authorized HTTP callers.
    /// The unchanged original envelope determines identity, including unknown fields and null-versus-omitted fields.
    /// All string values and property names are Unicode-validated before hashing, token counting or store access.
    /// Both HTTP aliases use POST /v3/workspaces/{w}/sessions/{s}/messages with the resolved w and s values.
    /// </summary>
    public async Task<CapturedResponse> CreateMessagesResponseAsync(string workspaceId, string sessionId,
        JsonElement requestBody, string? idempotencyKey, CancellationToken ct)
    {
        Validate(ct, (workspaceId, "workspace_id"), (sessionId, "session_id"));
        ValidateIdempotencyKey(idempotencyKey);
        JsonUnicodeValidator.Validate(requestBody);
        var messages = MessageEnvelopeReader.Read(requestBody, MessageJson);
        validator.ValidateMessages(messages);
        var session = await RequireSession(workspaceId, sessionId, ct).ConfigureAwait(false);
        // Bound to the session's incarnation, so a key replayed after the session is deleted and recreated under the same
        // name never returns the deleted session's messages. The store re-checks the incarnation inside the append.
        var hash = idempotencyKey is null ? null : RequestHasher.Hash("POST",
            "/v3/workspaces/{w}/sessions/{s}/messages",
            new Dictionary<string, string>
            {
                ["w"] = workspaceId,
                ["s"] = sessionId,
                ["s.uid"] = ResourceUid.ForSession(workspaceId, sessionId, session.CreatedAt),
            },
            CanonicalJson.Serialize(requestBody));
        return await AppendMessagesAsync(workspaceId, sessionId, session, messages, hash, idempotencyKey, null, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Appends validated messages in one transaction with their derivation, summary and idempotency records, or replays
    /// the response the key already holds.
    /// </summary>
    private async Task<CapturedResponse> AppendMessagesAsync(string workspaceId, string sessionId, SessionRecord session,
        IReadOnlyList<MessageCreate> messages, string? hash, string? idempotencyKey,
        Func<int, JsonObject>? internalMetadata, CancellationToken ct)
    {
        var workspace = await store.Workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        var inherited = configurationResolver.Resolve(workspace?.Configuration, session.Configuration);
        var derive = ResolveDeriveIntents(inherited, messages);
        var summary = ResolveSummaryIntent(inherited);

        NewMessage[]? pending = null;
        IReadOnlyList<IReadOnlyList<string>>? chunks = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (idempotencyKey is not null &&
                await ReplayAsync(workspaceId, idempotencyKey, hash!, ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }

            pending ??= messages.Select((m, i) => new NewMessage(m.PeerId, m.Content, tokenCounter.Count(m.Content, ct),
                m.Metadata, m.CreatedAt)
            {
                InternalMetadata = internalMetadata?.Invoke(i),
            }).ToArray();
            chunks ??= chunker is null ? null : messages.Select(m => chunker.Chunk(m.Content, ct)).ToArray();
            string? captured = null;
            var write = idempotencyKey is null ? null : new IdempotencyWrite(idempotencyKey, hash!, 201,
                rows => captured = SerializeMessages(rows), TimeSpan.FromHours(24))
            {
                SessionCreatedAt = session.CreatedAt,
            };
            try
            {
                var rows = await store.Messages.AppendAsync(
                    workspaceId, sessionId, new MessageAppend(pending, write, derive, chunks, summary), ct).ConfigureAwait(false);
                return new(201, write is null ? SerializeMessages(rows) :
                    captured ?? throw new InvalidOperationException("The store did not capture the response inside the append."));
            }
            catch (IdempotencyDuplicateException) when (idempotencyKey is not null)
            {
                // The next read returns the winner, or null if it expired/disappeared. Only a live hash can conflict.
                await Task.Yield();
            }
        }
    }

    private static void ValidateIdempotencyKey(string? idempotencyKey)
    {
        if (idempotencyKey is not null &&
            (idempotencyKey.Length is < 1 or > 255 || idempotencyKey.Any(c => !char.IsAscii(c))))
        {
            throw new NachosValidationException("Idempotency-Key must contain 1 to 255 ASCII characters.");
        }
    }

    /// <summary>The response stored under the key, or null when none is live.</summary>
    /// <exception cref="IdempotencyKeyReusedException">The key was used with a different request.</exception>
    private async Task<CapturedResponse?> ReplayAsync(string workspaceId, string idempotencyKey, string hash, CancellationToken ct)
    {
        var existing = await store.Idempotency.TryGetAsync(workspaceId, idempotencyKey, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        return string.Equals(existing.RequestHash, hash, StringComparison.Ordinal)
            ? new CapturedResponse(existing.ResponseStatus, existing.ResponseBody)
            : throw new IdempotencyKeyReusedException("Idempotency-Key was already used with a different request.");
    }

    /// <summary>
    /// Each message's derivation decision: its <c>reasoning.enabled</c> resolved message over session over workspace
    /// over global (unset means enabled), together with the message's own reasoning block, which the work item snapshots.
    /// Workspace and session configuration are read once, before the append; a concurrent configuration change may or may
    /// not apply to a request already past this point.
    /// </summary>
    private static DeriveIntent[] ResolveDeriveIntents(ResolvedConfiguration inherited, IReadOnlyList<MessageCreate> messages) =>
    [
        .. messages.Select(message =>
        {
            var own = message.Configuration?.Reasoning;
            return new DeriveIntent(own?.Enabled ?? inherited.Reasoning.Enabled.Value ?? true, own?.Enabled, own?.CustomInstructions);
        }),
    ];

    /// <summary>The session's resolved summary intervals, or null when summaries are disabled (unset means enabled).</summary>
    private static SummaryIntent? ResolveSummaryIntent(ResolvedConfiguration resolved) =>
        resolved.Summary.Enabled.Value == false
            ? null
            : new SummaryIntent(resolved.Summary.MessagesPerShortSummary.Value, resolved.Summary.MessagesPerLongSummary.Value);

    private static string SerializeMessages(IReadOnlyList<MessageRecord> rows) =>
        JsonSerializer.Serialize(rows.Select(Map).ToArray(), MessageJson);
}
