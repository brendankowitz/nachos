# ADR-0011: JSON is stored as checked text

## Status

Accepted. Date: 2026-10-07 (the design spec's date). Extracted from the design spec, which credits a review of milestone M1. The
M2 plan, dated 2026-10-28, applied it to two later columns.

## Context

Callers attach their own JSON to workspaces, peers, sessions and messages, and expect to read it back unchanged. Both supported
SQL platforms have a native `json` type, so changing the columns to it looks like an easy modernization.

## Decision

This decision is about the SQL Server provider. The in-memory provider keeps JSON objects.

Metadata, configuration, work item payloads and peer card entries are stored as `nvarchar(max)`. A `CHECK` constraint with
`ISJSON` requires a JSON object, or a JSON array for `PeerCards.Entries`.

`PeerCards.EntrySources`, beside `Entries`, is the one exception. It holds a JSON object that maps the exact text of an entry to the
ids of the conclusions the entry rests on. `NULL`, or an entry that the object does not name, means that no source is
recorded, as for an entry that the API added or changed, or a card stored before the column existed. An API write keeps the sources of the entries it leaves unchanged.
The column has no `ISJSON` check, because a constraint added to an existing table makes the upgrade need review. Without
it, adding the nullable column is an automatic, safe change.

The native `json` type was rejected. The spec records the reason: SQL Server 2025 rounds numbers with an exponent through floating
point, and limits numbers to 38 digits with 10 decimal places. That would silently change stored metadata.

## What must stay true

- Number text in metadata is stored as the caller wrote it. `1e2` stays `1e2`, and a 40-digit number keeps every digit. Nothing
  normalizes or rounds it. `SqlJsonFidelityTests.Number_RoundTripsByteForByte` covers this.
- Filters compare numbers by exact value, whatever their spelling, so `100` finds `1e2`.
  `SqlJsonFidelityTests.Number_AnySpelling_IsFoundByAnExactFilter` covers this.
- Each of these columns except `PeerCards.EntrySources` has its `ISJSON` check. `SqlJsonFidelityTests.JsonColumn_IsNvarcharMax_WithAnObjectCheck` checks the type and
  the constraint of the workspace, peer, session, membership and message columns. A new column of this kind needs its own case.
- A reader of `PeerCards.EntrySources` takes a value of any other shape to mean that no sources are known. It does not fail the
  card read. `DreamSchemaDeployTests.AMalformedCardSourcesValueReadsAsNoSources` covers this, and
  `DreamSchemaDeployTests.TheCardSourcesColumnIsAutoSafeOverTheSchemaWithoutIt` covers the upgrade.
- Caller metadata and configuration enter and leave the SQL Server provider through `SqlJson`, which validates them on the way in.

## Consequences

SQL reads the text with functions such as `JSON_VALUE` and `OPENJSON`. Exact number comparison needs its own SQL functions,
`dbo.JsonNumberOrderKey` and `dbo.JsonNumberOrderKeyLong`. `OPENJSON` cuts object keys at 4,000 characters, so this provider
rejects a longer key in metadata.

## Sources

- Spec: [7.2 Schema](../superpowers/specs/2026-10-07-nachos-design.md#72-schema-sql-server-nachosdatalayersqlserverdatabase),
  [7.3 Schema lifecycle](../superpowers/specs/2026-10-07-nachos-design.md#73-schema-lifecycle-ignixa-pattern) and
  [7.4 Postgres-feature equivalents](../superpowers/specs/2026-10-07-nachos-design.md#74-postgres-feature-equivalents).
- M2 plan: [divergence D5](../superpowers/plans/2026-10-28-nachos-m2-memory-formation.md#spec-vs-code-divergences-resolved-by-this-plan).
- Code: [`SqlJson`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Storage/SqlJson.cs), [`SqlFilterCompiler`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Filtering/SqlFilterCompiler.cs),
  [`Workspaces.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/Workspaces.sql),
  [`PeerCards.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/PeerCards.sql),
  [`SqlPeerCardStore`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlPeerCardStore.cs),
  [`JsonNumberOrderKey.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Functions/JsonNumberOrderKey.sql).
- Tests: [`SqlJsonFidelityTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SqlJsonFidelityTests.cs),
  [`DreamSchemaDeployTests`](../../test/Nachos.DataLayer.SqlServer.Tests/DreamSchemaDeployTests.cs).
