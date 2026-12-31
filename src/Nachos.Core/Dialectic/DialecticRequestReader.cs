using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Dialectic.StructuredOutput;
using Nachos.Core.Memory;
using Nachos.Core.Validation;

namespace Nachos.Core.Dialectic;

/// <summary>Validates the body of <c>POST P/chat</c> and resolves what the request may read.</summary>
public static class DialecticRequestReader
{
    private const int MaxQueryCharacters = 10_000;

    /// <exception cref="NachosValidationException">An id is malformed.</exception>
    /// <exception cref="RequestValidationException">A field is invalid; the location names it.</exception>
    internal static DialecticRequest Read(string workspaceId, string peerId, DialecticOptions options) =>
        Read(workspaceId, peerId, options, out _);

    internal static PreparedChat Prepare(string workspaceId, string peerId, DialecticOptions options,
        int? responseFormatSourceBytes = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        var request = Read(workspaceId, peerId, options, out var allowlist);
        var format = request.ResponseFormat is { } schema ? ResponseFormatSchema.ParseForChat(schema, responseFormatSourceBytes) : null;
        // After admission, execution needs the parsed format, not a reference to the caller's mutable JSON.
        return new(request with { ResponseFormat = null }, format, SessionAllowlist.NamedSessions(request.SessionName, allowlist));
    }

    private static DialecticRequest Read(string workspaceId, string peerId, DialecticOptions options,
        out IReadOnlyList<string>? allowlist)
    {
        IdValidator.Validate(workspaceId, "workspace_id");
        IdValidator.Validate(peerId, "peer_id");
        if (options.Target is not null)
        {
            IdValidator.Validate(options.Target, "target");
        }

        if (options.SessionId is not null)
        {
            IdValidator.Validate(options.SessionId, "session_id");
        }

        CheckQuery(options.Query);
        var level = ReasoningLevels.Parse(options.ReasoningLevel)
            ?? throw Invalid(["body", "reasoning_level"], "Input should be 'minimal', 'low', 'medium', 'high' or 'max'", "enum");
        allowlist = SessionAllowlist.Parse(options.Filters);
        var effective = Effective(options.SessionId, allowlist);
        var policy = VisibilityPolicy.Create(effective);
        var scope = ScopeSelection.Parse(options.Scope);
        if (scope is not null)
        {
            ScopeSelection.Excludes(options.SessionId is not null, "body", "session_id");
            ScopeSelection.Excludes(options.Filters is not null, "body", "filters");
            // Shows nothing until the scope is resolved, before the chat reads anything.
            policy = VisibilityPolicy.Create([]);
        }

        return new(workspaceId, peerId, options.Target ?? peerId, options.Query, level, options.SessionId,
            options.IncludeEvidence, options.ResponseFormat, policy, scope);
    }

    private static void CheckQuery(string? query)
    {
        if (query is null)
        {
            throw Invalid(["body", "query"], "Input should be a valid string", "string_type");
        }

        if (query.Length == 0)
        {
            throw Invalid(["body", "query"], "String should have at least 1 character", "string_too_short");
        }

        var characters = 0;
        foreach (var _ in query.EnumerateRunes())
        {
            // OpenAPI string lengths count Unicode characters, not UTF-16 code units.
            if (++characters > MaxQueryCharacters)
            {
                throw Invalid(["body", "query"], $"String should have at most {MaxQueryCharacters} characters",
                    "string_too_long");
            }
        }
    }

    private static IReadOnlyList<string>? Effective(string? sessionId, IReadOnlyList<string>? allowlist)
    {
        if (sessionId is null)
        {
            return allowlist;
        }

        if (allowlist is null)
        {
            return [sessionId];
        }

        return allowlist.Contains(sessionId, StringComparer.Ordinal)
            ? [sessionId]
            : throw Invalid(["body", "session_id"], "session_id must be one of the sessions in filters.", "value_error");
    }

    private static RequestValidationException Invalid(IReadOnlyList<object> location, string message, string type) =>
        new([new ValidationError(location, message, type)]);
}

/// <summary>One chat admission result shared by authorization and execution, with no mutable options reference.</summary>
internal sealed record PreparedChat(DialecticRequest Request, ResponseFormatSchema? Format, IReadOnlyList<string> NamedSessions);
