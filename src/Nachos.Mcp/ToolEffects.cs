using ModelContextProtocol.Server;

namespace Nachos.Mcp;

/// <summary>What a tool's annotations say of its effect.</summary>
internal static class ToolEffects
{
    /// <summary>Whether the tool may change something: every one that does not say that it only reads.</summary>
    public static bool ChangesSomething(this McpServerTool tool) => tool.ProtocolTool.Annotations is not { ReadOnlyHint: true };
}
