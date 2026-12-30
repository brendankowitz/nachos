# Architecture decision records

A record here explains one decision that shapes the code and that is easy to undo by accident. Read the record before
you change the code it names.

The [design spec](../superpowers/specs/2026-10-07-nachos-design.md) stays the full description of the system. A record is
shorter: it says what was decided, why, and what must stay true. The records below were extracted from the spec and the
milestone plans, and checked against the code.

| Record | Decision | Date | Status |
|---|---|---|---|
| [ADR-0001](adr-0001-database-project-owns-the-schema.md) | The SQL database project owns all table DDL; no EF Core migrations | 2026-10-07 | Accepted |
| [ADR-0002](adr-0002-clean-room-rule.md) | Clean-room rule: nobody building Nachos reads Honcho source or prompts | 2026-10-07 | Accepted |
| [ADR-0003](adr-0003-stores-are-not-a-unit-of-work.md) | Store methods share no transaction; `IMemoryStore` is not a unit of work | 2026-10-28 | Accepted |
| [ADR-0004](adr-0004-sql-work-queue-with-fenced-leases.md) | Background work uses a SQL queue with fenced leases | 2026-10-07 | Accepted |
| [ADR-0005](adr-0005-nachos-owns-the-tool-loops.md) | Nachos owns its tool loops; no Agent Framework | 2026-12-11 | Accepted |
| [ADR-0006](adr-0006-one-visibility-policy.md) | One `VisibilityPolicy` for every memory read | 2026-10-07 | Accepted |
| [ADR-0007](adr-0007-deletion-barrier-and-job.md) | Deletion is a write barrier plus a background job | 2026-10-07 | Accepted |
| [ADR-0008](adr-0008-membership-follows-arrival-order.md) | Session membership follows arrival order, not message dates | By 2026-12-11 | Accepted |
| [ADR-0009](adr-0009-one-embedding-model-per-database.md) | One embedding model per database, stored at 1536 dimensions | 2026-11-08 | Accepted |
| [ADR-0010](adr-0010-exact-vector-search-with-a-cap.md) | Vector search is exact, with a candidate cap for workspace search | 2026-10-07 | Accepted |
| [ADR-0011](adr-0011-json-stored-as-text.md) | JSON is stored as checked text, not in the native `json` type | 2026-10-07 | Accepted |
| [ADR-0012](adr-0012-dream-outcome-in-the-error-column.md) | A dream's outcome is recorded in the work item's `Error` column, not in its status | 2026-12-17 | Accepted |

The date is the one the source gives for the decision. When the source gives none, it is the date of the source
document. "By" marks the earliest later document that already relies on the decision.

## When to write a record

Write one when a decision meets both conditions:

- a newcomer could reasonably undo it, because the usual approach looks simpler or more familiar;
- undoing it would break a guarantee, or would be expensive to reverse.

Do not write one for a choice that a compiler error or one local comment already explains. New behavior is still
described in the spec; the record links to it.

## How to write one

1. Copy [template.md](template.md) to `adr-NNNN-short-title.md`, with the next free number. Numbers are never reused.
2. Give only reasons that were actually part of the decision. If no reason was recorded, say so.
3. Name the code and the tests that carry the decision.
4. Add a row to the table above.
5. Check the links: in `.github/scripts`, run `npm ci --ignore-scripts --no-fund --no-audit`, then `node validate-docs.mjs`.

## Statuses

| Status | Meaning |
|---|---|
| Proposed | Under discussion. The code does not have to follow it yet. |
| Accepted | In force. The code follows it. |
| Superseded | Replaced by a later record. Kept for history. |

## How a record is superseded

Do not rewrite the decision in an accepted record. Write a new record that says what changed and why, and link to the old
one. In the old record, change only the status, to `Superseded by` and a link to the new one. Update both rows in the
table. Make these edits in the same pull request as the code change.

Small corrections, such as a renamed file or a broken link, are made in place.
