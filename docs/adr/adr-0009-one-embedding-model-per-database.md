# ADR-0009: One embedding model per database

## Status

Accepted. Date: 2026-11-08 (the M3 plan's date) for one model per database. The fixed size of 1536 was confirmed by the owner on
2026-10-28. Extracted from the M3 and M2 plans.

## Context

Nachos can embed text with an Azure OpenAI deployment or with a small local model. Changing the model looks like a configuration
change. But vectors from different models must never be compared. If both kinds are in one database, search still returns
results, and they are meaningless.

## Decision

- The store records the one model whose vectors it holds. In SQL Server this is the single-row table `dbo.EmbeddingSpace`.
- At startup, `EmbeddingSpaceCheck` compares the configured model with that record. On a mismatch, startup fails and the
  message names the command that fixes it.
- The way to change the model is `nachos embeddings reset --model <id>`. It sends conclusion vectors back to pending, deletes the message
  chunks and records the new model. The worker then embeds everything again.
- Every stored vector has 1536 dimensions. Both providers check the length, and the SQL schema fixes it. A larger model must be
  asked for 1536 dimensions. Local models give smaller vectors, which are padded with zeros. Padding does not change cosine
  distances.

## What must stay true

- The API and the worker check the model at startup, before they embed stored text or queries. Stores do not check it when they
  save a vector, so stop every API and worker before a reset.
- A database without a record is stamped automatically only if it holds no vectors, or if every vector is known to come from the
  configured model. Message chunk vectors do not record a model, so a database that has any is refused.
- If the database cannot be reached at startup, no stored text or query is embedded until the check has passed. Background work waits. A request that
  needs an embedding of its query gets `503` and can be retried. `ClosedEmbeddingGateTests` covers the requests.
- `VectorSpace.Dimensions` and the `VECTOR (1536)` columns change together. `M2SchemaTests` and `M3SchemaTests` pin the columns
  at 1536. No test compares them with the constant directly.

`EmbeddingSpaceCheckTests` covers the check. `EmbeddingSpaceContractTests` covers the record and the reset on both providers.

## Consequences

Switching models means embedding all data again. Until that finishes, the affected rows are missing from vector search; lexical
search still finds messages. The reset command does not detect a running host. Padded local vectors use about four times the
storage they need.

## Sources

- Spec: [7.4 Postgres-feature equivalents](../superpowers/specs/2026-10-07-nachos-design.md#74-postgres-feature-equivalents) (embedding dimensions).
- Plans: M3 [Task 11: Local embeddings option](../superpowers/plans/2026-11-08-nachos-m3-recall.md#task-11-local-embeddings-option); M2
  [owner decision Q2](../superpowers/plans/2026-10-28-nachos-m2-memory-formation.md#owner-decisions-2026-10-28).
- Code: [`EmbeddingSpaceCheck`](../../src/Nachos.Core/Llm/EmbeddingSpaceCheck.cs),
  [`EmbeddingSpace.sql`](../../src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/EmbeddingSpace.sql),
  [`VectorSpace`](../../src/Nachos.Abstractions/Domain/VectorSpace.cs),
  [`EmbeddingCommands`](../../src/Nachos.Cli/EmbeddingCommands.cs).
- Tests: [`EmbeddingSpaceCheckTests`](../../test/Nachos.Core.Tests/Llm/EmbeddingSpaceCheckTests.cs),
  [`EmbeddingSpaceContractTests`](../../test/Nachos.Testing/EmbeddingSpaceContractTests.cs).
