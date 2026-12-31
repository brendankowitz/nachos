namespace Nachos.Abstractions.Contracts;

/// <summary>A text or JSON file to store as messages of one session, split at the message length limit.</summary>
/// <param name="File">The file's bytes, at most 5 MiB.</param>
/// <param name="FileName">The file's name, kept with each message it becomes.</param>
/// <param name="ContentType">A <c>text/*</c> media type or <c>application/json</c>, optionally with a <c>charset</c>.</param>
/// <param name="PeerId">The sender of every message.</param>
/// <param name="Metadata">A JSON object, as text, set on every message.</param>
/// <param name="Configuration">A message configuration object, as JSON text, set on every message.</param>
/// <param name="CreatedAt">An RFC 3339 time, set on every message.</param>
public sealed record MessageUpload(
    ReadOnlyMemory<byte> File,
    string FileName,
    string ContentType,
    string PeerId,
    string? Metadata = null,
    string? Configuration = null,
    string? CreatedAt = null)
{
    /// <summary>The most bytes a file may hold.</summary>
    public const int MaxFileBytes = 5 * 1024 * 1024;
}
