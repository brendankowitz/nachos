using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nachos.Abstractions.Contracts;

/// <summary>A tool call that executed successfully: its name and arguments, never its result.</summary>
public sealed record EvidenceToolCall(
    [property: JsonPropertyName("tool_name")] string ToolName,
    [property: JsonPropertyName("tool_input")] JsonObject ToolInput);
