using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Json;
using Nachos.Core.Idempotency;
using Nachos.Core.Upload;
using Nachos.Core.Validation;

namespace Nachos.Core;

public sealed partial class NachosService
{
    // Every part carries the metadata, so this bounds what one upload stores of it.
    private const int MaxUploadMetadataBytes = 8 * 1024;

    public async Task<IReadOnlyList<Message>> UploadMessagesAsync(string workspaceId, string sessionId, MessageUpload upload,
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        var response = await UploadMessagesResponseAsync(workspaceId, sessionId, upload, idempotencyKey, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Message[]>(response.Body, MessageJson)
            ?? throw new InvalidOperationException("The captured upload response must be an array.");
    }

    /// <summary>
    /// The one upload path for in-process and HTTP callers. A request is identified by its fields and the file's digest,
    /// so a repeat with the same key is answered without reading the file again.
    /// </summary>
    public async Task<CapturedResponse> UploadMessagesResponseAsync(string workspaceId, string sessionId,
        MessageUpload upload, string? idempotencyKey, CancellationToken ct)
    {
        Validate(ct, (workspaceId, "workspace_id"), (sessionId, "session_id"));
        ArgumentNullException.ThrowIfNull(upload);
        ValidateIdempotencyKey(idempotencyKey);
        IdValidator.Validate(upload.PeerId, "peer_id");
        if (upload.File.Length > MessageUpload.MaxFileBytes)
        {
            throw new NachosValidationException($"A file must not exceed {MessageUpload.MaxFileBytes} bytes.");
        }

        if (upload.Metadata is not null && Encoding.UTF8.GetByteCount(upload.Metadata) > MaxUploadMetadataBytes)
        {
            throw new RequestValidationException([new ValidationError(["body", "metadata"],
                $"metadata must not exceed {MaxUploadMetadataBytes} bytes of UTF-8 in an upload.", "value_error")]);
        }

        var fileName = UploadText.StoredName(upload.FileName);
        var fields = new JsonObject
        {
            ["peer_id"] = upload.PeerId,
            ["file_name"] = fileName,
            ["content_type"] = upload.ContentType,
            ["metadata"] = upload.Metadata,
            ["configuration"] = upload.Configuration,
            ["created_at"] = upload.CreatedAt,
            ["file_sha256"] = Convert.ToHexString(SHA256.HashData(upload.File.Span)),
        };
        var body = JsonSerializer.SerializeToElement(fields);
        JsonUnicodeValidator.Validate(body);
        var session = await RequireSession(workspaceId, sessionId, ct).ConfigureAwait(false);
        var hash = idempotencyKey is null ? null : RequestHasher.Hash("POST",
            "/v3/workspaces/{w}/sessions/{s}/messages/upload",
            new Dictionary<string, string>
            {
                ["w"] = workspaceId,
                ["s"] = sessionId,
                ["s.uid"] = ResourceUid.ForSession(workspaceId, sessionId, session.CreatedAt),
            },
            CanonicalJson.Serialize(body));
        if (idempotencyKey is not null &&
            await ReplayAsync(workspaceId, idempotencyKey, hash!, ct).ConfigureAwait(false) is { } replay)
        {
            return replay;
        }

        var parts = UploadText.Split(UploadText.Decode(upload.File.Span, upload.ContentType));
        var contentType = UploadText.StoredType(upload.ContentType);
        var metadata = ParseField(upload.Metadata, "metadata");
        var configuration = ParseField(upload.Configuration, "configuration");
        var items = new JsonArray([.. parts.Select(part => (JsonNode)new JsonObject
        {
            ["content"] = part,
            ["peer_id"] = upload.PeerId,
            ["metadata"] = metadata?.DeepClone(),
            ["configuration"] = configuration?.DeepClone(),
            ["created_at"] = upload.CreatedAt,
        })]);
        // The same reader and validator a posted batch goes through, so a message rule holds for both.
        var envelope = JsonSerializer.SerializeToElement(new JsonObject { ["messages"] = items }, MessageJson);
        JsonUnicodeValidator.Validate(envelope);
        var messages = MessageEnvelopeReader.Read(envelope, MessageJson);
        validator.ValidateMessages(messages, UploadText.MaxParts);
        return await AppendMessagesAsync(workspaceId, sessionId, session, messages, hash, idempotencyKey,
            index => new JsonObject
            {
                ["file_name"] = fileName,
                ["content_type"] = contentType,
                ["part"] = index + 1,
                ["parts"] = parts.Count,
            }, ct).ConfigureAwait(false);
    }

    private static JsonObject? ParseField(string? json, string field)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = StrictJsonData.DefaultMaxDepth });
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? JsonObject.Create(document.RootElement.Clone())
                : throw Refused("Input should be a JSON object.");
        }
        catch (JsonException)
        {
            throw Refused("Input should be a JSON object.");
        }

        RequestValidationException Refused(string message) => new([new ValidationError(["body", field], message, "dict_type")]);
    }
}
