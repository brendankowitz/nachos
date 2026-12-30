namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// A tool's arguments are invalid, or name a row the request cannot read: an error the model can fix, so its message is
/// returned to the model and must not reveal anything the request may not read.
/// </summary>
public sealed class ToolArgumentException(string message) : Exception(message);
