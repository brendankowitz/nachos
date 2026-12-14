using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// A conclusion as it may reach the model or the evidence: <paramref name="SourceIds"/> keeps only the premises the
/// request may read (<see cref="ToolProjection.ProjectAsync"/>), never the stored list.
/// </summary>
public sealed record ProjectedConclusion(ConclusionRecord Record, IReadOnlyList<string> SourceIds);
