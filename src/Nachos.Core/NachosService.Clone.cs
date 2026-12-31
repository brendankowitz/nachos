using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Json;
using Nachos.Core.Idempotency;

namespace Nachos.Core;

public sealed partial class NachosService
{
    public async Task<Session> CloneSessionAsync(string workspaceId, string sessionId, string? messageId = null,
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        var response = await CloneSessionResponseAsync(workspaceId, sessionId, messageId, idempotencyKey, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Session>(response.Body, MessageJson)
            ?? throw new InvalidOperationException("The captured clone response must be a session.");
    }

    /// <summary>
    /// The one clone and replay path for in-process and HTTP callers. A request is identified by the source session's
    /// incarnation and <paramref name="messageId"/>, so a repeat with the same key returns the first clone.
    /// </summary>
    public async Task<CapturedResponse> CloneSessionResponseAsync(string workspaceId, string sessionId, string? messageId,
        string? idempotencyKey, CancellationToken ct)
    {
        Validate(ct, (workspaceId, "workspace_id"), (sessionId, "session_id"));
        if (messageId is not null)
        {
            Validate(ct, (messageId, "message_id"));
        }

        ValidateIdempotencyKey(idempotencyKey);
        var source = await RequireSession(workspaceId, sessionId, ct).ConfigureAwait(false);
        var hash = idempotencyKey is null ? null : RequestHasher.Hash("POST",
            "/v3/workspaces/{w}/sessions/{s}/clone",
            new Dictionary<string, string>
            {
                ["w"] = workspaceId,
                ["s"] = sessionId,
                ["s.uid"] = ResourceUid.ForSession(workspaceId, sessionId, source.CreatedAt),
            },
            CanonicalJson.Serialize(JsonSerializer.SerializeToElement(new JsonObject { ["message_id"] = messageId })));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (idempotencyKey is not null &&
                await ReplayAsync(workspaceId, idempotencyKey, hash!, ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }

            string? captured = null;
            var clone = new SessionClone(sessionId, PublicId.New(), messageId, options.Value.Clone.MaxMessages)
            {
                Idempotency = idempotencyKey is null ? null : new SessionIdempotencyWrite(idempotencyKey, hash!, 201,
                    row => captured = SerializeSession(row), TimeSpan.FromHours(24))
                {
                    SessionCreatedAt = source.CreatedAt,
                },
            };
            try
            {
                var created = await store.Sessions.CloneAsync(workspaceId, clone, ct).ConfigureAwait(false);
                return new(201, clone.Idempotency is null ? SerializeSession(created) :
                    captured ?? throw new InvalidOperationException("The store did not capture the response inside the clone."));
            }
            catch (IdempotencyDuplicateException) when (idempotencyKey is not null)
            {
                // The next read returns the winner, or null if it expired or disappeared.
                await Task.Yield();
            }
        }
    }

    private static string SerializeSession(SessionRecord row) => JsonSerializer.Serialize(Map(row), MessageJson);
}
