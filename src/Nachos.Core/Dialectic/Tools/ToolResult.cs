using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>A tool's rows, in rank order.</summary>
/// <param name="Conclusions">Conclusions whose <see cref="ConclusionRecord.SourceIds"/> are already projected.</param>
/// <param name="Messages">Messages.</param>
public sealed record ToolResult(IReadOnlyList<ConclusionRecord> Conclusions, IReadOnlyList<MessageRecord> Messages);
