namespace Nachos.Abstractions.Domain;

/// <summary>Why a dream was enqueued. A queued dream's trigger only moves up the priority Manual &gt; Deletion &gt; Idle. The values are stored.</summary>
public enum DreamTrigger
{
    /// <summary>A caller asked for it.</summary>
    Manual = 0,

    /// <summary>The scheduler found the collection due.</summary>
    Idle = 1,

    /// <summary>A deletion invalidated the peer card.</summary>
    Deletion = 2,
}
