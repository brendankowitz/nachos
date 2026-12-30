using System.Text.Json.Nodes;

namespace Nachos.Abstractions.Domain;

/// <summary>
/// A scope: a named set of a workspace's sessions, and the internal peer that observes them. It projects memory; reads
/// that name no scope are unchanged.
/// </summary>
/// <param name="SessionCount">The current members, without sessions being deleted.</param>
public sealed record ScopeRecord(
    string WorkspaceName, string Name, JsonObject Metadata, DateTimeOffset CreatedAt, long SessionCount)
{
    /// <summary>The longest name: with <see cref="ObserverPrefix"/> it is the longest peer name a store holds.</summary>
    public const int MaxNameLength = 506;

    /// <summary>The most scopes a session is in at once: each adds a collection write to every derivation of it.</summary>
    public const int MaxScopesPerSession = 100;

    /// <summary>The prefix of a scope's observer peer. A peer id on the wire cannot hold '.', so no request names one.</summary>
    public const string ObserverPrefix = "scope.";

    /// <summary>The name of the peer that observes <paramref name="scopeName"/>'s sessions.</summary>
    public static string ObserverName(string scopeName) => ObserverPrefix + scopeName;

    /// <summary>Whether <paramref name="peerName"/> is the name of a scope's observer.</summary>
    public static bool IsObserverName(string peerName) =>
        peerName is not null && peerName.StartsWith(ObserverPrefix, StringComparison.Ordinal);
}

/// <summary>Where the copy of a member session's memory into its scope stands.</summary>
public enum ScopeBackfillState
{
    Pending = 0,
    Completed = 1,
    Failed = 2,
}

/// <summary>The backfill of one current member of a scope.</summary>
public sealed record ScopeBackfillStatus(
    string SessionName, ScopeBackfillState State, DateTimeOffset UpdatedAt, int DocsCopied);
