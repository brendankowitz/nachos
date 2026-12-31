namespace Nachos.Mcp;

/// <summary>
/// Marks a tool that changes something. Its change is made before the answer is on its way, so an error that does not come from
/// a refusal leaves open whether it was made. Such an error then ends with this advice: how to find out, and what a repeated
/// call would do.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class IfUnansweredAttribute(string advice) : Attribute
{
    public string Advice { get; } = advice;
}
