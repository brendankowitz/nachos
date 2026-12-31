using Nachos.Abstractions.Domain;

namespace Nachos.DataLayer.InMemory.Storage;

/// <summary>
/// A stored dream run. Immutable and replaced on every change; guarded by its workspace's gate. Its card snapshots are
/// store-owned: never handed out without a copy.
/// </summary>
/// <param name="Order">The insertion number, the tiebreak for equal <c>StartedAt</c>.</param>
internal sealed record StoredDreamRun(DreamRunRecord Record, long Order)
{
    /// <summary>The run with snapshots of its own, for a caller.</summary>
    public DreamRunRecord Out() => Record with
    {
        Card = Record.Card with { Before = Record.Card.Before?.Copy(), After = Record.Card.After?.Copy() },
    };
}
