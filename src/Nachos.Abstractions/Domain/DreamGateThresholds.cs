namespace Nachos.Abstractions.Domain;

/// <summary>The automatic gates, which the store rechecks when it begins an unstarted idle dream (D33).</summary>
public sealed record DreamGateThresholds(int MinNewExplicit, TimeSpan Idle, TimeSpan MinInterval);
