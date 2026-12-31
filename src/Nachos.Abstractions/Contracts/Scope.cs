using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>A scope as exposed on the wire. <c>Id</c> is the scope's name, without its observer peer's prefix.</summary>
/// <param name="SessionCount">The current members, only in a scope list asked to count them.</param>
public sealed record Scope(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("metadata")] JsonObject Metadata,
    [property: JsonPropertyName("session_count"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? SessionCount = null);

public sealed record ScopeCreate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("metadata")] JsonObject? Metadata = null);

/// <summary>The scope a get-or-create returned, and whether that call made it (201) or found it (200).</summary>
public sealed record ScopeCreation(Scope Scope, bool Created);

public sealed record ScopeGet([property: JsonPropertyName("filters")] JsonObject? Filters = null);

public sealed record ScopeSessionsAdd(
    [property: JsonPropertyName("session_ids"), MinLength(1), MaxLength(100)] IReadOnlyList<string> SessionIds);

public sealed record ScopeSessionsRemove(
    [property: JsonPropertyName("session_ids"), MinLength(1), MaxLength(100)] IReadOnlyList<string> SessionIds);

/// <summary>
/// The backfill of current member sessions, by session id: at most 1000 of them, those not yet completed first.
/// </summary>
public sealed record ScopeStatus(
    [property: JsonPropertyName("backfill_status")] IReadOnlyDictionary<string, ScopeBackfill> BackfillStatus);

/// <param name="State"><c>pending</c>, <c>completed</c> or <c>failed</c>.</param>
/// <param name="DocsCopied">The documents copied, once completed.</param>
public sealed record ScopeBackfill(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("docs_copied"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? DocsCopied = null);

/// <summary>
/// How a session list reads scope membership: only the sessions of <paramref name="Scope"/>, or only those in no scope
/// (not both), and whether each session names its scopes.
/// </summary>
public sealed record SessionScopeOptions(string? Scope = null, bool InNoScope = false, bool IncludeScopes = false);
