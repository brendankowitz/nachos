using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// A conclusion as it may reach the model or the evidence: <paramref name="SourceIds"/> keeps only the premises the
/// request may read (<see cref="ToolProjection.ProjectAsync"/>), never the stored list. <paramref name="Shortened"/> says
/// the model got only the start of the content; the evidence still carries all of it, and the flag is not sent to clients.
/// </summary>
public sealed record ProjectedConclusion(ConclusionRecord Record, IReadOnlyList<string> SourceIds, bool Shortened = false);
