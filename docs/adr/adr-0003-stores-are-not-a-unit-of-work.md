# ADR-0003: Stores are not a unit of work

## Status

Accepted. Date: 2026-10-28 (the M2 plan's date). Extracted from the M2 plan and the design spec.

## Context

`IMemoryStore` exposes many stores, so it looks like a unit of work: call two stores, then commit both. It does not work that
way. The first design had a queue method that joined an ambient transaction. The code had no ambient transaction, and the M2
plan chose not to add one.

Some writes must still be atomic. A message must not commit without the work that derives memory from it.

## Decision

Store methods share no transaction. In the SQL Server provider, each method opens its own connection, and one that needs a
transaction begins and commits its own. The in-memory provider makes a method's changes under its own locks. When several
writes must succeed or fail together, they belong to **one** store method:

- `IMessageStore.AppendAsync` stores messages, chunks and work items together.
- `IConclusionStore.CommitDerivationAsync` stores a batch's results and completes its work items together.
- `IDeletionStore.BeginDeleteSessionAsync` and `BeginDeleteWorkspaceAsync` change the lifecycle state and enqueue the job
  together.

## What must stay true

- Two store calls do not commit together, and code in `Nachos.Core` must not assume that they do.
- `IWorkQueue` has no general enqueue method. A producer whose work item must match another write enqueues it inside the store
  method that does that write.
- One store instance is safe for concurrent use, so an implementation cannot share a `DbContext` between calls.
  `StoreContractTests.GetOrCreate_IsIdempotentUnderConcurrency` overlaps calls on one store instance, in both providers.
- Appended messages and their derivation work commit together. `WorkQueueContractTests.Append_EnqueuesRepresentationWork_Atomically`
  runs against both providers.

## Consequences

A new atomic operation needs a new store method, or a new field on an existing request record, in both providers.

## Sources

- Spec: [7.1 Abstractions](../superpowers/specs/2026-10-07-nachos-design.md#71-abstractions-in-nachosabstractions) and
  [10.2 Enqueue (transactional)](../superpowers/specs/2026-10-07-nachos-design.md#102-enqueue-transactional).
- Plans: M2 [divergences D1 and D14](../superpowers/plans/2026-10-28-nachos-m2-memory-formation.md#spec-vs-code-divergences-resolved-by-this-plan); M3 [divergence D4](../superpowers/plans/2026-11-08-nachos-m3-recall.md#spec-vs-code-divergences-resolved-by-this-plan).
- Code: [`IMemoryStore`](../../src/Nachos.Abstractions/Stores/IMemoryStore.cs),
  [`SqlStoreRuntime.OpenAsync`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Storage/SqlStoreRuntime.cs), [`SqlMessageStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlMessageStore.cs),
  [`SqlConclusionStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlConclusionStore.cs), [`SqlDeletionStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDeletionStore.cs).
- Tests: [`WorkQueueContractTests`](../../test/Nachos.Testing/WorkQueueContractTests.cs),
  [`StoreContractTests`](../../test/Nachos.Testing/StoreContractTests.cs).
