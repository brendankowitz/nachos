namespace Nachos.Mcp;

/// <summary>
/// The tools a host offers besides the ones that are always there. Both kinds are off unless the host turns them on. This is
/// about the tools only: what a caller may do is decided by the REST API, which has the same operations.
/// </summary>
public sealed class NachosMcpOptions
{
    /// <summary>
    /// Offers session_delete and conclusion_delete, which remove stored data for good. A deletion queues a dream that updates
    /// the peer cards concerned, and so a model run, also when <see cref="EnableDreams"/> is false.
    /// </summary>
    public bool EnableDeletes { get; set; }

    /// <summary>
    /// Offers workspace_schedule_dream, with which a caller asks for a dream: a model run that can delete conclusions and
    /// rewrite a card. It does not turn dreams on or off; the server also starts them by itself.
    /// </summary>
    public bool EnableDreams { get; set; }

    internal bool Offers(ToolSwitch needed) => needed switch
    {
        ToolSwitch.Deletes => EnableDeletes,
        ToolSwitch.Dreams => EnableDreams,
        _ => throw new ArgumentOutOfRangeException(nameof(needed), needed, null),
    };
}
