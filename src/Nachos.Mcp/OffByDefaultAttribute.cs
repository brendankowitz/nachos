namespace Nachos.Mcp;

/// <summary>Marks a tool that a host offers only when it turns on this switch of <see cref="NachosMcpOptions"/>.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class OffByDefaultAttribute(ToolSwitch needed) : Attribute
{
    public ToolSwitch Needed { get; } = needed;
}

internal enum ToolSwitch
{
    Deletes,
    Dreams,
}
