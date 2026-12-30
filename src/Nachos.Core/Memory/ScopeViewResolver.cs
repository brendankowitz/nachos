using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Validation;

namespace Nachos.Core.Memory;

/// <summary>The <c>scope</c> option of a read: one scope, or a list of them.</summary>
/// <param name="Names">The scopes named.</param>
/// <param name="IsList">Whether the option was a list, however many it names.</param>
public sealed record ScopeSelection(IReadOnlyList<string> Names, bool IsList)
{
    /// <summary>The most scopes one list names.</summary>
    public const int MaxNames = 100;

    /// <summary>One scope, by name.</summary>
    /// <exception cref="NachosValidationException">The name is not a scope id.</exception>
    public static ScopeSelection One(string name)
    {
        Check(name);
        return new([name], IsList: false);
    }

    /// <summary>The option as a body gives it: a scope id, or a list of 1 to 100 of them. Null when absent.</summary>
    /// <exception cref="RequestValidationException">It is neither.</exception>
    /// <exception cref="NachosValidationException">A name is not a scope id.</exception>
    public static ScopeSelection? Parse(JsonNode? scope)
    {
        if (scope is null)
        {
            return null;
        }

        if (scope is not JsonArray list)
        {
            return One(Name(scope));
        }

        if (list.Count is < 1 or > MaxNames)
        {
            throw Invalid($"Between 1 and {MaxNames} scopes are allowed.", "value_error");
        }

        var names = list.Select(Name).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var name in names)
        {
            Check(name);
        }

        return new(names, IsList: true);
    }

    /// <summary>Refuses a member that a request cannot set beside a scope.</summary>
    /// <exception cref="RequestValidationException"><paramref name="given"/> is true.</exception>
    internal static void Excludes(bool given, string source, string member)
    {
        if (given)
        {
            throw new RequestValidationException(
                [new ValidationError([source, "scope"], $"scope cannot be combined with {member}", "value_error")]);
        }
    }

    private static string Name(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? name)
            ? name
            : throw Invalid("Input should be a scope id or a list of scope ids.", "string_type");

    private static void Check(string name)
    {
        IdValidator.Validate(name, "scope");
        if (name.Length > ScopeRecord.MaxNameLength)
        {
            throw new NachosValidationException($"scope must have at most {ScopeRecord.MaxNameLength} characters.");
        }
    }

    private static RequestValidationException Invalid(string message, string type) =>
        new([new ValidationError(["body", "scope"], message, type)]);
}

/// <summary>What a scoped read reads.</summary>
/// <param name="ObserverName">The scope's observer, which takes the request's observer's place; null when the request's own stays.</param>
/// <param name="Policy">What the read may see.</param>
public sealed record ScopedRead(string? ObserverName, VisibilityPolicy Policy);

/// <summary>Turns a request's scope option into what every reader enforces: a <see cref="VisibilityPolicy"/>.</summary>
public static class ScopeViewResolver
{
    /// <summary>The most sessions the scopes of one list may hold together.</summary>
    public const int MaxListSessions = 1000;

    /// <remarks>
    /// One scope is that scope's view, read with its observer. A list keeps the request's observer and restricts it to
    /// the sessions the scopes hold when the request is read, so it shows explicit conclusions only and no card; scopes
    /// that hold none show nothing.
    /// </remarks>
    /// <exception cref="NotFoundException">The workspace or a scope does not exist.</exception>
    /// <exception cref="RequestValidationException">The listed scopes hold more than 1,000 sessions.</exception>
    public static async Task<ScopedRead> ResolveAsync(
        IMemoryStore store, string workspaceName, ScopeSelection selection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(selection);
        foreach (var name in selection.Names)
        {
            _ = await store.Scopes.GetAsync(workspaceName, name, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Scope '{name}' not found in workspace '{workspaceName}'.");
        }

        if (!selection.IsList)
        {
            var name = selection.Names[0];
            return new(ScopeRecord.ObserverName(name), VisibilityPolicy.ForScope(name));
        }

        var sessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in selection.Names)
        {
            for (var page = 1; ; page++)
            {
                var members = await store.Scopes
                    .ListSessionsAsync(workspaceName, name, new PageRequest(page, PageRequest.MaxSize), ct)
                    .ConfigureAwait(false);
                sessions.UnionWith(members.Items.Select(session => session.Name));
                if (sessions.Count > MaxListSessions)
                {
                    throw new RequestValidationException([new ValidationError(["body", "scope"],
                        $"The scopes hold more than {MaxListSessions} sessions.", "too_long")]);
                }

                if (page >= members.Pages)
                {
                    break;
                }
            }
        }

        return new(null, VisibilityPolicy.Create(sessions));
    }
}
