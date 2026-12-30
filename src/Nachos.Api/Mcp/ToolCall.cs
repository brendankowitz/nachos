using Nachos.Mcp;

namespace Nachos.Api.Mcp;

/// <summary>What the in-process handler has to know about the tool being called. Scoped to the <c>/mcp</c> request.</summary>
internal sealed class ToolCall
{
    /// <summary>
    /// Whether the tool changes something. The change is made by the time its answer is written, so the answer must not be
    /// refused for its size: only its <see cref="AnswerOutline"/> is kept, which the tool's own small result is made of.
    /// </summary>
    public bool Changes { get; set; }
}
