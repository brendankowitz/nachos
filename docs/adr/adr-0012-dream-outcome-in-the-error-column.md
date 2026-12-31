# ADR-0012: A dream's outcome is recorded in the `Error` column

## Status

Accepted. Date: 2026-12-17 (the M5 plan's date). Extracted from the M5 plan and the design spec.

## Context

A dream can end in more ways than other background work: it can succeed in part, be cancelled because a condition for it no longer holds, or find
that its workspace or session is being deleted. The first design made "partially succeeded" a status of the work item. A new
value of `WorkItems.Status` still looks like the obvious place for these outcomes.

But `WorkItems.Status` has a `CHECK` constraint that allows four values. Widening it alters an existing constraint, and that is
not a change that an automatic schema upgrade may make. See [ADR-0001](adr-0001-database-project-owns-the-schema.md).

## Decision

A finished dream is stored with the status `Succeeded`. The item's `Error` column holds a fixed text that says how it ended:

| `Error` | Outcome |
|---|---|
| `NULL` | Succeeded |
| `partially_succeeded:` and a sorted, comma-separated list of reasons | Partially succeeded |
| `cancelled_new_activity`, `cancelled_not_due`, `cancelled_disabled`, `cancelled_scope` | Cancelled |
| `resource_deleted` | Deleted |

A dream that fails until its attempts are used up is dead-lettered, like any other work. The outcomes `Failed` and `Unknown` exist
only when an item is classified or reported. They are never stored.

`DreamOutcomes` defines the texts, and `DreamOutcomes.Classify` turns a finished item's status and error into an outcome.

## What must stay true

- A text in `Error` does not mean that the dream failed, and the status `Succeeded` does not mean that it did all its work.
  Neither column is enough alone. `DreamOutcomesTests` covers how the two are read together.
- The `Error` of an item that is not finished is the text of its last failed attempt, not an outcome. `Classify` refuses such an
  item.
- A dream that succeeds writes `NULL`, so the text of an earlier failed attempt does not stay.
  `DreamStoreContractTests.SuccessfulCompletionClearsPriorError` covers this on both providers.
- `Classify` is more lenient than the stores. It reads any text after `partially_succeeded:` as partially succeeded, without
  checking the reasons, and `superseded_by_workspace_deletion`, which the stores write only on deletion jobs, as `Deleted`. Any
  other unlisted text means `Unknown`, not success.
  `DreamOutcomesTests.UnrecognizedSucceededTextIsUnknown` and `DreamOutcomesTests.ClassifiesEveryCanonicalError` cover this.
- The worker does not read the row back to report an outcome. The store returns the outcome with the commit that ended the
  dream. `DreamHandlerTests.OutcomeComesFromTheTerminalCommitResult` covers this.
- The column is not a dream history. Items with the status `Succeeded` are pruned after the retention period, so a missing item
  says nothing about whether a dream ran. A dream that changed memory also has a row in `DreamRuns`, which records what it
  created and deleted and has a retention of its own ([INV-31](../invariants.md#dream-history)).

## Consequences

A new outcome or reason needs no schema change, but it needs a text in `DreamOutcomes` and a row in the
[outcome table](../site/src/content/docs/concepts/dreaming.mdx) of the dreaming page. A query for failed work must look
at the status, because a filter on `Error` also finds dreams that ended as intended. The jobs route lists deletion jobs only, so
clients do not see these texts. Operators see the outcome in telemetry.

## Sources

- Spec: [10.4 Outcomes](../superpowers/specs/2026-10-07-nachos-design.md#104-outcomes-δ-explicit-states).
- M5 plan: [divergences D2, D23, D30 and D43](../superpowers/plans/2026-12-17-nachos-m5-dreaming.md#spec-vs-code-divergences-resolved-by-this-plan).
- Code: [`DreamOutcomes`](../../src/Nachos.Abstractions/Domain/DreamOutcomes.cs),
  [`WorkItems.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/WorkItems.sql),
  [`SqlDreamStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs),
  [`InMemoryDreamStore`](../../src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs),
  [`DreamHandler`](../../src/Nachos.Core/Dreaming/DreamHandler.cs).
- Tests: [`DreamOutcomesTests`](../../test/Nachos.Abstractions.Tests/DreamOutcomesTests.cs),
  [`DreamStoreContractTests`](../../test/Nachos.Testing/DreamStoreContractTests.cs),
  [`DreamHandlerTests`](../../test/Nachos.Core.Tests/Dreaming/DreamHandlerTests.cs).
