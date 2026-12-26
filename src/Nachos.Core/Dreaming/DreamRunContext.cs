using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// What a begun dream runs with: the <see cref="Lease"/> every commit presents, and the <see cref="Request"/> and
/// <see cref="Snapshot"/> that <see cref="Abstractions.Stores.IDreamStore.BeginAsync"/> returned. The request is the one as
/// begun, after any promotion: its trigger, rebuild flag and session scope are authoritative, and the leased payload's are
/// not (D5, D29).
/// </summary>
public sealed record DreamRunContext(WorkLease Lease, DreamRequest Request, DreamSnapshot Snapshot)
{
    /// <summary>
    /// Whether the workspace's resolved <c>peer_card.create</c> lets this dream write the card (spec §11.2): read when the
    /// dream runs, not when it was enqueued. When false, <see cref="DreamHandler"/> cancels a card refresh before it runs,
    /// and an omni dream's specialists are not offered <c>update_peer_card</c>.
    /// </summary>
    public bool MayWriteCard { get; init; } = true;
}
