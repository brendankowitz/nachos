using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dreaming;

/// <summary>
/// What a begun dream runs with: the <see cref="Lease"/> every commit presents, and the <see cref="Request"/> and
/// <see cref="Snapshot"/> that <see cref="Abstractions.Stores.IDreamStore.BeginAsync"/> returned. The request is the one as
/// begun, after any promotion: its trigger, rebuild flag and session scope are authoritative, and the leased payload's are
/// not (D5, D29).
/// </summary>
public sealed record DreamRunContext(WorkLease Lease, DreamRequest Request, DreamSnapshot Snapshot);
