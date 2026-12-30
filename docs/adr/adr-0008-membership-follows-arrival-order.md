# ADR-0008: Session membership follows arrival order

## Status

Accepted. The source gives no date for this decision. It is a later note in the design spec of 2026-10-07, and the M4 plan of
2026-12-11 already depends on it. Extracted from the design spec.

## Context

In a read from a peer's perspective, a peer sees another peer's message only if it was a member of the session when the message
arrived. `SessionPeers` has `JoinedAt` and `LeftAt`, and messages have `created_at`, so comparing the dates looks obvious.

It is wrong, because a client may set `created_at` in the past, for example when it imports old messages. By date, a message that
arrived while a peer was away could fall inside that peer's membership.

## Decision

Membership is a set of windows over the message sequence number, `Seq`, which the session assigns on arrival. A window is
`[FromSeq, ToSeq)`, and stays open while the peer is a member.

- Joining opens a window at the session's next `Seq`. A peer that joins by sending a message starts at its own first message in
  that batch.
- Leaving closes the window. Joining again opens a new one and keeps the earlier windows.

In SQL Server the windows are stored in `dbo.SessionPeerWindows`. They decide peer-perspective reads, which peers
observe a message, and which other messages the deriver may show the model when it extracts facts for an observer.

## What must stay true

- `created_at` never moves a window and never places a message inside one.
- A peer's own messages stay visible to it.
- Observers are resolved at the message's `Seq`, inside the append transaction, and stored with the work. Nothing adds an observer
  later.
- A membership has at most one open window. In SQL Server a unique index enforces this.
- In SQL Server, the values of `JoinedAt` and `LeftAt` do not set boundaries. They are kept for compatibility with earlier
  builds. An open window counts only while `LeftAt` is null.
- In a SQL Server session from an earlier build, the date rule applies only to messages stored before the new build's first
  membership change or append.

`SearchContractTests` and `WorkQueueContractTests` cover the rule on both providers, including backdated messages.

## Consequences

Code outside the stores asks for `MessageSearchScope.PeerPerspective` and does not compare dates.
`ArchitectureTests.DialecticReadsNoMembershipWindows` enforces this for chat. In a read from their perspective, peers who join
after an import do not see the imported messages of others.

## Sources

- Spec: entries 18 and 19 of [9.4 Intentional deviations](../superpowers/specs/2026-10-07-nachos-design.md#94-intentional-deviations-δ-summary), and
  [10.2 Enqueue](../superpowers/specs/2026-10-07-nachos-design.md#102-enqueue-transactional).
- Code: [`SessionPeerWindows.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/SessionPeerWindows.sql),
  [`MembershipWindows`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Storage/MembershipWindows.cs),
  [`ObserverRule`](../../src/Nachos.Abstractions/Observation/ObserverRule.cs),
  [`SqlMessageSearch`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlMessageSearch.cs).
- Tests: [`SearchContractTests`](../../test/Nachos.Testing/SearchContractTests.cs),
  [`WorkQueueContractTests`](../../test/Nachos.Testing/WorkQueueContractTests.cs),
  [`SqlMembershipWindowTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SqlMembershipWindowTests.cs).
