namespace Nachos.Core.Dreaming;

/// <summary>
/// The trigger of a host that runs the deriver without the dream scheduler (D39); a poke does nothing. <c>AddDreamer</c>
/// replaces it with the scheduler.
/// </summary>
public sealed class NoOpDreamTrigger : IDreamTrigger
{
    /// <inheritdoc/>
    public void Poke()
    {
    }
}
