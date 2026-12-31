# ADR-0010: Exact vector search with a candidate cap

## Status

Accepted. Date: 2026-10-07 (the design spec's date) for exact search. The cap follows from a rule in the M3 plan, dated 2026-11-08,
and a benchmark. Extracted from the design spec, the M3 plan and the benchmark report.

## Context

Exact search compares the query with every candidate vector, so adding a vector index looks like a clear improvement. The spec
lists limits that prevent a simple one: the index cannot be deployed by a dacpac, the table needs an `int` clustered primary key,
and at least 100 vectors must exist first. It is a preview feature on SQL Server 2025.

The M3 benchmark measured workspace search at one million messages. Its 95th percentile was 5.7 seconds, against a budget of one second.

## Decision

- Vector search uses exact cosine distance, over rows first filtered by workspace, collection, session or peer.
- A **workspace** search compares at most `Nachos:Search:MaxVectorCandidates` chunks, the most recently stored first. The default is
  100,000. An empty value removes the cap.
- Session and peer searches have no cap. In SQL Server they already seek to their own chunks. In an earlier benchmark run that capped every
  scope, the median peer search rose from 0.6 to 1.6 seconds.
- An approximate index is planned for milestone M7 as an option that is off by default. It must first reach a recall target against exact search.

## What must stay true

- Deduplication and every distance threshold use exact distances. `SqlWorkQueueTests.VectorNearest_MatchesInMemory` compares SQL
  results and distances for conclusions with an exact calculation.
- "Most recent" means storage order, not `created_at`, because a client may set that date in the past.
- Both providers apply the cap in the same way. `SearchContractTests` covers this.
- The cap is passed for workspace scope only. `VectorCandidateCapTests` covers this.
- A vector index does not go into the database project. See [ADR-0001](adr-0001-database-project-owns-the-schema.md).

## Consequences

In a workspace with more chunks than the cap, the vector half of a workspace search misses the chunks stored first. Lexical
search still covers all messages.
The cap limits only the vector half: the benchmark still measured workspace search above one second at one million messages.

## Sources

- Spec: [7.4 Postgres-feature equivalents](../superpowers/specs/2026-10-07-nachos-design.md#74-postgres-feature-equivalents),
  [11.5 Search](../superpowers/specs/2026-10-07-nachos-design.md#115-search) and row R1 of [21. Risks and open questions](../superpowers/specs/2026-10-07-nachos-design.md#21-risks-and-open-questions).
- M3 plan: [Task 10, benchmark decision rule](../superpowers/plans/2026-11-08-nachos-m3-recall.md#task-10-search-benchmark-r1-apphost-smoke-docs).
- Benchmark: [M3 search benchmark](../../research/m3-search-benchmark.md).
- Code: [`SearchOptions`](../../src/Nachos.Core/Configuration/SearchOptions.cs),
  [`HybridSearchService`](../../src/Nachos.Core/Search/HybridSearchService.cs),
  [`SqlMessageSearch.VectorAsync`](../../src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlMessageSearch.cs).
- Tests: [`VectorCandidateCapTests`](../../test/Nachos.Core.Tests/Search/VectorCandidateCapTests.cs),
  [`SearchContractTests`](../../test/Nachos.Testing/SearchContractTests.cs).
