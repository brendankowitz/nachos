# ADR-0004: A SQL work queue with fenced leases

## Status

Accepted. Date: 2026-10-07 (the design spec's date). Extracted from the design spec. The choice of inline SQL over stored
procedures comes from the M2 plan, dated 2026-10-28.

## Context

Derivation, summaries, dreams and deletion run in the background. A message broker is a common choice for this. But the queue
must agree with the database: a message must never commit without its work. The spec compares its design with an independent
one, and both chose a queue in the database. The spec defers Service Bus.

A worker can also stop for a while, lose its lease, and then try to write. Its old result must not be stored.

## Decision

- Work is stored in `dbo.WorkItems`, written in the same transaction as the change that causes it.
- Items are grouped into work units. A worker leases a whole unit through `dbo.WorkUnitLeases`.
- Every lease has a fencing token that only grows. A handler's write checks the token in its own transaction. A worker that
  lost its lease gets `LeaseLostException` and writes nothing.
- Claiming uses inline SQL in `SqlWorkQueue`, not stored procedures.

## What must stay true

- One owner holds a unit at a time, and its items are processed in `Id` order.
- Every handler write checks the fence in its own transaction. A derivation stores its results and completes its items in one
  transaction. A deletion job or a dream may commit in several steps, each one fenced.
- A unit's next token is greater than every earlier one. Both stores remove a lease when its work completes, fails or is
  released, or when a deletion job fences it, so a token cannot be counted on the lease itself. SQL Server takes each token from
  the identity table `dbo.FencingTokens`, and the in-memory queue from one counter for the whole store.
  `SqlWorkQueueTests.AnEndedLease_LeavesNoRow_AndTheNextTokenIsStillGreater` covers SQL Server.
- In the SQL claim, `READPAST` needs `READCOMMITTEDLOCK`, because read committed snapshot is on. `ROWLOCK` must not be combined
  with `READCOMMITTEDLOCK`.
- In SQL Server, lock order is lease rows, then the workspace row, then session rows, then child rows. `SqlWorkQueue` and
  `WriteAdmission` document it. The claim is the exception: it locks a work item before the lease row, but it skips a
  lease row that another transaction holds. Only its insert of a new lease row can wait, for another claim of the same unit.
- A dream commit takes more locks in a fixed order: after the workspace and session rows, the pair's support lock, for a card
  refresh the work unit's application lock, the work item, the collection, the conclusions, and then the card. `SqlDreamStore`
  documents it.
- The in-memory queue follows the same contract. It is a lock-guarded table, not a `Channel`: consumers poll the same
  interface, so a channel would add nothing.

`WorkQueueContractTests` runs against both providers. `SqlWorkQueueTests` covers concurrent claims, reclaim races and deadlocks.

## Consequences

There is no broker to deploy. Workers poll the database. A new kind of work needs a task type, an `IWorkHandler`, and a fenced
store method for its writes.

## Sources

- Spec: [5. Cross-check](../superpowers/specs/2026-10-07-nachos-design.md#5-cross-check-against-the-independent-astra-mapping) (queue row),
  [10.2 Enqueue](../superpowers/specs/2026-10-07-nachos-design.md#102-enqueue-transactional), [10.3 Claim and lease](../superpowers/specs/2026-10-07-nachos-design.md#103-claim-and-lease) and
  [7.5 In-memory provider](../superpowers/specs/2026-10-07-nachos-design.md#75-in-memory-provider).
- M2 plan: [divergences D1, D2, D8 and D14](../superpowers/plans/2026-10-28-nachos-m2-memory-formation.md#spec-vs-code-divergences-resolved-by-this-plan).
- Code: [`IWorkQueue`](../../src/Nachos.Abstractions/Stores/IWorkQueue.cs), [`SqlWorkQueue`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlWorkQueue.cs),
  [`FencingTokens.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/FencingTokens.sql),
  [`IWorkHandler`](../../src/Nachos.Core/Worker/IWorkHandler.cs),
  [`QueueConsumerService`](../../src/Nachos.Core/Worker/QueueConsumerService.cs).
- Tests: [`WorkQueueContractTests`](../../test/Nachos.Testing/WorkQueueContractTests.cs),
  [`SqlWorkQueueTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SqlWorkQueueTests.cs).
