namespace Nachos.Abstractions.Domain;

/// <summary>
/// The card entries removed for a dead-lettered card refresh that covered a deletion: how many, for which work item and pair.
/// </summary>
public sealed record DreamCardClearing(
    long WorkItemId, string WorkspaceName, string ObserverName, string ObservedName, int EntriesDropped);
