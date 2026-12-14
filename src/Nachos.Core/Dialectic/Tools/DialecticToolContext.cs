using Nachos.Core.Memory;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>What one dialectic request's tools may read, and where they record and charge what they return.</summary>
/// <param name="WorkspaceName">The workspace.</param>
/// <param name="ObserverName">The peer whose memory is read.</param>
/// <param name="ObservedName">The peer it is about.</param>
/// <param name="Policy">The request's visibility policy; every read takes it.</param>
/// <param name="Evidence">Where the rendered rows and the executed calls are recorded.</param>
/// <param name="Budget">The request's model input budget, which each tool result is charged to.</param>
public sealed record DialecticToolContext(
    string WorkspaceName,
    string ObserverName,
    string ObservedName,
    VisibilityPolicy Policy,
    EvidenceCollector Evidence,
    InputBudget Budget);
