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

    /// <summary>The most backfills one listing returns.</summary>
    public const int MaxBackfillsListed = 1000;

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

/// <summary>What one step of a scope's backfill or removal left to do.</summary>
public enum ScopeStep
{
    /// <summary>A batch was written and more may follow; the lease is still held.</summary>
    More,

    /// <summary>Nothing was written: the work waits for derivations queued before the session joined. The lease is still held.</summary>
    Waiting,

    /// <summary>The work is finished, or no longer applies, and the lease's items are completed.</summary>
    Done,
}

/// <summary>The backfill of one current member of a scope.</summary>
public sealed record ScopeBackfillStatus(
    string SessionName, ScopeBackfillState State, DateTimeOffset UpdatedAt, int DocsCopied);
