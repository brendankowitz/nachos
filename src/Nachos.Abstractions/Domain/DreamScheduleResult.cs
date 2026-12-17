namespace Nachos.Abstractions.Domain;

/// <summary>What scheduling a dream did to the queue.</summary>
public enum DreamScheduleResult
{
    /// <summary>A new item was inserted.</summary>
    Scheduled,

    /// <summary>An unstarted item of the unit was promoted to the request.</summary>
    Promoted,

    /// <summary>An open item already covers the request; nothing changed.</summary>
    NoOp,
}
