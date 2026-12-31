# ADR-0001: The SQL database project owns the schema

## Status

Accepted. Date: 2026-10-07 (the design spec's date). Extracted from the design spec. The full-text exception comes from the
M3 plan, dated 2026-11-08.

## Context

Nachos uses EF Core in its SQL Server provider, so adding an EF Core migration looks like the normal way to change a table.
It is not. Managing the schema with a SQL database project and dacpac deployment was part of the original request.

Nachos supports two SQL platforms, Azure SQL Database and SQL Server 2025. Each needs its own dacpac target.

## Decision

- `Nachos.DataLayer.SqlServer.Database` is the single source of truth for DDL.
- `Nachos.DataLayer.SqlServer.Database.Sql2025` has no DDL of its own. It compiles the same `.sql` files for SQL Server 2025.
- EF Core maps queries only. It never creates or migrates a schema.
- Both dacpacs are embedded in the provider. `SchemaDeployer` picks one for the connected server and deploys it with DacFx.

The spec does not record a separate reason for rejecting EF Core migrations.

## What must stay true

- A schema change is an edit to the `.sql` files of the first project. `NoEfMigrationsTests` fails if the SQL Server provider
  gains a migration or a call such as `EnsureCreated`.
- The schema uses only features that both platforms have, because both builds validate the same files.
- `AllowIncompatiblePlatform` is never set. No test covers this directly.
- Automatic deployment is off by default. When it is on, an existing database gets only changes classified as auto-safe.
  `SchemaGateTests` covers this.
- Full-text DDL stays out of the dacpac. A dacpac with `CREATE FULLTEXT INDEX` does not deploy to a server without Full-Text
  Search. `FullTextIndexMaintenance` creates that index at runtime instead. `M3SchemaNoFtsTests` deploys the dacpac to a
  server without Full-Text Search.
- A deployment leaves an index that the schema does not define in place (`DropIndexesNotInSource` is off in `SchemaDeployer`).
  Otherwise it would drop the full-text index. `SchemaDeployerTests` covers this.

## Consequences

A change that is not auto-safe needs an operator to review it and run `nachos schema upgrade --approve-reviewed`. Prefer
additive changes. After a column change, update the EF Core mapping by hand; nothing generates one from the other. An
upgrade that must remove an old index needs an explicit script.

## Sources

- Spec: [7.3 Schema lifecycle](../superpowers/specs/2026-10-07-nachos-design.md#73-schema-lifecycle-ignixa-pattern) and [1.1 What was asked](../superpowers/specs/2026-10-07-nachos-design.md#11-what-was-asked).
- M3 plan: [divergence D1](../superpowers/plans/2026-11-08-nachos-m3-recall.md#spec-vs-code-divergences-resolved-by-this-plan), full-text DDL.
- Code: [the database project](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Nachos.DataLayer.SqlServer.Database.sqlproj),
  [`SchemaDeployer`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Schema/SchemaDeployer.cs), [`SchemaGate`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Schema/SchemaGate.cs),
  [`NachosDbContext`](../../src/DataLayer/Nachos.DataLayer.SqlServer/NachosDbContext.cs), [`FullTextIndexMaintenance`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Search/FullTextIndexMaintenance.cs).
- Tests: [`NoEfMigrationsTests`](../../test/Nachos.DataLayer.SqlServer.Tests/NoEfMigrationsTests.cs),
  [`SchemaGateTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SchemaGateTests.cs),
  [`SchemaDeployerTests`](../../test/Nachos.DataLayer.SqlServer.Tests/SchemaDeployerFullTextTests.cs),
  [`M3SchemaNoFtsTests`](../../test/Nachos.DataLayer.SqlServer.Tests/Schema/M3SchemaNoFtsTests.cs).
