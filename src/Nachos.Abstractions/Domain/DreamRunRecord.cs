namespace Nachos.Abstractions.Domain;

/// <summary>
/// One dream run that changed something: one per dream work item, whatever the number of its commits and workers.
/// </summary>
/// <param name="Id">The run's public id.</param>
/// <param name="WorkspaceName">The workspace of the dreamed collection.</param>
/// <param name="ObserverName">The observer of the dreamed collection.</param>
/// <param name="ObservedName">The observed peer of the dreamed collection.</param>
/// <param name="Type">What the dream did.</param>
/// <param name="Trigger">Why the dream ran.</param>
/// <param name="StartedAt">When the dream began, not when it first changed something.</param>
/// <param name="CompletedAt">When its completing commit applied; null for one still running, cancelled or dead-lettered.</param>
/// <param name="Outcome">
/// <see cref="DreamOutcome.Succeeded"/> or <see cref="DreamOutcome.PartiallySucceeded"/>, set with <paramref name="CompletedAt"/>.
/// </param>
/// <param name="Card">What the run did to the card.</param>
public sealed record DreamRunRecord(
    string Id,
    string WorkspaceName,
    string ObserverName,
    string ObservedName,
    DreamType Type,
    DreamTrigger Trigger,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    DreamOutcome? Outcome,
    DreamCardHistory Card);
