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
   answers `202`. A repeated delete returns the same job.
2. **The job.** A worker cancels the target's other work, deletes its rows in bounded batches, and removes the target row last.
   After that, the name can be used again.

While the target is `Deleting`, ordinary writes under it are refused with `409`. A late worker result is discarded.

## What must stay true

- A write that adds or changes content under a workspace or session passes `WriteAdmission` in its own transaction. The admission
  takes a shared lock on the parent row, held to the commit. Without a transaction, it throws. An update of the workspace row
  itself checks the lifecycle state in its own `UPDATE` instead.
- Acceptance takes its exclusive lock before it checks anything. Checking first would allow a race, for example with a new session.
- Lock order is lease rows, then the workspace row, then session rows in `Id` order, then child rows.
- Only the deletion job may write under a `Deleting` target. Its item must match the target's `DeletionJobId`, and its lease must
  still be held.
- The job can stop and resume. Its progress is the set of rows still in the store; there is no separate checkpoint record.
- If the job fails for good, the target stays `Deleting` and writes stay blocked.

`DeletionContractTests` and `DeletionPurgeContractTests` run against both providers. `SqlDeletionBarrierTests` covers the races
in SQL Server.

## Consequences

A new table under a session or workspace needs a step in the purge. A new write path needs an admission check. `202` means
"accepted", not "gone"; clients follow the job through the workspace's jobs route.

## Sources

- Spec: [13. Deletion semantics](../superpowers/specs/2026-10-07-nachos-design.md#13-deletion-semantics) and
  [13.1 Deletion write barrier](../superpowers/specs/2026-10-07-nachos-design.md#131-deletion-write-barrier-normative).
- Code: [`WriteAdmission`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Storage/WriteAdmission.cs), [`SqlDeletionStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDeletionStore.cs),
  [`DeletionService`](../../src/Nachos.Core/Deletion/DeletionService.cs).
- Tests: [`DeletionContractTests`](../../test/Nachos.Testing/DeletionContractTests.cs),
  [`DeletionPurgeContractTests`](../../test/Nachos.Testing/DeletionPurgeContractTests.cs),
  [`SqlDeletionBarrierTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SqlDeletionBarrierTests.cs).
