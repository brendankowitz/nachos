# ADR-0007: Deletion is a write barrier plus a background job

## Status

Accepted. Date: 2026-10-07 (the design spec's date). Extracted from the design spec, including its notes on how milestone M3
built it.

## Context

Deleting a session or workspace looks like one `DELETE` with a cascade. But the data spans many tables, and other writers are
active at the same time: message appends, and workers that finish a derivation or a summary late. A late write must not leave
data under a resource that is being deleted.

## Decision

Deletion has two parts:

1. **Acceptance.** One transaction locks the target row exclusively, marks it `Deleting` and enqueues a deletion job. The API
   answers `202`. A repeated delete returns the same job, except that a session delete is refused with `409` once its
   workspace is being deleted. Deleting a workspace that still has active sessions is refused with `409`.
2. **The job.** A worker cancels the target's other work, deletes its rows in bounded batches, and removes the target row last.
   After that, the name can be used again.

While the target is `Deleting`, ordinary API writes under it are refused with `409`. Deleting a single conclusion of a
session that is being deleted is still allowed until the workspace itself is being deleted. Late derivations and summaries are
discarded. So is a dream limited to that session, and every dream when the workspace is being deleted. A dream that is not
limited to one session can still commit while a session is being deleted.

The in-memory provider follows the same rules, with a lock on the workspace in place of transactions and row locks.

## What must stay true

In both providers:

- A step of the deletion job is admitted only if its item matches the target's `DeletionJobId` and its lease is still held.
- The job can stop and resume. Its progress is the set of rows still in the store; there is no separate checkpoint record.
- If the job fails for good, the target stays `Deleting` and ordinary API writes stay blocked.

In the SQL Server provider:

- `WriteAdmission` is the check that a write path uses against the barrier. It runs in the write's own transaction, and locks the
  parent row until the commit. Without a transaction, it throws.
- A write that updates the parent row itself checks the state through that `UPDATE` instead: a workspace update, a session update,
  or an append, which allocates `Seq` on the session row.
- Acceptance takes the exclusive lock on the target row before it checks that row's state or, for a workspace, its sessions.
  Checking first would allow a race, for example with a new session.
- Lock order is lease rows, then the workspace row, then session rows in `Id` order, then child rows.

`DeletionContractTests` and `DeletionPurgeContractTests` run against both providers. `SqlDeletionBarrierTests` covers the races
in SQL Server.

## Consequences

A new table under a session or workspace needs a step in the purge. A new write path needs an admission check. `202` means
"accepted", not "gone". Clients follow a session's deletion through the workspace's jobs route. When a workspace deletion
finishes, its job record is removed with it.

## Sources

- Spec: [13. Deletion semantics](../superpowers/specs/2026-10-07-nachos-design.md#13-deletion-semantics) and
  [13.1 Deletion write barrier](../superpowers/specs/2026-10-07-nachos-design.md#131-deletion-write-barrier-normative).
- Code: [`WriteAdmission`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Storage/WriteAdmission.cs), [`SqlDeletionStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDeletionStore.cs),
  [`DeletionService`](../../src/Nachos.Core/Deletion/DeletionService.cs).
- Tests: [`DeletionContractTests`](../../test/Nachos.Testing/DeletionContractTests.cs),
  [`DeletionPurgeContractTests`](../../test/Nachos.Testing/DeletionPurgeContractTests.cs),
  [`SqlDeletionBarrierTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SqlDeletionBarrierTests.cs).
