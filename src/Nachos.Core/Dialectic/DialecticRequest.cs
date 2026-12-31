using System.Text.Json.Nodes;
using Nachos.Core.Memory;

namespace Nachos.Core.Dialectic;

/// <summary>A validated <c>POST P/chat</c> request: the names it addresses, what it asks, and what it may read.</summary>
/// <param name="WorkspaceName">The workspace.</param>
/// <param name="ObserverName">The peer asked, whose perspective every message read takes.</param>
/// <param name="ObservedName">The peer asked about; the observer when the request names no target.</param>
/// <param name="Query">The question.</param>
/// <param name="Level">The reasoning level.</param>
/// <param name="SessionName">The session the request is restricted to, if any.</param>
/// <param name="IncludeEvidence">Whether the response reports what was read and run.</param>
/// <param name="ResponseFormat">The caller's schema, still raw; the service parses it.</param>
/// <param name="Policy">The request's visibility: the session allowlist the caller named, if any, or its scopes' view.</param>
/// <param name="Scope">The scopes the caller named, still to be resolved into <paramref name="Policy"/>.</param>
public sealed record DialecticRequest(
    string WorkspaceName,
    string ObserverName,
    string ObservedName,
    string Query,
    ReasoningLevel Level,
    string? SessionName,
    bool IncludeEvidence,
    JsonObject? ResponseFormat,
    VisibilityPolicy Policy,
    ScopeSelection? Scope = null);
