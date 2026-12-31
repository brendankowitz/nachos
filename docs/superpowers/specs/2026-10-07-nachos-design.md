# Nachos — .NET / Azure Memory Server for Stateful Agents (Design Spec)

| | |
|---|---|
| **Status** | Proposed (draft for review) |
| **Date** | 2026-10-07 |
| **Reference system** | [plastic-labs/honcho](https://github.com/plastic-labs/honcho) v3 API. Research baseline: server `3.2.2`, `main` @ `e8d8b4a`. **Wire-conformance pin:** the public OpenAPI `3.6.0` (see R4). |
| **Cross-check** | [`research/2026-10-07-honcho-feature-map-astra.md`](research/2026-10-07-honcho-feature-map-astra.md), an independent mapping by a GPT-6 Astra research agent |
| **License** | MIT (clean-room; see §3) |

---

## 1. Intent

### 1.1 What was asked

*Historical.* This is the owner's original request of 2026-10-07, kept as asked. Where the build departs from it, the section that owns the behavior says so in a Δ note; the agent layer is the departure that matters most (below, and §11.1).

- Build a .NET version of Honcho that is easy to deploy to Azure.
- Ship it **both** as a core library that runs in-process **and** as a hosted service that wraps the same core.
- Keep the REST API **mostly compatible** with Honcho `/v3`: same concepts and routes, with deviations allowed where .NET or Azure idioms are clearly better.
- Put storage behind a **pluggable abstraction backed by SQL Server / Azure SQL**. Manage the schema with an SDK-style **SQL Database Project and dacpac deployment, as in Ignixa**. For now the only other provider is in-memory, for tests.
- **Hosting:** Azure Container Apps through `azd` + Bicep, with API and worker as separate apps. Use .NET Aspire for local development.
- **Agent layer:** Microsoft Agent Framework, which succeeds Semantic Kernel and is built on `Microsoft.Extensions.AI`. Δ (M4) As built, Agent Framework is not adopted: the agents are `Microsoft.Extensions.AI` (`IChatClient`) pipelines with Nachos's own policy layer, and the dialectic's tool loop is Nachos-owned (§11.1).
- **Auth:** Honcho-style scoped JWT keys **plus** Entra ID for admin and service callers.
- **Scope:** one spec covering **full Honcho v3 functional parity**: dreamer, scopes, webhooks, workspace chat, MCP.
- **Licensing:** clean-room reimplementation. Write our own prompts and keep MIT.
- **Docs (added by owner, 2026-10-07):** a **polished README in the style of `ignixa-fhir`**, and a **polished documentation site built with Astro**, deployable to **GitHub Pages** (§22).

### 1.2 Assumptions (correct these in review)

- Target **.NET 10 (LTS)** and C# 14, with central package management (`Directory.Packages.props`) and `global.json` pinned like Ignixa.
- The primary production database is **Azure SQL Database**. **SQL Server 2025** is supported for self-hosting in production (its own dacpac target; §7.3) and for local and dev containers.
- The default LLM and embedding provider is **Azure OpenAI / Microsoft Foundry** with managed identity. Other `IChatClient` providers (OpenAI, Anthropic, Ollama) are configuration, not code.
- "Mostly compatible" means the **upstream Python/TS SDKs should work against Nachos for every route Nachos implements**. Each intentional deviation is listed in §9.4.
- The product is single-deployment and multi-workspace. Hosted-Honcho organization provisioning and billing are out of scope.

### 1.3 Success criteria

1. `azd up` from a clean clone provisions a working deployment in a fresh subscription in about 20 minutes or less, using managed identity end to end and no secrets in config. It is only ever run with the owner's consent (§18.3).
2. The upstream Honcho Python and TypeScript SDKs pass a curated conformance suite against Nachos (§17, item 3).
3. A .NET app can call `services.AddNachos(...)` and get the same memory behavior in-process, with no HTTP server.
4. Memory quality on the Nachos evaluation set is at least as good as a pinned Honcho baseline (§17, item 4).
5. No Honcho source code or prompt text appears in this repository (§3).

---

## 2. Goals and non-goals

**Goals**

- Cover all v3 resources: Workspaces, Peers, Sessions (and membership), Messages (including upload), Conclusions, Scopes, Keys, Webhooks, queue status, dream scheduling, peer chat, workspace chat, representation, peer card, peer context, session context, summaries, and search.
- Provide all four reasoning agents (Deriver, Summarizer, Dialectic, Dreamer), built on `Microsoft.Extensions.AI` (Δ (M4): Agent Framework is not adopted; the dialectic's tool loop is Nachos-owned, §11.1. Δ (M5, D8 and the plan's Reuse decision): the dream specialists use their own Nachos-owned tool loop, §11.10).
- Provide a native .NET client SDK, a native MCP server, and an admin CLI.
- Ship an Ignixa-style README and an Astro (Starlight) documentation site published to GitHub Pages, kept current every milestone (§22).
- Provide Azure-native operations: managed identity, Key Vault, OpenTelemetry to Application Insights, KEDA scaling, and dacpac schema lifecycle.
- Fix reliability gaps that the cross-check found (transactional enqueue, explicit failure states, durable webhook retries, hard token budgets, centralized visibility policy) without changing the wire contract.

**Non-goals**

- Byte-for-byte Honcho behavior or prompt parity. Parity is measured by contract tests and evaluations.
- Honcho's legacy `/v2` (App/User) API ([#4](https://github.com/brendankowitz/nachos/issues/4)).
- Storage providers beyond SQL Server and in-memory, such as Postgres, Cosmos DB, Turbopuffer, LanceDB, Qdrant, or Chroma.
- Redis as a required dependency. `HybridCache` is used in-process, and distributed caching is optional.
- Honcho's hosted dashboard, billing, and org provisioning.
- Importing data from an existing Honcho deployment. This is a follow-up spec after M6 ([#3](https://github.com/brendankowitz/nachos/issues/3)).

---

## 3. Clean-room and licensing rules

Honcho is **AGPL-3.0**. Nachos is **MIT**. A language change is not a licensing boundary, so:

1. **Implementers do not read Honcho source** (`src/`, `sdks/`, `mcp/`) while building Nachos. Their inputs are this spec, Honcho's public documentation and OpenAPI description, and **black-box behavior** observed by running Honcho and its SDKs.
2. **No prompt text is copied.** Every prompt in Nachos is authored from the behavioral requirements in §11. Prompts live in `src/Nachos.Core/Prompts/*.md`, and each one carries an authorship note.
3. Configuration **defaults and numbers** (for example, "short summary every 20 messages") are functional facts. Matching them is allowed and encouraged for parity.
4. **Wire names** (route paths, JSON field names, JWT claim names, header names) are interface facts. Nachos matches them for compatibility.
5. The upstream SDKs and MCP server are used **only as external test clients**. They are installed from npm or PyPI in the conformance pipeline and are never vendored.
6. The research appendix cites Honcho source lines as **behavioral evidence** for the spec author. It is not implementation guidance.
7. **Third-party licenses use artifact-based tiers** (engineering policy, not legal advice; Principal-tier decision on PR #1).
   - **Distributed artifacts** (NuGet packages, container images, CLI tools, the published docs site's assets, and any embedded third-party code) may use only: MIT, MIT-0, Apache-2.0, BSD-2-Clause, BSD-3-Clause, 0BSD, ISC, MS-PL, Unlicense, CC0-1.0, BlueOak-1.0.0, Zlib, PSF-2.0, or Python-2.0.
   - **Non-distributed development/build/CI dependencies** may additionally use EPL-2.0 or MPL-2.0 when used unmodified (for example `elkjs`, used only by the docs Mermaid validator).
   - GPL, AGPL, LGPL, and SSPL are never allowed in distributed artifacts.
   - **Unicode data (owner, approved by the owner on 2026-12-29, Unicode 16.0.0 data files only):** data generated from the Unicode 16.0.0 data files may ship under Unicode-3.0, with its notice in `THIRD-PARTY-NOTICES.md`. Another Unicode version needs a new approval.
   - **Docs generation (owner, PR #6 comment 6084081762):** build-time libraries used only to generate the docs site are not distributed and are not blocked by these tiers. Anything they emit into the published site is distributed and is.
   - **Microsoft libraries (owner, 2026-10-07 and PR #6 comment 6083936795: "I'm ok accepting any of the Ms library licenses"):** packages published by Microsoft under Microsoft's own license terms, including `Microsoft.SqlServer.DacFx` (Distributable Code, required for §7.3), may ship. Their required notices are reproduced or linked in `THIRD-PARTY-NOTICES.md`, and third-party components bundled inside them keep their own obligations.
   - **Container bases:** Microsoft .NET images on `mcr.microsoft.com` and the digest-pinned deploy-time placeholder image (§18.2) are unmodified third-party platform, not evaluated against the package allowlist. Everything Nachos adds on top is.
   - Required license texts and notices go in `THIRD-PARTY-NOTICES.md`.
   - **Enforcement is by review, not tooling (owner decision, 2026-10-28).** Whoever adds or upgrades a dependency that ships checks its license against these tiers. There is no automated license audit or per-package evidence record; the earlier fail-closed audit was removed.

---

## 4. Honcho feature map → Nachos

Legend for the **M** column: milestone in §20. Δ marks an intentional deviation or improvement.

### 4.1 Resources and data

| Honcho capability | Nachos mapping | M |
|---|---|---|
| Workspace: root tenant with metadata, internal metadata, configuration | `Workspaces` table. Every repository call is workspace-scoped. Composite unique key `(WorkspaceId, Name)` on all children. | M1 |
| Peer: human or agent participant; per-peer config (`observe_me`) | `Peers` table. Typed `PeerConfiguration`. | M1 |
| Session: conversation container, `is_active`, many-to-many peers | `Sessions` table, plus an explicit join entity `SessionPeers` with membership config (`observe_me`, `observe_others`) and its `Seq` membership windows in `SessionPeerWindows` (§9.4 entries 18-19); `JoinedAt`/`LeftAt` remain as a compatibility projection. | M1 |
| Message: ordered by `seq_in_session`; public ID; token count; batch create 1–100; metadata-only update | `Messages` table. Sequence numbers are allocated atomically from `Sessions.NextMessageSeq`. Public ID is a nanoid. Token count is `o200k_base`, as tiktoken counts it (Nachos's managed counter). | M1 |
| Public `metadata` vs `internal_metadata` vs `configuration` | Three separate columns, each `nvarchar(max)` with an `ISJSON` object check (§7.3). Public APIs can never write internal metadata. | M1 |
| Hierarchical config: message → session → workspace → global | `IConfigurationResolver` returns a `ResolvedConfiguration` and records the source of each value. | M1 |
| Collections keyed by (observer, observed) | `Collections` table, internal only (no public route). | M2 |
| Documents exposed publicly as **Conclusions**; levels `explicit`/`deductive`/`inductive`/`contradiction`; `times_derived`; provenance | `Conclusions` + `ConclusionSources` (ordered derived → source edges). Soft-delete tombstone `DeletedAt`, then hard delete by the reconciler. | M2 |
| Peer card (per observer → observed) | Δ First-class `PeerCards` table (Honcho stores cards in peer internal metadata). Wire shape stays a list of strings. | M2 |
| Session summaries (short and long) | Δ First-class `SessionSummaries` table (Honcho stores them in session internal metadata). Each row records coverage message ID and token count. | M3 |
| Named scopes (`scope.<name>` hidden observer peers) | Δ First-class `Scopes` + `ScopeSessions`, with an internal observer peer kept for the shared observer/observed mechanics. Same wire contract. | M6 |
| Session clone (optionally up to a message) | Transactional clone service. Copies messages, memberships, metadata, and config. Does **not** copy conclusions or summaries, matching upstream. | M6 |
| File upload → messages (PDF/text/JSON, 5 MiB) | Multipart endpoint. PdfPig (`UglyToad.PdfPig`, **Apache-2.0**) for PDF text. Token-bounded chunking. | M6 |
| Deletion: session/workspace queued (202); conclusion tombstone (204) | Durable deletion jobs with explicit status (§13). | M3 |

### 4.2 Memory, reasoning, retrieval

| Honcho capability | Nachos mapping | M |
|---|---|---|
| Deriver: one structured-output LLM call per batch, extracting explicit atomic facts about the sender, fanned out to every observer collection | `DeriverAgent`: one `IChatClient.GetResponseAsync<ExtractionResult>` call (Δ (M4) Agent Framework is not adopted, §11.1). Fan-out persistence is a separate step. | M2 |
| Observe flags decide which observers receive facts | `ObserverResolver` combines peer config, session-peer config, and membership windows. | M2 |
| Exact and semantic dedup (cosine distance ≤ 0.05); explicit facts never dedup across sessions | `ConclusionDeduplicator`. Exact key is normalized content + level (+ session for explicit). Semantic check uses `VECTOR_DISTANCE`. A richness heuristic decides replacement. | M2 |
| Working representation: semantic + most-frequent + recent conclusions, formatted text | `RepresentationBuilder`, deterministic with no LLM call. | M2 |
| Peer context = representation + card, optionally from another peer's perspective | `PeerContextService`. | M2 |
| Session context: recent messages + summary + optional representation/card under a token budget | Δ `SessionContextAssembler` with **hard** budget partitions and a final check (§11.6). | M3 |
| Summarizer: short every 20 messages, long every 60, cumulative | `SummarizerAgent` (direct call, no tools). | M3 |
| Hybrid message search: vector + full-text + RRF; workspace/session/peer-perspective scopes | `HybridSearchService`: `VECTOR_DISTANCE` + `CONTAINSTABLE` (with `LIKE` fallback), fused with RRF (k = 60). | M3 |
| Dialectic peer chat: tool loop, 5 reasoning levels, SSE streaming, structured output, evidence | Δ (M4) `DialecticService`: prefetch, a Nachos-owned tool loop over `AIFunction` tools, then a synthesis call (§11.7). It is not a `ChatClientAgent`: Agent Framework is not adopted in M4 (§11.1). Level profiles come from options. M4 builds the Core service (`NachosService.ChatAsync` and `StreamChatAsync`) with all seven tools and the session history, and the `POST P/chat` route over it (authorization, status mapping, SSE framing; §9.1–9.3); `POST W/chat` stays `501` until M6. | M4 |
| Workspace chat: multi-peer orientation, then mandatory recall tools | `WorkspaceDialecticAgent`. | M6 |
| Dreamer: scheduled `omni` (deduction → induction) and `card_refresh` | `DreamOrchestrator` with `DeductionSpecialist`, `InductionSpecialist`, and `CardRefreshSpecialist` agents. Δ (M5, D39, D8) The orchestrator is a design name, realised by four classes: `DreamHandler` (leasing, begin, dispatch, telemetry), `OmniDream` and `CardRefreshDream` (the runs) and `DreamScheduler` (the gates). The specialists are the three agents `dream-deduction`, `dream-induction` and `dream-card-refresh` (§11.10). | M5 |
| Dream scheduling: count, idle, and min-interval thresholds; cancel when there is new activity | `DreamScheduler` (worker-hosted). Δ (M5, D7, D39) Shipped; its gates and cancel rule are in §11.10 and its hosting in §10.5. | M5 |
| Surprisal-based prioritization (optional, off by default upstream) | `IConclusionPrioritizer`. Default is recency/under-explored. A novelty strategy is available behind a flag. | M7 |
| Reasoning chain traversal (premises ↔ conclusions) | `get_reasoning_chain` tool over `ConclusionSources`, bounded by depth. Δ (M4) The tool walks premises (`SourceIds`) only, breadth-first. Every stored conclusion is explicit and has no premises until M5 derives higher-level ones, so until then a chain is the conclusion itself and the higher-level prefetch is empty. The reverse direction (conclusions derived from one) needs a `ConclusionSources` query and is M5's. Δ (M5, D9) Shipped: `get_reasoning_chain` takes `direction` (`premises`, the default, `derived` or `both`) over a policy-filtered reverse read, and the prefetch includes the conclusions derived from the explicit rows it retrieved (§11.7). Dreams are what create higher-level conclusions, so chains and the prefetch are no longer limited to the conclusion alone once a dream has run. | M4 (premises), M5 (derived) |

### 4.3 Platform

| Honcho capability | Nachos mapping | M |
|---|---|---|
| Postgres queue table + work-unit ownership; at-least-once | SQL `WorkItems` + `WorkUnitLeases`. Claimed with an RCSI-safe `UPDLOCK, READPAST, READCOMMITTEDLOCK` path (§10.3). Δ Enqueue happens in the **same transaction** as the write (§10). | M2 |
| Reconciler: embed pending rows, clean the queue, hard-delete tombstones | `ReconcilerService` (worker-hosted, with a lease so only one replica runs). | M2 |
| Queue status endpoint | Same DTO. Δ Plus an `/v3/workspaces/{id}/jobs` extension for deletion and webhook job visibility. | M3 |
| HS256 JWT keys (`t`, `exp`, `ad`, `w`, `p`, `s`); narrowest-scope rule; member-read allowlist | `NachosKey` scheme with the same claims (§9). Signing key lives in Key Vault. | M1 |
| — | Δ Entra ID scheme with app roles and workspace grants (§9). | M1 |
| Webhooks: register/list/delete/test; `queue.empty`, `test.event`; `X-Honcho-Signature` HMAC-SHA256 | Durable delivery with retries and a dead-letter state. Sends both `X-Nachos-Signature` and `X-Honcho-Signature` (§12). | M6 |
| LLM provider abstraction with fallback chains | `IChatClient` pipeline on `Microsoft.Extensions.AI` (Δ (M4): no Agent Framework), `ModelProfile` options, and a fallback chain (§11.1). | M2 |
| Embeddings with dimension validation at startup | `IEmbeddingGenerator<string, Embedding<float>>`. Startup checks configured dimensions against the `VECTOR(n)` column. | M2 |
| Telemetry: Sentry, Prometheus, CloudEvents, Langfuse | OpenTelemetry to Azure Monitor. Optional Prometheus and OTLP (Langfuse-compatible) exporters. | M1 |
| `/health`, `/metrics`, `/deriver/metrics` | `/health/live`, `/health/ready`, `/health` (compatible alias), `/metrics` (optional), `/internal/queue/metrics`. | M1 |
| Pluggable external vector stores | Out of scope. `IVectorIndex` stays as a seam. | — |
| Redis cache | `HybridCache` (in-proc). Distributed backplane is optional. | M7 |
| MCP server (TypeScript) | Δ Native C# MCP server (`ModelContextProtocol.AspNetCore`) at `/mcp` (§15). | M7 |
| CLI | `nachos` .NET tool: schema, keys, and grants (bootstrap, M1); inspect and mcp (M7) (§16). | M1/M7 |
| Python/TS SDKs | Run unchanged against Nachos as the conformance target. Native `Nachos.Client` for .NET (§16). | M1+ |

---

## 5. Cross-check against the independent Astra mapping

| Topic | Spec (this doc) | Astra | Resolution |
|---|---|---|---|
| Feature inventory | §4 | §3 of report | **Agree.** Both cover all v3 routers, agents, queue task types, scopes, webhooks, MCP, and CLI. Astra added the evidence/structured-chat details, the peer-card category taxonomy, and the workspace-chat prefetch behavior. These are folded into §11. |
| Primary store | SQL Server / Azure SQL | Postgres + pgvector | **User decision: SQL Server.** The pgvector, FTS, and `SKIP LOCKED` equivalents are mapped in §7.4. |
| Queue | SQL table + leases, same-transaction enqueue | Postgres queue + outbox | **Agree** on a DB-backed queue and transactional enqueue. Service Bus is deferred. |
| Agent layer | Agent Framework (as first written) | Microsoft.Extensions.AI + Nachos policy layer | **Compatible, and Astra's shape is the one built.** Agent Framework sits on M.E.AI. Δ (M4) Nachos builds on M.E.AI directly, with a Nachos-owned tool loop, and keeps its own `ModelProfile`/fallback/token-accounting policy (§11.1). |
| MCP | Native C# server | Reuse upstream TS MCP first | **Both.** Native server at M7. The upstream MCP is used as a black-box conformance client from M3 onward. |
| Licensing | Clean-room, MIT | Flagged AGPL as first-order risk | **Resolved** by §3. |
| Failure semantics | Explicit job states | Flagged silent dream and webhook failures | **Adopted** (§10.4, §12). |
| Token budgets | Hard partitions | Flagged that upstream can overflow | **Adopted** as Δ (§11.6). |
| Scope visibility | One `VisibilityPolicy` for all prompt inputs | Flagged a peer-chat card-scoping inconsistency upstream | **Adopted** (§11.8). |
| Retries vs `times_derived` | Count only distinct source batches | Flagged inflation on retries | **Adopted.** Corroboration is keyed by `(conclusion, source message batch)`. |
| v2 compatibility | Non-goal | Explicit separate project | **Agree.** |

---

## 6. Architecture

### 6.1 Overview

```mermaid
flowchart LR
  subgraph Clients
    SDKpy[Honcho Python/TS SDKs]
    SDKnet[Nachos.Client .NET]
    MCPc[MCP clients]
    App[In-process .NET app]
  end
  subgraph ACA[Azure Container Apps]
    API[Nachos.Api<br/>REST /v3 + SSE + /mcp]
    WRK[Nachos.Worker<br/>queue consumers, reconciler, dream scheduler]
  end
  Core[(Nachos.Core<br/>services + agents)]
  SQL[(Azure SQL<br/>relational + VECTOR + FTS + queue)]
  AOAI[Azure OpenAI / Foundry]
  KV[Key Vault]
  AI[App Insights]
  SDKpy & SDKnet --> API
  MCPc --> API
  App --> Core
  API --> Core
  WRK --> Core
  Core --> SQL
  Core --> AOAI
  API -.secrets.-> KV
  API & WRK -.OTel.-> AI
```

The API never blocks on derivation, summarization, or dreaming. It writes rows and enqueues work in one transaction. The **only** synchronous LLM work on the request path is dialectic chat (peer and workspace).

### 6.2 Solution layout

```
Nachos.slnx
global.json, Directory.Build.props, Directory.Packages.props
src/
  Nachos.Abstractions/            # domain records, INachosClient, store/queue/index interfaces, options
  Nachos.Core/                    # services, config resolver, search/RRF, context, agents, prompts
    Agents/ (Deriver, Summarizer, Dialectic, WorkspaceDialectic, Dream/*)
    Prompts/*.md                  # clean-room prompt templates (embedded resources)
  Nachos.Hosting/                 # AddNachos(), AddNachosWorker(); hosted services for in-process mode
  DataLayer/
    Nachos.DataLayer.SqlServer/           # EF Core (query mapping only) + SqlClient (vector/FTS/queue) + DacFx SchemaDeployer
    Nachos.DataLayer.SqlServer.Database/  # Microsoft.Build.Sql .sqlproj (SqlAzureV12, owns all DDL) → embedded dacpac
    Nachos.DataLayer.SqlServer.Database.Sql2025/  # DDL-less .sqlproj globbing the same files (Sql170) → embedded dacpac
    Nachos.DataLayer.InMemory/            # test provider (brute-force cosine, naive lexical)
  Nachos.Api/                     # ASP.NET Core minimal APIs, auth, SSE, MCP endpoint
  Nachos.Worker/                  # Worker Service host
  Nachos.Client/                  # .NET SDK (HTTP implementation of INachosClient)
  Nachos.Cli/                     # `nachos` dotnet tool
  Nachos.AppHost/                 # Aspire
  Nachos.ServiceDefaults/         # OTel, health, resilience
test/
  Nachos.Core.Tests/              # unit (in-memory provider, fake IChatClient)
  Nachos.DataLayer.SqlServer.Tests/ # Testcontainers SQL Server 2025
  Nachos.Api.Tests/               # WebApplicationFactory + golden HTTP fixtures
  conformance/ (python/, typescript/)  # upstream SDKs as black-box clients
  evals/                          # memory-quality evaluation harness
infra/                            # Bicep (azd)
docs/
  assets/                         # logo, README images
  site/                           # Astro + Starlight documentation site (§22.2)
  superpowers/specs/              # design specs (published under Architecture)
eng/DocsGen/                      # generates OpenAPI/CLI/options reference for the docs site
azure.yaml
README.md                         # Ignixa-style README (§22.1)
```

Dependency rule: `Abstractions` ← `Core` ← (`DataLayer.*`, `Hosting`) ← (`Api`, `Worker`). `Core` never references SQL types. `Client` references only `Abstractions`.

### 6.3 Hosting modes

| Mode | Composition | Auth |
|---|---|---|
| **Hosted** | `Nachos.Api` (2+ replicas) and `Nachos.Worker` (1..N replicas, KEDA; scale-to-zero only behind the gate in §18.2) as separate Container Apps that share Azure SQL. | NachosKey JWT + Entra |
| **In-process library** | `services.AddNachos(b => b.UseSqlServer(cs).UseChatClient(...).UseEmbeddingGenerator(...)).AddNachosWorker();` The worker loops run as `IHostedService` in the host app. | None (trusted caller). Workspace scoping still enforced. |
| **Tests** | `AddNachos(b => b.UseInMemory().UseFakeAI())` | — |

`INachosClient` (in `Abstractions`) is the single programmatic surface. `Nachos.Core.NachosService` implements it in-process and `Nachos.Client.NachosHttpClient` implements it over HTTP, so application code is the same in both modes.

---

## 7. Data layer

### 7.1 Abstractions (in `Nachos.Abstractions`)

- `IMemoryStore`: the entry point that exposes the stores. Δ (M2, D1 and D7) As shipped it is **not a unit of work**: each store method opens its own connection and transaction, and methods take the workspace name, not a `WorkspaceRef`. It exposes `Workspaces`, `Peers`, `Sessions`, `Messages`, `Grants`, `Idempotency`, `Conclusions` (`IConclusionStore`), `PeerCards` (`IPeerCardStore`), `WorkQueue` (`IWorkQueue`) and `Embeddings` (`IEmbeddingStore`, the pending-embedding backlog: `ListPendingAsync`, `CountPendingAsync`, `SaveAsync`, `MarkFailedAsync`). Δ (M3) It also exposes `Summaries` (`ISummaryStore`: `GetAsync`, `ListAsync`, and the fenced `SaveAsync` of one lease's summaries), `Search` (`IMessageSearch`) and `Deletion` (`IDeletionStore`: acceptance, `CancelOtherWorkAsync`, `PurgeBatchAsync`, `RemoveAsync`, `ListJobsAsync`; §13.1), and `IEmbeddingStore` also carries message chunks (`PendingEmbedding.Kind`, `ListUnchunkedMessagesAsync`, `AddChunksAsync`). Δ (M3, D2) The append takes one request record: `IMessageStore.AppendAsync(ws, session, MessageAppend, ct)` with `MessageAppend { Messages, Idempotency?, Derive?, Chunks?, Summary? }`; the M1 and M2 overloads forward to it. `Scopes` and `Webhooks` arrive with M6. The interfaces live in `Nachos.Abstractions`, which references only the BCL (architecture test), so vectors cross them as `ReadOnlyMemory<float>`; `Microsoft.Extensions.AI` types appear only in Core and Hosting.
- `IVectorIndex`: Δ (M2, D7) not a separate interface. Conclusion vector reads are `IConclusionStore` members (`QueryAsync` with filters, top-k and max distance; `FindNearestAsync` for dedup). Δ (M3) Message search is `IMessageSearch`: `VectorAsync` (exact cosine, a message ranked by its best embedded chunk) and `LexicalAsync` (Core-sanitized terms), each returning ranked candidates over a `MessageSearchRequest` (scope: workspace, session, or peer perspective within membership windows; plus a message filter) for Core to fuse. Δ (M4, D18) `ListAsync(request, MessageWindow, take, ct)` (take 1–100) reads the same candidates by window, unranked: `MessageWindow.Time` (`From` inclusive, `Before` exclusive; by `CreatedAt`, `Seq`, public id, or all descending when newest first) or `MessageWindow.SeqRange` (one session, `FromSeq`–`ToSeq` inclusive, `Seq` order or descending); no new index: the scope bounds the candidates returned, not the rows read, so a peer-perspective `Time` window reads the workspace's messages inside the window (no `CreatedAt` index; the M4 plan recorded this).
- `ILexicalIndex`: Δ (M3) not a separate interface; full-text retrieval is `IMessageSearch.LexicalAsync`.
- `IWorkQueue`: `TryAcquireAsync`, `TryLeaseAsync` (item-less singleton lease), `RenewAsync`, `CompleteAsync`, `FailAsync`, `ReleaseAsync` (give the unit back without consuming an attempt, claimable again after a retry delay: shutdown and transient provider failures), `GetStatusAsync`, `GetBacklogAsync` (cluster-wide due-unit count and oldest open item, for metrics), `PruneSucceededAsync`. A lease takes at most 200 items. Δ (M2, D1) There is no ambient transaction and no standalone `EnqueueAsync` yet: each store method owns its transaction, and the append enqueues its own work inside `IMessageStore.AppendAsync` (§10.2). Δ (M3, D4) There is still no standalone `EnqueueAsync`: M3's other producer, deletion acceptance, must insert its item in the same transaction as the lifecycle change, so `IDeletionStore.BeginDeleteSessionAsync`/`BeginDeleteWorkspaceAsync` enqueue it themselves.
- `ISchemaManager`: `GetStatusAsync`, `DeployAsync`. SQL only; in-memory is a no-op.

Providers register through `NachosBuilder.UseSqlServer(...)` and `UseInMemory()`.

### 7.2 Schema (SQL Server; `Nachos.DataLayer.SqlServer.Database`)

All tables use a `bigint IDENTITY` surrogate PK. They are workspace-scoped through `WorkspaceId` and have a unique `(WorkspaceId, Name)` or public ID. Child tables carry composite FKs that include `WorkspaceId`, so cross-workspace references are structurally impossible (this keeps Honcho's guarantee). JSON columns are `nvarchar(max)` with a `CHECK` that the value is a JSON object (`ISJSON`). The native `json` type is not used: SQL Server 2025 rounds exponent literals through floating point and limits numbers to 38 digits with 10 decimal places, which would silently change stored metadata (finding from the M1 review). **Numbers are stored exactly as the strict JSON-data helper emits them** (number text, including exponent forms, is preserved byte for byte), and the SQL filter compiler compares them by exact value. Number text is not normalized (agreed on PR #6). For long `in` operands (strings over 16 UTF-16 code units, number order keys over 100 characters) the compiler uses a SHA-256 + kind + length prefilter, and every candidate is confirmed by exact comparison, so membership results equal the in-memory provider's. Inherent SQL limits (owner-accepted, PR #6 comment 6093551697): the SQL provider rejects **storing** metadata with a key longer than 4000 UTF-16 code units (422; `OPENJSON` truncates keys at 4000; the in-memory provider accepts such keys, a known divergence), and a filter that names such a key is accepted and evaluates as if the key were unset; a filter needing more than 2000 distinct parameters is rejected (422), and so is a filter SQL Server refuses as too complex to compile; very large unshareable filters (observed from roughly 5,000-7,000 unshared conditions on a dev host, fewer on slower tiers) can reach the 30 s command timeout first and surface as a timeout (500) rather than a 422; this is an owner-accepted, documented residual (tracked in issue #18). A second timeout residual: `contains`/`icontains` cost grows with text length times operand length on highly repetitive text, so long operands (thousands of code units) over very long or repetitive stored text can reach the 30 s command timeout and surface as a 500; it is not translated; this is also an owner-accepted, documented residual (tracked in #18). Measured on a dev host: 100 rows of 25,000-character content with a ~4,000-character operand took 13-30 s, and 5 MB of repetitive metadata with such an operand timed out. **Identifiers are case-sensitive:** every `Name`, `PublicId`, and key column uses `COLLATE Latin1_General_100_BIN2_UTF8`, so `alice` and `Alice` are different peers, matching Honcho's behavior.

| Table | Key columns / notes |
|---|---|
| `Workspaces` | `Name` unique, `LifecycleState`, `LifecycleVersion`, `DeletionJobId NULL`, `Metadata`, `InternalMetadata`, `Configuration`, `CreatedAt` |
| `Peers` | `(WorkspaceId, Name)` unique, `Metadata`, `InternalMetadata`, `Configuration`, `IsInternal` (scope observers) |
| `Sessions` | `(WorkspaceId, Name)` unique, `LifecycleState` (`Active`/`Inactive`/`Deleting`; wire `is_active` derived), `LifecycleVersion`, `DeletionJobId NULL`, `NextMessageSeq`, `Metadata`, `InternalMetadata`, `Configuration`, `MembershipFenceSeq NULL` (the membership fence `F`, §9.4 entry 19) |
| `SessionPeers` | `(WorkspaceId, SessionId, PeerId)`, `Configuration`, `JoinedAt`, `LeftAt` (timestamp values do not set `Seq` boundaries, but `LeftAt IS NULL` gates open windows), `LegacyJoinedAt NULL`, `LegacyLeftAt NULL` (frozen at the fence; decide messages below `F`) |
| `SessionPeerWindows` | `(WorkspaceId, SessionId, PeerId, FromSeq)` key, `ToSeq NULL` (open while the peer is a member): one row per membership window, `[FromSeq, ToSeq)` (§9.4 entry 18). `CK_SessionPeerWindows_FromSeq` requires `FromSeq >= 1`; `CK_SessionPeerWindows_Range` requires `ToSeq IS NULL OR ToSeq > FromSeq`, so a window is never empty; unique index `UX_SessionPeerWindows_Open` on `(WorkspaceId, SessionId, PeerId, ToSeq)` admits at most one open window per member (`NULL` counts as a value) and no two windows closing at the same `Seq`. FK to `SessionPeers`; purged before it on session and workspace deletion |
| `Messages` | `PublicId` unique, `SessionId`, `PeerId`, `Seq` (unique per session), `Content nvarchar(max)`, `TokenCount`, `Metadata`, `InternalMetadata`, `CreatedAt`; `(WorkspaceId, SessionId, Id)` unique (a unique index, so adding it classifies auto-safe), the target of the M3 composite FKs. Δ (M3, D1) The full-text index on `Content` is not in the dacpac; see §7.3 |
| `MessageEmbeddings` | Δ (M3) `WorkspaceId`, `MessageId`, `SessionId` (denormalized, so session- and window-filtered vector search needs no join; the FK to `Messages` carries it, so it always equals the message's own session), `ChunkIndex smallint`, `Content`, `Embedding VECTOR(1536) NULL`, `SyncState` (`tinyint`: 0 pending, 1 synced, 2 failed, CHECK-constrained), `Attempts`, `CreatedAt`. `(MessageId, ChunkIndex)` unique; indexed by `(WorkspaceId, SessionId)` and by `SyncState`. Composite FK to `Messages` |
| `Collections` | `(WorkspaceId, ObserverPeerId, ObservedPeerId)` unique, `NewExplicitCount`, `LastActivityAt NULL`, `LastDreamAt NULL` (the dream counters are the M5 seam), `CreatedAt`. Δ (M5, D1, D20) One additive nonclustered index, `IX_Collections_DreamDue (Id)` including the workspace, observer, observed, count and both timestamp columns, serves the scheduler's candidate scan, which pages by `Id`. It is **not filtered**: the plan's `NewExplicitCount > 0` filter is not possible because the database project declares `ANSI_NULLS OFF`, and SQL Server refuses a filtered index on a table created that way; the count bound stays a residual predicate. Creating an index is auto-safe. `LastDreamAt` is now written by dreams (a completed `omni` only). A null `LastActivityAt` or `LastDreamAt` is insert-only: only creating a collection leaves it null, and no update writes null over a set value |
| `Conclusions` | `WorkspaceId`, `PublicId`, `CollectionId`, `SessionId NULL`, `Level` (`tinyint`), `Content`, `ContentHash binary(32)` (SHA-256 of the UTF-16 content, filled by the provider; exact dedup matches hash then confirms content with `COLLATE Latin1_General_100_BIN2_UTF8`; indexed with `(CollectionId, Level)`), `Embedding VECTOR(1536) NULL`, `EmbeddingState` (`Pending`/`Synced`/`Failed`), `TimesDerived`, `PatternType NULL`, `Confidence NULL`, `InternalMetadata`, `CreatedAt`, `DeletedAt NULL`. Indexed by collection and by workspace (by `DeletedAt, CreatedAt` and by session). Δ Six nullable columns, with no FK and no CHECK so that adding them is auto-safe: `DreamCreatedRunId` and `DreamDeletedRunId` (the `DreamRuns` row that inserted or tombstoned it, each indexed), `DreamReplacedById`, `DreamDeleteCause` (`tinyint`: 0 outdated, 1 superseded, 2 unsupported by the cascade), `RestorableUntil` (a tombstone a dream left restorable, until then; indexed with `DeletedAt`) and `PinnedAt`, which nothing writes yet. Only deletions a dream caused are marked |
| `DreamRuns` | Δ One row per dream work item that changed something: `PublicId` unique, `CollectionId`, `WorkItemId` unique (no FK: queue rows are transient), `Type`, `Trigger`, `StartedAt` (when the dream began), `CompletedAt NULL` and `Outcome NULL` (0 succeeded, 1 partially succeeded; set by the completing commit only), `CardBefore NULL` and `CardAfter NULL` (`ISJSON` objects: entries and entry sources), `CardAfterUpdatedAt NULL` (null: the card was not changed), `UndoneAt NULL` (not written yet). Composite FK to `Collections`; indexed by `(WorkspaceId, CollectionId, StartedAt)` and, for pruning, `(CompletedAt, StartedAt)` |
| `ConclusionSources` | `(DerivedId, Position)`, `SourceId` (no FK, so orphan sources are retained deliberately) |
| `ConclusionCorroborations` | Δ **Not built in M2.** One fenced derivation commit applies a batch's writes and completes its work items together, so there is nothing to replay and `TimesDerived` cannot be inflated by a retry. |
| `PeerCards` | `(WorkspaceId, ObserverPeerId, ObservedPeerId)` unique, `Entries` (`nvarchar(max)` with an `ISJSON` array check), `UpdatedAt`, `UpdatedBy` (`api`/`dream`) |
| `SessionSummaries` | Δ (M3) `WorkspaceId`, `SessionId`, `Kind` (`tinyint`: 1 short, 2 long, CHECK-constrained), `Content`, `CoversThroughMessageId`, `CoversThroughSeq`, `TokenCount`, `CreatedAt`. `(SessionId, Kind)` unique: one current summary per kind, replaced in place. Composite FKs to `Sessions` and to `Messages` (the coverage point, which must be in the summary's own session). `CoversThroughSeq` is a derived hint the summarizer writes from the same message row; the schema does not enforce it |
| `Scopes` | `(WorkspaceId, Name)` unique, `ObserverPeerId` |
| `ScopeSessions` | `(ScopeId, SessionId)`, `BackfillState`, `AddedAt` |
| `WorkItems` | `Id`, `WorkspaceId NULL`, `TaskType` (`tinyint`, values 1 to 8 reserved for all milestones, CHECK-constrained; Δ (M5, D3, D5) dream items use value 3 and `WorkUnitKey` `dream:{type}:{workspace}:{observer}:{observed}`, §10.1), `WorkUnitKey nvarchar(450)`, `Payload` (`nvarchar(max)` with an `ISJSON` object check), `Status` (`tinyint`: 0 pending, 1 failed, 2 succeeded, 3 dead-lettered, CHECK-constrained), `Attempts`, `AvailableAt`, `TokenCount`, `MessageId NULL`, `SessionId NULL`, `Error`, `CreatedAt`, `CompletedAt` |
| `WorkUnitLeases` | `WorkUnitKey nvarchar(450)` PK (450 code units is the 900-byte clustered key limit), `Owner`, `ExpiresAt`, `FencingToken` |
| `WebhookEndpoints` | `PublicId`, `WorkspaceId`, `Url`, `CreatedAt` |
| `WebhookDeliveries` | `EndpointId`, `EventId`, `Payload`, `Status`, `Attempts`, `NextAttemptAt`, `LastStatusCode`, `LastError` |
| `PrincipalGrants` | Entra `ObjectId`, `WorkspaceId NULL`, `Role` (§9.2) |
| `IdempotencyRecords` | `(WorkspaceId, Key)` unique, `RequestHash`, `ResponseStatus`, `ResponseBody`, `ExpiresAt` (§9.1) |
| `SchemaVersion` | Single row stamped by post-deploy script (Ignixa pattern) |

The embedding dimension is fixed in DDL at **1536** (`text-embedding-3-small`); another model must use the `dimensions` request parameter, and startup fails on a mismatch. JSON columns, including `PeerCards.Entries` and `WorkItems.Payload`, are `nvarchar(max)` with an `ISJSON` check, like every M1 table. `Conclusions` has no filtered pending-embedding index: the project declares `ANSI_NULLS OFF`, and SQL Server refuses to create a filtered index on a table created that way, so it carries a plain index on `EmbeddingState`. `MessageEmbeddings` does the same with `SyncState`.

Δ (M2, D2) Queue claim, sequence allocation, and status aggregation are inline parameterized SQL in the provider (`SqlWorkQueue`, `SqlMessageStore`), not stored procedures; the claim follows the normative rules of §10.3. Everything else is EF Core or parameterized SqlClient. `GetDueWorkCount` is added only when the KEDA scaler (R7) is verified.

### 7.3 Schema lifecycle (Ignixa pattern)

- `Nachos.DataLayer.SqlServer.Database.sqlproj` uses `Microsoft.Build.Sql` with `DSP = SqlAzureV12DatabaseSchemaProvider`. It is the **single source of truth for DDL**. EF Core is used for **query mapping only** and never for migrations.
- **Dual-target build (no platform override anywhere).** A second project, `Nachos.DataLayer.SqlServer.Database.Sql2025.sqlproj`, contains **no DDL of its own**. It globs the same `*.sql` files from the primary project and sets `DSP = Sql170DatabaseSchemaProvider` (SQL Server 2025).
  - Both builds validate the same DDL against their platform. Schema may use only features available on **both** (for example `VECTOR`, native `json`). Δ (M3, D1) Full-text DDL is not one of them: a dacpac carrying `CREATE FULLTEXT INDEX` fails to deploy on a server without Full-Text Search, which would break the `LIKE` fallback (R2). The full-text catalog and index on `Messages.Content` are created at runtime by a readiness-gated maintenance step that runs only when `IsFullTextInstalled = 1`, like the ANN index (§7.4). Until it is populated, lexical search uses `LIKE`. The dacpac deploys on every supported server.
  - M1 verifies that the pinned `Microsoft.Build.Sql`/DacFx versions support `Sql170`. If they do not, the fallback is to target the highest box provider that supports `VECTOR`/`json` and record the deviation.
- Both `.dacpac` files are **embedded** in `Nachos.DataLayer.SqlServer`. `SchemaDeployer` selects one from `SERVERPROPERTY('EngineEdition')`:
  - `5` (Azure SQL Database) uses the Azure dacpac.
  - Box editions with `ProductMajorVersion >= 17` use the Sql2025 dacpac.
  - Anything else, including Managed Instance for now, is refused with a clear error.
- `SchemaDeployer` uses `Microsoft.SqlServer.DacFx`:
  - `Nachos:SqlServer:AutomaticSchemaDeploymentEnabled`, default `false`.
  - **Empty DB:** deploy the dacpac and stamp `SchemaVersion`.
  - **Behind current version:** generate a DeployReport and classify it as `AutoSafe`, `Unsafe`, or `Unclassifiable`. Apply only `AutoSafe` changes, and only with `BlockOnPossibleDataLoss = true`. Everything else fails closed with a message pointing to `nachos schema upgrade`.
  - The check runs on first data access, not at startup.
- **CI:** build **both** dacpacs and publish both as artifacts. CI publishes a `sqlpackage /Action:DeployReport` for the **Sql2025** dacpac against an empty SQL Server 2025 service container. An Azure dacpac DeployReport needs a real Azure SQL target, which is an owner-gated action (§18.3), and `AllowIncompatiblePlatform` is banned. So the Azure report is produced by `nachos schema report` during owner-approved runs. CI never runs `Publish` unattended.
- **azd:** a `postprovision` hook runs `nachos schema upgrade` with no flags (`AutoSafeOnly`). It applies the change only if it is auto-safe. Otherwise the CLI refuses (exit 2) and prints the reasons and the advice, and the hook stops. The operator then runs `nachos schema report` (report XML on stdout, or `--out <file>`) to review the change before re-running with `--approve-reviewed` (and `--allow-data-loss` if needed).
- Test containers (SQL Server 2025) deploy the **Sql2025 dacpac** through the same `SchemaDeployer` code path that self-hosted production uses. `AllowIncompatiblePlatform` is never set, in tests or production.
- **Pre-release databases (M1, schema version 1).** The version stays 1 until the first release, so a database deployed by an earlier M1 build reads as current, and the schema gate does not look for changes. The M1 partner review added two to the version-1 schema: `GRANT EXECUTE` on `dbo.JsonNumberOrderKey` and `dbo.JsonNumberOrderKeyLong` to `public` (numeric metadata filters need it when the app identity has only `db_datareader`, `db_datawriter` and `db_ddladmin`), and a binary, case-exact collation on `PrincipalGrants.Role`. The collation change drops and re-creates `UQ_PrincipalGrants_Object_Workspace_Role` and alters the column, which is not auto-safe, so `nachos schema upgrade` without flags refuses it. Such a database needs `nachos schema upgrade --approve-reviewed` once (after reviewing `nachos schema report`); it loses no data. New databases get both on their first deploy. **Any** existing pre-release database, wherever it was deployed, must take this reviewed path: review `nachos schema report`, then run `nachos schema upgrade --approve-reviewed` once. That no such databases exist outside ephemeral test containers is an unverified assumption, not something the transition tests establish.

### 7.4 Postgres-feature equivalents

| Honcho on Postgres | Nachos on SQL Server |
|---|---|
| pgvector HNSW, cosine | `VECTOR(n)` (GA). **Baseline on both platforms: exact search.** `SELECT TOP (@k) … ORDER BY VECTOR_DISTANCE('cosine', Embedding, @q)` runs over a candidate set pre-filtered by collection, session, or time. **Dedup and any distance-threshold logic are always exact.**<br>**ANN is an optional, separately validated optimization (M7), off by default.** The vector index and `VECTOR_SEARCH` are GA on Azure SQL Database and preview on SQL Server 2025 (`PREVIEW_FEATURES`). Current documented constraints:<br>• the indexed table needs an **`int` clustered primary key**;<br>• it needs **≥ 100 non-NULL vectors** before the index can be created;<br>• vector indexes **can't be deployed via dacpac**.<br>The ANN design therefore uses dedicated `int`-keyed side tables (for example `ConclusionVectorIndex(Id int IDENTITY PK CLUSTERED, ConclusionId bigint, Embedding VECTOR(n))`). **The side tables are ordinary `.sqlproj`-owned DDL (§7.3)**, deployed by the dacpac like every other table and kept in sync by the application. **Only the `CREATE VECTOR INDEX` statement** is issued at runtime by a readiness-gated maintenance task, because dacpac can't deploy vector indexes. That task checks platform/feature support and the row threshold, then runs `CREATE VECTOR INDEX … WITH (METRIC = 'cosine')` and verifies `sys.vector_indexes` version ≥ 3. Until the index exists, queries fall back to exact search.<br>Normative ANN query shape (latest syntax): `SELECT TOP (@k) WITH APPROXIMATE t.ConclusionId, r.distance FROM VECTOR_SEARCH(TABLE = dbo.ConclusionVectorIndex AS t, COLUMN = Embedding, SIMILAR_TO = @q, METRIC = 'cosine') AS r WHERE … ORDER BY r.distance` (ascending `distance` is the only valid ordering key; `TOP_N` is not used). ANN is enabled only after recall@k against exact search meets the M7 threshold on fixtures. |
| `to_tsvector('english')` + GIN | SQL full-text index + `CONTAINSTABLE`. If `SERVERPROPERTY('IsFullTextInstalled') = 0`, `ILexicalIndex` falls back to `LIKE` with tokenized `AND`. |
| `FOR UPDATE SKIP LOCKED` / `ON CONFLICT DO NOTHING` | Under `READ COMMITTED` with RCSI ON (Azure SQL default): `WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)`. **No `ROWLOCK`**: it is in the same mutually exclusive hint group as `READCOMMITTEDLOCK`, and `READPAST` under RCSI requires `READCOMMITTEDLOCK`. Lease insert is guarded by a unique PK (catch 2627/2601). See §10.3. |
| Advisory lock for message seq | Atomic `UPDATE Sessions SET NextMessageSeq += @n OUTPUT inserted…` |
| JSONB metadata filters | `nvarchar(max)` JSON + `JSON_VALUE`/`OPENJSON` predicates generated by the filter compiler (§9.3); numbers compare exactly via a variable-length exact order key (`dbo.JsonNumberOrderKey`, mirrored in C#) |
| nanoid text PKs | Surrogate `bigint` PKs. Nanoid `PublicId`/`Name` are used on the wire. |

Embedding dimensions: default 1536 (`text-embedding-3-small`). `VECTOR` float32 supports up to 1998 dimensions. Larger models must use the `dimensions` request parameter, or float16 where it is GA.

### 7.5 In-memory provider

`ConcurrentDictionary`-backed repositories, brute-force cosine, naive lexical matching, and an in-process queue that keeps the same lease and work-unit semantics. Δ (M2, D8) The queue is a lock-guarded in-memory table with the SQL provider's lease and fencing semantics, not a `Channel`: consumers poll the same `IWorkQueue` contract, so a channel would add nothing. It is used by unit tests and quick-start samples. Durability is not guaranteed.

---

## 8. Configuration

- **Deployment defaults** are `IOptions<NachosOptions>`, bound from `appsettings`, environment variables, and Azure App Configuration (optional). Sections: `Database`, `Llm` (model profiles), `Embeddings`, `Deriver`, `Summary`, `Dialectic` (custom instructions, levels and the model-input bounds below), `Dream`, `Webhooks`, `Auth`, `Limits`, `Telemetry`.
- **Resource configuration** follows the Honcho v3 shape so SDKs work: `reasoning`, `peer_card`, `summary`, `dream`, `dialectic`, `custom_instructions`. It can be set on Workspace and Session. Message-level config supports `reasoning` only. Peer and session-peer configs carry `observe_me` and `observe_others`.
  - Δ (M5, D6) **The `Dream` section** (`DreamOptions`, validated at start-up) holds `MinNewExplicit` (50), `IdleMinutes` (60), `MinIntervalHours` (8), `ScanIntervalSeconds` (60), `CandidateBatchSize` (200), `MaxToolRounds` (12), Δ (M5) `MaxToolCallsPerRound` (16, at most 64), `MaxInputTokens` (32,000), `MaxDeletionsPerSpecialist` (25) and Δ (M5) `MaxTargetsPerReplacement` (3, the most conclusions one replacement may supersede, and the most card entries one conclusion may justify removing, in one run), plus Δ (M5) `MaxCardRemovalsPerRun` (10, the most card entries one run may remove or change). Every value must be positive; `CandidateBatchSize` is at most 1,000, `MaxToolRounds` at most 50, and `ScanIntervalSeconds` and `MinIntervalHours` are bounded so the timer and the interval arithmetic cannot overflow. The per-resource `dream` configuration has no thresholds. Dreaming is controlled by the workspace's `dream.enabled` together with `reasoning.enabled` (§10.5); a session's `dream` configuration and `dream.custom_instructions` at any level are accepted and stored but not used by dreams. Whether a dream may write the peer card is a separate switch, the workspace's `peer_card.create` (§11.2, §11.10). The delay before a deletion-triggered card refresh runs is the fixed constant `DreamDefaults.DeletionRefreshDelay` (5 minutes), not an option, because direct conclusion deletion has no options access.
- `IConfigurationResolver.Resolve(workspace, session?, message?)` returns `ResolvedConfiguration`, applying precedence message > session > workspace > global. Custom-instruction text is capped (`Deriver.MaxCustomInstructionsTokens`, default 2000). Δ (M3 review) Character limits are checked before any counting, because counting long awkward text is slow: at most 8 characters per configured token for one text (16,000 by default), and at most 100,000 characters over the distinct texts of one request, each of which is counted once. These are Nachos limits; Honcho documents only the token limit.
  - **Validation happens at admission, not on read (Δ, recorded on PR #6).**
    - **Wire schema constraints** are checked when a create or update request is admitted, and fail as array-shaped `HTTPValidationError` with the full `loc` (for example `["body","configuration","summary","messages_per_short_summary"]`). This covers `summary` minimums and the other manifest-declared ranges.
    - **Deployment-tunable budgets** are also admission-only: `Deriver.MaxCustomInstructionsTokens` and other token budgets, which fail as a domain `NachosValidationException`.
    - **Lowering a budget later** never invalidates stored resources. Reads and `Resolve` return the stored values unchanged; nothing is clamped, rejected, or relabelled as a request error. Prompt-time hard budgets (§11.6) are a separate guard at the point of use.
    - **Corrupt stored configuration** that violates a structural invariant the admission path guarantees (shape, types, strict JSON data) makes `Resolve` throw a non-request configuration error. That is a logged server error (`500`), never a `422` with a `body.*` location.

Key defaults (parity values):

| Setting | Default |
|---|---|
| Summary short / long cadence | 20 / 60 messages |
| Summary short / long max tokens | 1000 / 4000 |
| Deriver eligibility / batch target / max age | 512 tokens / 1024 tokens / 30 min |
| Deriver max input tokens | 25,000 |
| Dedup semantic threshold | cosine distance 0.05 |
| Dream triggers | 50 new explicit conclusions, 60 min idle, ≥ 8 h since last dream (Δ (M5, D6) `Dream:MinNewExplicit`, `Dream:IdleMinutes`, `Dream:MinIntervalHours`) |
| Peer card max entries | 40 |
| Message content max / batch | 25,000 chars / 100 |
| Upload max | 5 MiB |
| Pagination | page ≥ 1, size 1–100 (default 50) |
| Search `limit` | 1–100 (default 10) |
| Chat query length | 1–10,000 chars |
| Δ (M4) Dialectic model input per model call | 32,000 tokens (`Dialectic:MaxInputTokens`) |
| Δ (M4) Dialectic session history | 4,000 tokens (`Dialectic:SessionHistoryTokens`) |
| Δ (M4) Dialectic tool calls run per model reply | 16 (`Dialectic:MaxToolCallsPerRound`, 1–128) |
| Δ (M4) Dialectic tool rounds, `minimal` / `low` / `medium` / `high` / `max` | 1 / 5 / 2 / 4 / 10 |
| Search query length | ≤ 10,000 chars |
| `PUT` card entries / per entry / total | 100 / 2,000 chars / 40,000 chars |
| Lease timeout | 5 min |

Δ (M4) **`Nachos:Dialectic`** as built (it binds with `NachosOptions`, so in-process hosts get it too; every violation below fails startup and is named):

- **`CustomInstructions`**: deployment-wide dialectic instructions, with the path and precedence unchanged. `NachosOptions.Dialectic` is a `DialecticSettings`, mapped back to the wire `DialecticConfiguration` when the deployment default is resolved.
- **`SessionHistoryTokens`** (default 4,000; 1–100,000): the most tokens of session history a chat that names a session will add to the model's input (§11.7). The session history spends it within the request's input budget (D22): only what the card and prefetch leave of `MaxInputTokens`. A chat that names no session spends none.
- **`MaxInputTokens`** (default 32,000; 10,000–1,000,000): the most the input of any one model call of a chat request may reach. It is a per-call bound, not a cap on the sum of the repeated transcript sends of a request. It bounds Nachos's own measure, the registered `ITokenCounter` over the canonical rendering of every message and tool declaration that call sends, not the provider's tokenization or the framing a provider adds (§11.7).
  - **Startup floor.** At startup `MaxInputTokens` must reach the **floor**: the largest complete fixed request over the five levels and both session shapes (no session, or the envelope `{"id": "", "messages": []}`), plus `2 × Deriver:MaxCustomInstructionsTokens` and a 1,000-token reserve for the rendered query, the peer names and the session ID. A fixed request is the system prompt, the user document with an empty query, empty peer names and no entry, that level's `reasoning_level` name, that level's configured tools among those registered, and the synthesis instruction with no schema; no custom instruction is counted. The two instruction allowances are the general and the dialectic custom instructions, each of which resolves to one value that admission has capped at `Deriver:MaxCustomInstructionsTokens`. Levels with the same tool set can still differ (the level name is part of the document), so the maximum is taken over levels, never chosen by tool set.
  - The floor is computed without a `response_format` schema, so it guarantees the fixed part only for a schema-free request. A schema is the caller's: one that does not fit fails with a located `422` even when both instructions and the request's text are within their allowances (§11.7).
  - The floor is computed in `long`: any positive instruction limit is valid, so twice it can pass `int.MaxValue`, and the check must still report it. `DialecticInputFloorCheck` is a hosted service, not an options validator, so it runs after options validation and resolving the tools cannot re-enter it. Below the floor it throws an `OptionsValidationException` naming `Nachos:Dialectic:MaxInputTokens`, `Nachos:Deriver:MaxCustomInstructionsTokens` and the floor, which stops startup.
  - The minimum of 10,000 is meant to leave room for the default instruction limit with every tool registered: with all seven, the floor at that limit is within it (`MessageToolTests.StartupFloor_AllSeven_WithinMinimumBudget`).
- **`Levels:{Minimal,Low,Medium,High,Max}`**: each has
  - `Profile` (default null): the `Llm:Profiles` name the level's calls use; null uses the profile of the `dialectic` agent (`Llm:Agents:dialectic`, else `default`; §11.1). A profile that is not configured fails the first request that resolves it, not startup.
  - `MaxToolIterations` (1, 5, 2, 4, 10; at least 1): tool rounds before the answer is written (§11.7).
  - `MaxOutputTokens` (default null; otherwise at least 1): the most tokens each model call of the level may write; null keeps the profile's.
  - `Tools` (default null): the tools the level asks for, by name. Null asks for all seven, except `minimal`, which asks for `search_conclusions` and `search_messages`; otherwise it is a list of distinct names from the seven, and at `minimal` only those two. All seven names are valid configuration, and hosting registers all seven, but a request offers only the asked-for tools that are available to it (§11.7). An empty list asks for none. It defaults to null because the configuration binder appends to a non-null default array instead of replacing it.
  - `Levels` is a class with five named properties, not a dictionary, because the options reference generator renders neither a dictionary nor an undocumented type; every new type and property carries an XML summary, so the generated reference documents each key.

---

## 9. API

### 9.1 Conventions

- ASP.NET Core **minimal APIs** in route groups under `/v3`. JSON uses `System.Text.Json` with `JsonNamingPolicy.SnakeCaseLower` and source-generated contexts. **Wire DTOs are separate from domain and EF types.**
- **Get-or-create** with `POST` (body `id`), **list** with `POST …/list` (filter body), update with `PUT`, and `DELETE` (some with bodies). These match Honcho.
- Pagination envelope: `{ items, total, page, size, pages }`, with `reverse` on list bodies.
- Errors use `{"detail": "..."}` with Honcho-equivalent status codes. ASP.NET validation errors are mapped to the same shape. Responses also include RFC 9457 `type`/`title`/`status` (additive Δ).
- **SSE**: `data: {"delta":{"content":"…"},"done":false}\n\n` …, then a terminal `data: {"done":true, "evidence":{…}?}\n\n`. Written directly to the response. `HttpContext.RequestAborted` is passed through to the model call.
  - Δ (M4, D6) **First-frame rule.** `POST P/chat` with `stream: true` awaits the first frame before it writes anything, so every failure until then (request validation, auth, `scope`, schema subset, a structured answer invalid after its retry, a missing workspace or session, no chat model, the model-input budget) is a normal JSON error with its usual status, and no `text/event-stream` header or SSE byte precedes it. Only then are `Content-Type: text/event-stream` and `Cache-Control: no-cache` set and response buffering disabled. Each frame is written as `data: <compact json>\n\n` and flushed; a frame never omits `done`, and `delta` and `evidence` are omitted when absent.
  - **Truncation.** No error frame is defined (Honcho documents none) and Nachos invents none. A failure after the first frame is logged and the connection aborted (`HttpContext.Abort()`), so the client sees a stream with no terminal `done` frame. Δ (M5; no D-row: a Task 13 clarification of the existing behaviour, not a change) Nothing guarantees that a partial frame reaches the client first, and a reader must treat a missing `done` frame as a truncated answer whatever it did or did not receive. This is the documented behaviour, not a defect. `NachosHttpClient` reports such a stream as `IOException` ("The chat stream ended before its terminal frame."). A client disconnect cancels the model call through `RequestAborted`.
  - **Parsing.** `NachosHttpClient` accepts `\n` and `\r\n` line ends and frames split at any byte, joins multiple `data:` lines with `\n`, ignores comment lines (`:`) and other fields, and stops after the `done` frame.
  - **Evidence rides on the terminal frame**, so a reader that keeps only the text of the deltas (an SDK's string iterator) cannot see it. String-only streaming is therefore not sufficient for `include_evidence`; a streaming client must read the frames (§16).
- **Rate limiting** (Δ, opt-in): ASP.NET Core rate limiter partitioned by workspace, returning `429` with `Retry-After`.
- **Idempotency** (Δ extension): non-idempotent mutations (`POST M`, `M/upload`, `S/clone`) accept an optional `Idempotency-Key` header.
  - **`POST C` does not support it in M2** (coordinator ruling). The route does not advertise the header in OpenAPI, the server ignores one if sent (a repeat stores a second batch, exactly as without it), and `NachosHttpClient` never sends one and never retries the call. Support may be added later with its own `IdempotencyRecords` path.
  - Storage: `(WorkspaceId, Key)` is stored in `IdempotencyRecords` **in the same transaction** as the mutation, with a request hash, response status, response body, and 24 h expiry.
  - `RequestHash` = SHA-256 over:
    - the HTTP method;
    - the **canonical target**: the route template plus resolved route values, for example `POST /v3/workspaces/{w}/sessions/{s}/messages` with `w` and `s`. Δ (M3) For `POST M` the target also includes the session's `uid` (its incarnation), so a key replayed after `DELETE S` and a recreate of the same name is a different request (`422`), never a replay of the deleted session's message ids. The store re-checks the incarnation inside the append's transaction and answers `404` if the session was replaced after the hash was computed;
    - the canonicalized payload: sorted-key compact JSON, or for multipart, each part's name, filename, content type, and content hash.
    The same body sent to a different session or endpoint therefore never matches.
  - **Every replay is fully authenticated and authorized for the current caller and target before the stored record is read.** A caller who can't perform the operation gets the normal `401` (§9.2), never the stored response.
  - **Request identity:**
    - Over HTTP, the payload hashed is the **original request body**, canonicalized as sorted-key compact JSON with every field kept: unknown fields, explicit `null` versus omitted, and `configuration`.
    - In-process callers (the typed `INachosClient`) hash the documented JSON projection of their typed request. Both paths go through one Core operation.
    - Both route aliases share one canonical target.
  - **Replay returns the exact status and body captured inside the original mutation's transaction**, never a later re-read or re-serialization. A racing duplicate re-reads the winner's record. If that record expired before the re-read, the request is a fresh atomic attempt.
  - A replay with the same key and same request hash returns the stored response and performs no second mutation. The same key with a different hash returns `422`.
  - The problem `type` for a reused key is `urn:nachos:problem:idempotency-key-reused`, defined as `ProblemTypes.IdempotencyKeyReused`; both server and client reference that constant. It shares status `422` with validation errors, so clients use `type` to tell them apart.
  - Requests without the header behave exactly like Honcho. Upstream SDKs do not send the header, so their retries of these calls can still duplicate a batch. This is documented as a client-side risk.
- OpenAPI is generated with `Microsoft.AspNetCore.OpenApi`. Contract tests check every route and DTO against the pinned wire manifest `test/contracts/honcho-v3-wire.json` (R4). Each route is either implemented or returns `501`, and each DTO's fields equal the manifest's fields, except for an allowlist of known deviations.

### 9.2 Authentication and authorization

**Scheme `NachosKey`** (Honcho-compatible):

- HS256 JWT. Claims: `t` (timestamp), `exp?`, `ad?` (admin), `w?`, `p?`, `s?`. Signing secret is stored in Key Vault and read through managed identity. Key rotation is supported through a `kid` header (additive) and a list of active secrets.
- `POST /v3/keys` (admin only) mints scoped keys, following Honcho's public Create Key docs. At least one of `workspace_id`/`peer_id`/`session_id` is required (an absent scope never mints admin), and a peer or session scope requires `workspace_id`. Each violation returns 422. When signing keys aren't configured, it returns 422 and never invents a secret. `nachos keys create` does the same offline, and also bootstraps the first admin key (`--admin`).
- **Narrowest-scope rule:** a key with `w` + `p` is peer-scoped. It never gains workspace-wide access because `w` matches.
- **Member-read:** a peer-scoped key may *read* specific session routes when its peer is an active member. The allowlist is an explicit route list, enforced by a test that fails when a mutating route is added to it. Sub-resource reads (for example `peers/{peer_id}/config`) also require `p == peer_id`. Δ (Nachos's own rule) A peer that joins a session, by being added or by sending a message, gives its key the whole session, messages and summaries from before it joined or while it was away included, and the session routes are closed to the key when the peer leaves; to keep earlier messages from a new participant, start a new session.

**Scheme `Entra`** (Δ):

- `Microsoft.Identity.Web` JWT bearer with app roles:
  - `Nachos.Admin` maps to `ad`.
  - `Nachos.Workspace` grants workspace access via `PrincipalGrants` rows (`ObjectId` → workspace(s)). These rows are managed by `nachos grants` and `POST /v3/admin/grants` (admin, Nachos extension).
- Entra identities never map to peer or session scope implicitly.

**M2 memory routes (owner Q7: mirror Honcho's scoped-key behaviour).** Evidence is Honcho's public docs only (clean-room, §3); no black-box run against Honcho was possible, and the pinned SDKs cannot exercise a peer-scoped key on these routes because their handles first get-or-create the workspace (a workspace write).

| Route | Access | Evidence |
|---|---|---|
| `GET` / `PUT P/card`, `GET P/context`, `POST P/representation` | peer: `p == peer_id`; workspace and admin keys pass | Documented. [Platform reference](https://honcho.dev/docs/v3/documentation/reference/platform): "Scoped keys are authorized by their narrowest claim and never widen to the whole workspace"; "A peer-scoped key acts on its own peer … It cannot … act on other peers"; "A session-scoped key is confined to its own session and cannot reach peer routes." |
| `POST C`, `C/list`, `C/query`, `GET` / `DELETE C/{conclusion_id}` | workspace | **Fallback** (docs silent on conclusions). |
| `GET W/queue/status` | workspace | **Fallback** (docs silent on queue status). |

A peer-scoped key reaches its own peer's view of any `target` (`P/card?target=…`, `P/context?target=…`, `P/representation` `target`): the route's `peer_id` is the observer, and the docs scope the key by the peer it acts as. `P/representation` `session_id` only narrows that observer view to one session's explicit conclusions, so no session-membership check is applied for a peer key. Member-read (above) is unchanged and covers no M2 route.

**M3 routes.** Same evidence rule: Honcho's public docs only.

| Route | Access | Evidence |
|---|---|---|
| `GET S/context`, `GET S/summaries`, `POST S/search` | session: `s == session_id`; member-read for a peer-scoped key whose peer is an active member; workspace and admin keys pass | Documented. [Platform reference](https://honcho.dev/docs/v3/documentation/reference/platform): "A peer-scoped key acts on its own peer, plus read-only access to the sessions its peer is an active member of (context, summaries, peers, its own per-session config, search, and message reads)." |
| `GET S/context` query, under a scoped key | peer key: every session in `sessions` must be one its peer is an active member of, and `peer_perspective ?? peer_target` must be its peer; session key: `sessions` may name only its own session, and `peer_target` or `peer_perspective` is allowed only when the request is narrowed to that session (`limit_to_session=true`, or `sessions` naming exactly it), which leaves no card and only that session's explicit conclusions; neither may pass `scope`. Otherwise `401`. `sessions` names at most 100 sessions (else a `422` at `["query","sessions"]`, checked before any membership query). Authorization reads the query with the route's own binder. | Documented. [OpenAPI](https://honcho.dev/docs/v3/openapi.json) `sessions`: "A peer-scoped key must be an active member of every session named"; `scope`: "Requires a workspace- or admin-level key". Platform reference: a peer key "cannot … act on other peers"; "A session-scoped key is confined to its own session"; on chat, "Naming any other session returns 401". The status is `401` by that statement and by Nachos's single auth status (below). |
| `POST P/search` | peer: `p == peer_id` | Documented: "A peer-scoped key acts on its own peer"; "A session-scoped key … cannot reach peer routes." |
| `POST W/search`, `GET W/jobs`, `DELETE W`, `DELETE S` | workspace | **Fallback** (docs silent). A session-scoped key cannot delete its own session. |

Until M6 the `S/context` query rules are the only gate for scoped keys there: the service reads with an unrestricted visibility policy. The member-read allowlist holds only `GET` routes and `POST` routes named `list` or `search`, enforced by `ScopeMatrixTests.MemberReadAllowlist_HoldsOnlyReadsOfSessionRoutes`.

**M4 routes.** Same evidence rule: Honcho's public docs only.

| Route | Access | Evidence |
|---|---|---|
| `POST P/chat` | peer: `p == peer_id`; workspace and admin keys pass; a session-scoped key is `401` | Documented. [Platform reference](https://honcho.dev/docs/v3/documentation/reference/platform): "A peer-scoped key acts on its own peer"; "It cannot … act on other peers"; "A session-scoped key is confined to its own session and cannot reach peer routes." |
| `POST P/chat` body, under a peer-scoped key | `session_id` and every session in the `filters` allowlist must be sessions the key's peer is an active member of, else `401`. A session that does not exist is a `401` too (the handler's membership check treats a missing session as "not a member"). Workspace and admin keys pass the allowlist as given. | Documented. Platform reference: "On the chat endpoint, a peer-scoped key can only name sessions its peer is an active member of — both the `session_id` and every session in a session allowlist. Naming any other session returns `401`. Workspace and admin keys pass the allowlist through as given." |
| `POST P/chat` `target` | any target under a peer key; it never changes the observer, which is the route's `peer_id` (as M2's `target` rule above) | As M2. |
| `POST W/chat` | stays `501`; when built (M6), workspace or admin only | Chat doc: workspace chat "requires a workspace- or admin-level key". |

**`P/chat` precedence.** (1) Route-level key checks, before any body read, as on every route → `401`: the key's workspace must be the route's, a peer key's peer must be `peer_id`, and a session-scoped key never passes a peer route. (2) Body admission: over 2 MiB → `413`; over 64 KiB raw for `filters` or 256 KiB raw for `response_format`, repeated names, binding failures, invalid options and allowlist, or a rejected schema → `422`. (3) Body-dependent auth → `401`: under a peer key, membership of every named session, so no membership query runs for a request rejected at admission. (4) Business outcomes (§9.4 entry 24). `ChatEndpoints.ReadChatAsync` memoizes the binding per request, and authorization and the built-in service share the prepared result. Admission errors raised during authorization go through the same exception handler as the endpoint's.

Both schemes produce a single `NachosPrincipal` (`IsAdmin`, `Workspaces`, `Peer?`, `Session?`). **One** `IAuthorizationHandler` evaluates route requirements, so policies are declared per route (`RequireWorkspace("workspace_id")`, `AllowMemberRead()`, and so on). `Auth:Enabled = false` is allowed only in Development. **Every authentication or authorization failure, including scope mismatch, returns `401 {"detail": …}`**, matching Honcho's documented behavior.

### 9.3 Routes

Abbreviations: `W` = `/v3/workspaces/{workspace_id}`, `P` = `W/peers/{peer_id}`, `S` = `W/sessions/{session_id}`, `M` = `S/messages`, `C` = `W/conclusions`, `Q` = `W/scopes/{scope_id}`, `H` = `W/webhooks`.

| Method | Route | Notes | M |
|---|---|---|---|
| POST | `/v3/workspaces` · `/v3/workspaces/list` | get-or-create · list | M1 |
| PUT / DELETE | `W` | update · queued delete (202) | M1/M3 |
| POST | `W/search` | hybrid search | M3 |
| GET | `W/queue/status` | reasoning queue status | M2 |
| POST | `W/schedule_dream` | `omni` \| `card_refresh` (204; Δ (M5, D24) also 404, 409, 422) | M5 |
| POST | `W/chat` | workspace dialectic (JSON or SSE) | M6 |
| POST | `W/peers` · `W/peers/list` | get-or-create · list | M1 |
| PUT | `P` | update | M1 |
| POST | `P/sessions` | sessions for peer | M1 |
| POST | `P/chat` | peer dialectic (JSON or SSE, structured, evidence) | M4 |
| POST | `P/representation` | working representation | M2 |
| GET / PUT | `P/card` | peer card (`target` optional) | M2 |
| GET | `P/context` | representation + card | M2 |
| POST | `P/search` | peer-perspective search | M3 |
| POST | `W/sessions` · `W/sessions/list` | get-or-create · list | M1 |
| PUT / DELETE | `S` | update · queued delete (202) | M1/M3 |
| POST | `S/clone` | clone (201) | M6 |
| POST / PUT / DELETE / GET | `S/peers` | add · set · remove · list | M1 |
| GET / PUT | `S/peers/{peer_id}/config` | membership config | M1 |
| GET | `S/context` | token-budgeted context (all Honcho query params) | M3 |
| GET | `S/summaries` | short + long | M3 |
| POST | `S/search` | session search | M3 |
| POST | `M` (and `M/`) | batch create (201) | M1 |
| POST | `M/upload` | multipart file → messages (201) | M6 |
| POST | `M/list` | list | M1 |
| GET / PUT | `M/{message_id}` | get · metadata update | M1 |
| POST | `C` · `C/list` · `C/query` | create · list · semantic query | M2 |
| GET / DELETE | `C/{conclusion_id}` | get · delete (204) | M2 |
| POST | `W/scopes` · `W/scopes/list` | get-or-create · list | M6 |
| GET | `Q` · `Q/status` | get · backfill status | M6 |
| POST / DELETE | `Q/sessions` · `Q/sessions/{session_id}` | add · remove (204) | M6 |
| POST | `Q/sessions/list` | list | M6 |
| POST | `/v3/keys` | mint scoped key | M1 |
| POST / GET / DELETE | `H` · `H/{endpoint_id}` | webhook endpoints | M6 |
| GET | `H/test` | emit `test.event` | M6 |
| GET | `/health`, `/health/live`, `/health/ready` | health | M1 |
| GET | `W/jobs` (Δ ext) | deletion/webhook/backfill job status | M3 |
| POST | `/v3/admin/grants` (Δ ext) | Entra grants | M1 |
| * | `/mcp` | MCP streamable HTTP | M7 |

**Filter compiler:** `FilterCompiler` translates Honcho's JSON filter DSL (field equality, `gt/gte/lt/lte/ne/in/contains/icontains`, nested `metadata`, `AND/OR/NOT`) into parameterized SQL. Each resource has its own field allowlist, and `source_ids` filtering on conclusions gets special handling. The in-memory provider evaluates the same AST.

- **Strict JSON-data ingress:** in-process filters, and stored metadata and configuration built as a `JsonNode`, accept only explicit JSON containers (`JsonObject`, `JsonArray`), JSON-backed values and the literal scalars `string`, `char`, `bool`, the integer and floating-point primitives (finite), `decimal`, `DateTime`, `DateTimeOffset` and `Guid`. A value is classified by its backing runtime value, so any other CLR value (collections, POCOs, enums, `TimeSpan` and so on), including an interface or base-type projection of a non-allowlisted runtime type, is a 422 that names its type; callers convert it first with `JsonSerializer.SerializeToNode`. Lone surrogates, repeated keys and nesting beyond 64 containers are a 422 too. Data already converted by the caller is treated as data and cannot prove its earlier CLR source was well formed: `SerializeToNode` has already turned a lone surrogate into U+FFFD, so callers who need that guarantee must build `JsonObject`/`JsonArray` with literal strings. Every provider and in-process client **must** pass constructed values through the one shared helper, `Nachos.Abstractions.Json.StrictJsonData.ToCanonical`, at ingress, and store or parse only its result (see the strict-data cases in the shared store contract tests). The HTTP path is unchanged.

**M2 memory route notes:**

- **Queue status counts work items.** The wire fields are named `*_work_units`, but Nachos queues one work item per message, covering all of that message's observers, and `W/queue/status` counts those items one to one: `pending` = claimable items (including failed ones waiting to retry), `in_progress` = open items of a unit with an unexpired lease, `completed` = succeeded **plus dead-lettered** items (no further work happens on either), and `total` = their sum. `sessions` maps each session id with selected work to the same counts. Whether Honcho counts per message or per observer is an open parity question, to settle from black-box SDK evidence.
- **`scope` restricts the read.** `P/representation` with a `scope` reads that scope's own view, never the unrestricted one. Δ (M6) Before scopes landed, any value was a `422`.
- **`P/representation` `session_id`** is the §11.8 session allowlist: only explicit conclusions stated in that session are used, and no card is read. The level and session rules are applied inside the store query (the internal, non-wire filter column `Level`), so pages and totals count only visible conclusions.
- **`VisibilityPolicy` holds only the allowlist and scope rules.** The perspective (which observer's collection about which observed peer) is applied by each caller, not by the policy. M3 search and M4 tools must apply it themselves.
- **Provisional parity defaults (open questions, to confirm from black-box SDK evidence):** `max_conclusions` 25, `search_top_k` 10 and `include_most_frequent` false on `P/representation` and `P/context`; `top_k` 10 on `C/query`; `DELETE C/{id}` on a missing conclusion is a no-op `204`.
- **`PUT P/card` with a missing `target` is `404` (open parity question).** Honcho's SDK docs say `set_card` "creates the peer automatically", but black-box, the pinned SDKs (2.5.1) send the `PUT` without creating the target first, so against Nachos the call fails with `404` unless the target exists. M2 keeps the `404`: a server-side get-or-create would let a peer-scoped key create arbitrary peers. A later option is to auto-create the target only for workspace and admin keys and keep `404` for peer keys.
- **The embedding generator is optional in API hosts.** Without one, a semantic read (`C/query`, or a `search_query`) is a `503`, and `POST C` stores conclusions pending for the reconciler.

**`GET W/jobs` (Δ extension; M3 plan D6):** `GET W/jobs?page=&size=&reverse=` returns the standard page envelope of `Job { id, type, target: { kind, id }, status, attempts, error?, created_at, completed_at? }`, oldest first (newest first with `reverse=true`); `cursor` is a 422 as on the other list routes. `id` is the job's work item id as a string; `type` is `deletion` (the only job type in M3); `target.kind` is `session` or `workspace`, and `target.id` the session's or the workspace's own id; `status` is `pending`, `in_progress`, `completed` or `dead_lettered`; `error` is the last failure, or `superseded_by_workspace_deletion` for a session job completed by its workspace's job. A session's job stays listed after the session is removed; a workspace's jobs go with the workspace. Δ (M5, D4) `W/jobs` lists deletion jobs only: dream items never appear in it.

**`POST W/schedule_dream` (M5, as built; D4, D24, D37).** Implemented at the workspace access level. The body is `{observer, observed?, dream_type, rebuild?, session_id?}`: `observer` and `dream_type` (`omni` or `card_refresh`) are required, `observed` defaults to `observer`, `rebuild` defaults to `false` and is valid only for `card_refresh`, and `session_id` optionally scopes a manual dream (§10.1). The answer is `204` when the request was queued, and also when it was deduplicated, promoted or is covered by a dream already started (§10.1); the caller cannot tell these apart. The other statuses are declared in the OpenAPI document, and the checks run in this fixed order:

1. `422`: a missing or invalid field, or `rebuild = true` with `omni`.
2. `404`: the workspace does not exist.
3. `422`: dreaming is disabled for the workspace (the resolved `dream.enabled` or `reasoning.enabled` is `false`). Manual dreams bypass the three gates (§11.10) but not this switch. Δ (M5-14, parent D-43) `peer_card.create` being `false` is not a `422`: the request is accepted (`204`) and the card write is declined when the worker starts the dream (§11.10).
4. `409`: the workspace, or the named session, is being deleted (§13.1). The store checks this before it looks up the peers and the session, so a deleting workspace answers `409` even when a name in the body is unknown.
5. `404`: an unknown observer, observed peer or session, as on every other workspace route.

Store contention is not any of these: when the enqueue loses its application-lock or deadlock race on SQL Server three times (§13.1), the failure is not mapped and the caller sees a generic `500`. That `500` means "try again", and it is distinct from the `409` deletion state, which means the resource is going away. The route is not retried by `Nachos.Client`. Honcho's public page lists only `204` and `422`; the `404` and `409` are Nachos-wide conventions and are recorded as divergences. `POST W/dreams/list` and `GET W/dreams/{run_id}` stay `501` (no run history, which would need its own store and schema), and so does `POST W/chat` until M6. `DELETE C/{conclusion_id}` also answers `409` while its workspace is being deleted (the admission is taken in the tombstone path); its other statuses are unchanged.

**`DELETE W` and `DELETE S` (M3):** both answer `202` with **no body**. Honcho's OpenAPI declares the 202 with an unconstrained JSON schema and its docs name no body, so Nachos sends none rather than invent one; the job is visible through `W/jobs`. A repeated delete while the job runs is `202` again and names the same job. `DELETE W` on a workspace with an active session is `409 workspace has active sessions`: Honcho documents this only in the route's prose ("Returns 409 Conflict if the workspace contains active sessions. Delete all sessions first"), not in its `responses`; Nachos's OpenAPI lists the 409. Once a delete is accepted, every write under the resource is `409` with `workspace is being deleted` or `session is being deleted` (§13.1).

**`POST P/chat` (M4, as built).** The body is `DialecticOptions` (`query`, `stream`, `session_id`, `target`, `reasoning_level`, `include_evidence`, `filters`, `response_format`, `scope`); the route is the only path to `NachosService.ChatAsync`/`StreamChatAsync`, and §11.7 is the behaviour behind it. Without `stream`, or with `stream: false`, the answer is `200 {"content": …, "evidence"?: …}` (`content` null when nothing was read, §11.7); with `stream: true` it is SSE (§9.1).

- **Shape.** The body is read and bound once. A repeated member name at any depth is a `422` at `["body", name]` (the top-level member that holds it), never a silent last-wins. `query` is 1–10,000 characters; `reasoning_level` is one of `minimal`, `low`, `medium`, `high`, `max` (absent is `low`). `stream` and `include_evidence` are booleans: omitted is `false`, and an explicit `null` is a `422` at their location, not `false`.
- **`filters` (D2) is a fail-closed session allowlist**, not the general filter DSL. Its only key is `session_id`, holding a string, a list of strings or `{"in": [...]}`; any other key is a `422` at `["body","filters",key]`. At most 100 entries may be submitted, counted before duplicates collapse, else a `422` at `["body","filters","session_id"]`. `filters` omitted, `null` or `{}` is no allowlist; `{"session_id": []}` is an empty allowlist, which reads nothing and answers `content: null` with no model call (§11.7). A `session_id` must be one of the allowlisted sessions, else a `422` at `["body","session_id"]`; the effective allowlist is then that one session. `P/representation`'s own `filters` are not this rule; aligning them is a follow-up.
- **`scope`** omitted or `null` means no scope; Δ (M6) a scope, or a list of 1 to 100, reads that view, as the `P/representation` rules describe.
- **`response_format`** is parsed against the schema subset (§11.7) before any membership query or model call; a rejection is a `422` at `["body","response_format",…]`.
- **Statuses.** The precedence is §9.2's; the outcomes are §9.4 entry 24. Chat never sends an `Idempotency-Key` and is never retried (§16).

### 9.4 Intentional deviations (Δ summary)

1. Additional RFC 9457 fields on errors (the `detail` field is kept).
2. Extension routes: `W/jobs` and `/v3/admin/grants`.
3. `X-Nachos-Signature` and `X-Nachos-Delivery-Id` headers, sent in addition to `X-Honcho-Signature`.
4. Hard token budget in session context (§11.6). It can return less content than Honcho in overflow edge cases: the budget counts content tokens only (not the JSON envelope), the representation and card share at most half of it, a summary at most 40% of the rest, and a message that does not fit whole is left out with every older one. `tokens` must be 1–100,000.
5. `times_derived` does not inflate on worker retries.
6. Webhooks are retried with backoff (upstream sends once).
7. Health endpoints are split into `/health/live` and `/health/ready`. `/health` is kept.
8. The Entra auth scheme.
9. The optional `Idempotency-Key` header on non-idempotent mutations (§9.1).
10. `POST /v3/keys` rejects `peer_id` together with `session_id` (422). Honcho's public docs don't forbid the combination; Nachos keeps keys to a single narrowest scope.
11. A JSON request body that is not valid UTF-8 is rejected as a whole, before JSON parsing, with `422` and `[{"loc":["body"],"type":"json_invalid",…}]`. This applies even when the invalid bytes are in a field Nachos would otherwise ignore. **Inference, not measured:** FastAPI, which Honcho uses, most likely returns `400` for an undecodable body. Nachos keeps its existing `422 json_invalid` family. ASCII-escaped surrogates (`\uD800`) are valid UTF-8 and follow the strict JSON-data rules (#9), not this rule.
12. The `Idempotency-Key` header (§9.1) is taken exactly as sent. Nachos does not trim, split on commas, fold case or otherwise normalize it. A single value that contains a comma is one literal key. Core's existing rule (1–255 ASCII characters) is the only validation applied, and no new rule for whitespace, control characters or printable characters is added. If the header appears more than once, Nachos rejects the request after authorization with `422` and `loc ["header","idempotency-key"]`; it does not join the values into a different key. CR/LF can never reach the application, because Kestrel rejects them at the transport.
13. `Conclusion.source_message_ids` lists the cited messages in message order, not citation order: the deriver normalizes each fact's citations to their position in the batch, and when two facts in the same batch deduplicate to one conclusion, their citations are merged with a union. Δ (M5, D10) Merging no longer stops at the batch boundary for a corroboration (see 14); it still does for a replacement.
14. Δ (M5, D10) **Closed for corroboration only.** A corroboration adds one to `times_derived` and now also unions the new fact's source message ids into `source_message_ids`, after the ones already stored, in the same fenced commit, once per batch. The union is ordered (fact order, then message order) and de-duplicated by ordinal comparison. It is carried by `DerivationChanges.CorroborationSources` (an optional, additive, ordinal dictionary keyed by conclusion id) and `DeduplicationResult.Corroborations` (`Corroboration(ConclusionId, SourceMessageIds)`). A **replacement** carries no sources, so it adds no message citations: a conclusion whose content is replaced keeps only the citations it already had. That remaining part of the gap is tracked as follow-up `fu-replacement-citations`.
15. The offset-page `total` is an exact count. Honcho caps it at `PAGINATION_COUNT_LIMIT` (default 100,000) and reports that limit plus one when there are more rows.
16. Options of the 3.6.0 wire whose feature is staged are rejected, never ignored. The options rejected in M3 return `422` with `type: "unsupported"` and a `loc` that names the option. They are: `cursor` on the list routes, `scope_id` on `POST /v3/keys`, and the conclusion filter fields `source_ids` and `source_message_ids` (array containment, a later task). Δ (M6) Scopes are built: the session list accepts `include_scopes`, `scope` and `in_no_scope`, and the representation, context, `W/search` and `P/chat` routes accept `scope`. The conclusion filter `level` is implemented: the four level names, with `eq`, `ne` and `in`, where a bare array means `in`. That follows Nachos's general filter rule, which Honcho does not document for `level`. The conclusion filter `times_derived` (numeric comparisons) is a **Nachos extension**: Honcho's public Using Filters page does not document it.
17. `GET S/context` takes at most 100 `sessions` names, for every key; more is a `422` at `["query","sessions"]`, checked before any membership query. Honcho documents a 1,000-session cap that its own request-line limits make unreachable, and no `422`. Nachos bounds the membership checks a scoped key can trigger per request.
18. Δ (membership windows) A session membership keeps every window it has had. A window is a half-open range of message `Seq` values, `[FromSeq, ToSeq)`, open-ended while the peer is a member. Joining by `POST S/peers` (or the roster of `PUT S/peers` or a session create) opens a window at the session's next `Seq`. A peer that joins by appending opens its window at the `Seq` of its own first message in the batch, so its earlier messages in that batch, and everything before the batch, stay outside it. **Narrowed mixed-batch visibility:** a peer joining by appending no longer sees other peers' messages that precede its own first message in the same batch, which the earlier interim rule (join at the earliest `created_at` of its messages) did show; its own messages stay visible. Leaving (`DELETE S/peers` or omission from `PUT S/peers`) closes the open window before the session's next `Seq`. A window that would hold no message is dropped. A normal rejoin opens a new window and keeps earlier windows, preserving recall for those Seq-bounded windows. Roster timestamp values do not set `Seq` boundaries, but `LeftAt IS NULL` gates an open window; closed windows and frozen below-fence visibility are unchanged. An old-style leave leaves its window row open, which upgraded readers ignore while `LeftAt` is non-NULL. A native leave or rejoin for that peer discards the stale window rather than guessing its end; this loses recall from that window. A native rejoin also opens a fresh window. An old-style rejoin cannot resurrect a discarded window, but it can reactivate an open window if no native leave or rejoin for that peer intervenes. Other peers' appends do not discard it; this case is covered by the mandatory drain below. A peer's perspective search shows another peer's message only when one of its windows holds the message's `Seq`. The observers of an appended message are resolved at its `Seq` (§10.2), over the windows as the append leaves them, and are frozen in the work item's payload. Both providers apply the same rule.
19. Δ (membership windows) Visibility follows arrival order (`Seq`), never `created_at`. A client may backdate a message (an import), but the date neither moves a window nor places a message inside one: a message that arrives while a peer is not a member stays invisible to that peer, whatever its date, and a message that arrives inside a window is visible whatever its date. A peer's perspective search always includes the peer's own messages in sessions it is or was a member of.
    **Legacy and upgrade.** `SessionPeers.JoinedAt`/`LeftAt` remain, maintained by every writer as before, including the rule that a sender joining by appending gets the earliest `created_at` among its messages in the batch, or now if that is later. They are a compatibility projection for earlier builds: their values do not set `Seq` boundaries, but `LeftAt IS NULL` gates open windows; frozen `LegacyJoinedAt`/`LegacyLeftAt` decide visibility below `F`. A session written only by an earlier build is fenced at its first membership change or append under the upgraded build. The fence `F` is that session's next `Seq`. Each membership's `JoinedAt`/`LeftAt` is frozen at that moment into `LegacyJoinedAt`/`LegacyLeftAt`, and active members get a window from `F`. Messages below `F` keep the earlier timestamp rule over those frozen values, so they keep exactly the visibility they had, including the interim backdating rule. A session never written by the upgraded build keeps the earlier timestamp rule in full until it is fenced. Sessions created by the upgraded build are fenced at `1`.
    **Mandatory rollout step:** drain every pre-upgrade API and worker revision before the upgraded build starts writing; mixed-version operation is unsupported and unsafe. Earlier builds neither read nor write windows. While they run alongside the upgraded build, their readers still apply the timestamp rule to fenced sessions, which the new rule exists to close. Their roster writes bypass the windows: an old-style leave leaves an open window row untouched but sets `LeftAt`, and an old-style rejoin can reset `LeftAt` to `NULL` and reactivate that stale open window. The schema change is additive (nullable columns and the `SessionPeerWindows` table; no data moves at deployment), but this does not make mixed-version operation safe.
    **Existing pre-release databases.** The schema version stays 1 until the first release (§7.3), so the schema gate reads an existing version-1 database as current and does not look for changes: it never adds the fence columns or `SessionPeerWindows` by itself. It refuses such a database, because a table the schema defines is missing, rather than run against it. Before any upgraded process starts, review `nachos schema report`, then run `nachos schema upgrade`. This change alone is auto-safe; if the report also carries the non-auto-safe version-1 changes of §7.3, that database takes `--approve-reviewed` instead, as §7.3 says.
20. **Known gap:** `IdempotencyRecords` keep the captured response, which holds the message bodies, for up to 24 h after their session is deleted: the session deletion does not remove them (the record carries no session id), and the workspace deletion or the expiry does. A key replayed after the session was deleted and recreated never returns them (§9.1: the hash is bound to the session's `uid`, so it is a `422`).
21. **Known gap, operational:** a scoped key (peer or session) names its peer or session by name, and nothing revokes it when that peer or session is deleted, so it also reaches a later peer or session created with the same name. Issue scoped keys with `expires_at`, or rotate the signing key, which revokes every key at once.
22. **Known gap:** reads of a session that is being deleted (`Deleting`) are not uniformly hidden. Search excludes it (every scope), but `GET S/context`, `S/summaries` and the message list still read it and may return partially purged data until the deletion job removes the session. Chat that names such a session likewise still reads its configuration and the conclusions not yet purged.
23. Δ (M4, D2) `P/chat` `filters` is a fail-closed session allowlist (§9.3): only `session_id` is accepted, capped at 100 submitted entries, and `session_id` must be inside it. Honcho documents `filters` as its general filter object; Nachos rejects what it cannot apply rather than read without the restriction.
24. Δ (M4, D3) **`P/chat` statuses.** `200`; `401` auth (§9.2, including a peer key naming a session its peer is not an active member of, or one that does not exist); `404` a missing workspace or (for workspace and admin keys) a missing session named by `session_id`. Under workspace or admin keys, a missing session named only in `filters` contributes no rows. `413` HTTP body over 2 MiB; `422` validation, the schema subset, the fixed part of the model-input budget, and a structured answer still invalid after its one retry (or invalid with no room for the retry), which carries a `detail` only, and a prompt the model provider's content filter refused (its HTTP 400 with the code `content_filter`), with a fixed detail; `500` an unexpected failure (including a permanent error from the model provider), a tool exception, or a stored custom instruction over the current limit (§11.7, D22); `502` the model replied without a usable answer (filtered, blank, or a structured answer cut at the output limit), with a fixed detail and no model text; `503` no chat model configured, or a transient failure of the chat model or of an embedding call (throttled, unavailable, unreachable, or timed out other than by the caller's own cancellation; only the transient ones carry `Retry-After: 30`), or, while the host starts, an embedding model not yet checked against the database (`Retry-After: 5`). After the first frame of a stream no status can change: every failure aborts the connection (§9.1). **Honcho documents a structured-output failure as `500`; Nachos answers `422` deliberately**, because the request's own schema was not met. Honcho's blanket documented statuses do not override D3. The manifest's statuses for the route (`200`, `422`) are a subset of these outcomes.
25. Δ (M4, D4) `reasoning_trace_id` is the request's W3C trace id (lower-case hex) or `null` when no trace is active. Honcho documents it as "currently always null"; the field is nullable, so a value is additive.
26. Δ (M5, D24, D37) **`schedule_dream` and `DELETE C/{id}` statuses.** `POST W/schedule_dream` answers `204`, `404`, `409` and `422`, where Honcho's public page lists `204` and `422`: `404` for an unknown peer or session and `409` for a workspace or session being deleted are Nachos-wide conventions. `422` also covers `rebuild = true` with `omni` and a workspace whose dreaming is switched off. `DELETE C/{id}` adds `409` for a deleting workspace. A request that is deduplicated, promoted or covered by a dream already started is still `204`. A store that loses a lock race three times answers a generic `500`, never `409`. Details are in §9.3.
27. Δ (M5, D4) `GET W/dreams/{run_id}` and `POST W/dreams/list` stay `501` (Nachos keeps no run history), and `W/jobs` lists no dream. The outcome of a dream is visible only in telemetry (§19).

---

## 10. Background processing

### 10.1 Task types and work units

| Task type | Work-unit key | Handler |
|---|---|---|
| `representation` | `representation:{ws}:{session}:{observed}` | Deriver (batched by tokens/age) |
| `summary` | `summary:{ws}:{session}` | Summarizer |
| `dream` | `dream:{type}:{ws}:{observer}:{observed}` | Dream orchestrator (Δ (M5, D39) `DreamHandler`, §4.2) |
| `webhook` | `webhook:{ws}` | Webhook dispatcher (enqueues deliveries) |
| `deletion` | `deletion:{ws}:{kind}:{id}` | Deletion service |
| `reconciler` | `reconciler:{kind}` | Embedding sync, tombstone purge, queue cleanup |
| `scope_backfill` / `scope_removal` | `scope_*:{ws}:{scope}:{session}` | Scope maintenance |

Work within a unit is processed **serially, in `Id` order**. Different units run concurrently up to `Worker:MaxConcurrency`.

Δ (M5, D3, D5, D22, D26, D29) **Dream items.** A dream is an ordinary `WorkItems` row (`TaskType` 3) with a JSON payload, an `AvailableAt` and a pending-dedupe rule, so it survives restarts (the earlier `DerivationChanges` comment, that a lease without items names a dream, is corrected in D3). Units are per type: `dream:omni:…` and `dream:card_refresh:…` are different keys, so an omni dream and a card refresh of one pair may overlap. That is safe because a card write is a compare-and-set on the card's `UpdatedAt` and conclusion inserts are idempotent. Every dream item has `TokenCount = 1`, and `WorkBatchPolicy.Immediate` always takes at least one item, so **one lease claims exactly one dream item**.

- **Triggers.** `omni` is `Manual` or `Idle`; `card_refresh` is `Manual` or `Deletion`. `DreamRequest` rejects other pairs, `Rebuild` on `omni`, and a session with any trigger but `Manual`.
- **Started marker.** The payload carries a `started_at`, written by `BeginAsync` under a row lock. SQL does not record which item a lease claimed, so this marker is the durable fact that a dream has started.
- **Deduplication** runs inside the serialized admission below.
  - **Idle** is a no-op while any open item of the unit exists (pending, leased or started).
  - **Manual**, of either type: an **unstarted** item is promoted in place (`trigger = manual`, `AvailableAt = min(existing, now)`, `rebuild |=` the request for `card_refresh`, and the session scope below). A **started** item, of either type, makes the request a no-op: a request is a no-op when a dream is "already pending or in progress", and joining a started run would need a second lease on one unit. A manual request onto a started `card_refresh` that has a delayed `Deletion` successor (below) promotes that successor.
  - **Deletion** (`card_refresh` only): a no-op while an unstarted item exists, so a manual rebuild is preserved untouched. Δ (M5) One change is made to such an item: a session scope on it is cleared (the column and the payload) and the item is marked as covering a deletion, so purging that session cannot remove the only refresh the deletion has. Δ (M5) A `card_refresh` that covers a deletion and completes with its card write refused (`card_conflict`, or a card source gone) queues another one in the same transaction, under the unit lock, at most 3 times in a row (a later deletion starts a fresh count); a manual refresh that never absorbed a deletion is not requeued. Behind a **started** `card_refresh` only, one delayed pending `Deletion` item is inserted and kept: the started run's snapshot predates the deletion, so it cannot satisfy it. It is a plain item with the same unit key.
  - `BeginAsync` and promotion serialize on the item row, and `BeginAsync` returns the authoritative post-promotion request, so either order is consistent. The handler takes the trigger, `rebuild` and session only from that returned request.
- **Session scope (D29).** A manual request's `session_id` scopes exactly two reads of the run, `search_messages` and `get_recent_conclusions`, through `VisibilityPolicy.Narrow` (a scoped `get_recent_conclusions` lists only that session's explicit conclusions); `search_conclusions` and every other read stay unscoped, and the whole visibility policy always applies. Promoting an unstarted item: an unscoped manual request clears the item's scope; a scoped request onto an unscoped item is a full no-op; a different session onto a scoped item clears the scope; the same session leaves it. A scoped manual `card_refresh` with `rebuild = true` onto an unscoped pending `Deletion` refresh is likewise a `204` no-op: the rebuild is not applied, and the caller repeats the request unscoped. A session purge removes the pending scoped item.
- **Serialization (D26).** Producers use one transaction-aware enqueue on both providers (in memory it runs under the store gate): admit the workspace (S), then a named session (S), then take a transaction-scoped exclusive `sp_getapplock` per unit (`nachos:dream:` plus the lower-case SHA-256 of the unit key, with a bounded timeout and ordinal-sorted keys when one write covers several pairs). Only producers take it; worker transitions never wait on it, Δ (M5) except a `card_refresh` commit, which may queue its successor. Contention is the one case that retries (§13.1); Δ (M5) a direct conclusion delete, which takes the support lock dreams hold, retries the same way.
- **Progress (D22).** Each fenced commit records `phase_done` (`deduction`, `induction`) in the payload in the same transaction as the phase's writes. After a retry or lease loss, `BeginAsync` returns the committed phases and the handler skips them. `started_at` and the snapshot of the count are persisted on first start, so a retry subtracts the original snapshot.

### 10.2 Enqueue (transactional)

Core validates the batch (1–100 messages, each ≤ 25,000 characters) and resolves each message's `reasoning.enabled` (message > session > workspace > global; §8), then calls `IMessageStore.AppendAsync` with one `DeriveIntent` per message. Δ (M2, D1) The store runs these steps **in one SQL transaction**:

1. Allocate seq numbers (the session row lock serializes appends to the session).
2. Upsert the sender peers and their memberships.
3. Insert the messages.
4. Insert one `representation` work item per derived message whose sender has at least one observer (`ObserverRule`, resolved at the message's `Seq` over the membership windows as the append leaves them, never at its `CreatedAt`; §9.4 entry 18); the payload snapshots the observers and the message's own reasoning block.
5. (M3) Insert pending `MessageEmbeddings` chunks and a `summary` work item when the short or long threshold is crossed (D13).
6. Commit.

Δ This closes the upstream window where a message could commit without its work being enqueued.

### 10.3 Claim and lease

`IWorkQueue.TryAcquireAsync(owner, taskTypes, leaseDuration)` (Δ M2, D2: inline SQL in `SqlWorkQueue`) does the following:

1. Selects, from a snapshot, the oldest eligible units without an unexpired lease. For `representation`, a unit is eligible when its accumulated `TokenCount` reaches the eligibility threshold or its oldest item exceeds the max age.
2. Per candidate, locks its lowest open item and takes the lease: a fresh row, or the reclaim below. Δ Complete, fail, release and deletion fencing **delete** the lease row, so no row outlives the names in its key. Tokens come from `FencingTokens` (an identity table seeded at 2^40, above any token a row counted itself; an identity value is never reissued after a delete or a rollback), and one is taken only while the unit's row is held, so a unit's tokens only grow. A sequence is not used: taking a value needs `UPDATE` on it, which the runtime roles do not have. `PruneSucceededAsync` also deletes rows that have been expired for 24 hours (holders that stopped without ending their lease) and spent tokens.
3. Returns the unit's items, up to the batch token target.

The worker renews the lease while it processes. All writes made by a handler check the fencing token. Expired leases are reclaimed.

**Isolation and hints (normative).** The database runs with `READ_COMMITTED_SNAPSHOT ON`, which is the Azure SQL default and is also set by the dacpac's database options for SQL Server. The procedure:

- runs explicitly at `SET TRANSACTION ISOLATION LEVEL READ COMMITTED`;
- reads `WorkItems` and `WorkUnitLeases` candidates with `WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)`;
- never combines `ROWLOCK` with `READCOMMITTEDLOCK` (same mutually exclusive hint group);
- never uses `READPAST` without `READCOMMITTEDLOCK`, which RCSI rejects;
- claims an expired lease with a single `UPDATE … SET Owner, ExpiresAt WHERE WorkUnitKey = @k AND ExpiresAt < @now`, checking the row count, so no read-then-write race exists; the new token is then put on the row it holds, in the same transaction.

Multi-row locks are always taken in `Id` order. Integration tests (§17, item 2) cover RCSI ON, concurrent claimers, and expiry/reclaim contention, and assert that a unit is never held by two owners.

### 10.4 Outcomes (Δ explicit states)

`Status` is one of `Pending`, `Succeeded`, `Failed` (retryable, `AvailableAt` backoff with jitter), `DeadLettered` (after `MaxAttempts`, default 5), or `PartiallySucceeded` (dreams where one specialist failed). Δ (M5, D2, D23, D30, D43) `PartiallySucceeded`, `Cancelled` and `Deleted` are **dream outcomes**, not stored statuses: widening the `WorkItems.Status` check would alter an existing constraint, which is not auto-safe. A finished dream is always stored as `Succeeded`, and its `Error` column carries the canonical text: `NULL` is `Succeeded` (a successful completion writes `NULL` explicitly, which clears the text of an earlier failed attempt); `partially_succeeded:` followed by a sorted, distinct, comma-separated list of the reasons `card_conflict`, `deduction_failed`, `induction_failed`, `tool_round_cap`, `invalid_reference`, Δ (M5) `input_budget`, `card_cleared` is `PartiallySucceeded`; `cancelled_new_activity`, `cancelled_not_due`, `cancelled_disabled` are `Cancelled`; `resource_deleted` and `superseded_by_workspace_deletion` are `Deleted`. `DreamOutcome` (`Succeeded`, `PartiallySucceeded`, `Cancelled`, `Deleted`, `Failed`, `Unknown`) is the domain enum and the `nachos.dream.outcome` value (§19): `Failed` is a dead-lettered item and `Unknown` a succeeded item whose text is not canonical, and both are classification values only, never persisted. `DreamOutcomes.Classify(status, error)` is the one reader. The handler does not guess the outcome from the row: a fenced commit returns a typed `Terminal` outcome only after the terminal transition was persisted (D43), and no gate cancels a started item (only switching dreaming or reasoning off can end one, as `cancelled_disabled`, when the handler next starts it, and, for a `card_refresh` only, `peer_card.create` being `false`, §11.10). Δ (M2) A transient model-provider failure (408, 429, 5xx, a connection error or a provider timeout) consumes no attempt: the unit is released with the same backoff, so an outage never dead-letters work, and repeated transient failures are logged as errors after `Worker:TransientFailuresBeforeError` (10) in a row. Δ (M5, D31) `IWorkHandler` has a default interface method `OnDeadLettered(WorkLease)`, which `QueueConsumerService` calls only after the store persisted the dead-letter transition (and not for a transient release); `DreamHandler` uses it to count `failed`. In M2 dead-lettered items are redriven with SQL (documented in the "Run the worker" guide); there is no command yet. The queue status DTO stays Honcho-shaped. `W/jobs` and metrics expose failures and dead letters, and a `work.dead_lettered` webhook event fires when an item dead-letters. Δ (M5) The dream outcome is visible only in telemetry and warning logs: `W/jobs` does not list dreams (§9.3).

### 10.5 Worker-hosted services

- `QueueConsumerService`: N consumer loops with poll backoff and jitter.
- `ReconcilerService`: one per cluster, guarded by a lease. It embeds `Pending` chunks in batches, purges tombstoned conclusions, and prunes completed items older than the retention period. Δ (M5) It purges `DeletedAt <= cutoff AND (RestorableUntil IS NULL OR RestorableUntil <= now)` with two seeks, one per branch, so rows still restorable are not read; prunes dream runs older than `Reconciler:DreamHistoryRetention` (default 30 days) with their marks, unless one of their deletions is still restorable; and, first and isolated from the other steps, settles dead-lettered card refreshes that covered a deletion (§11.10, **Card writes**). Every step is isolated: one that fails is logged, the later ones run, and the next tick is delayed. The purge of ended windows tries each collection once per tick and leaves one whose locks are held to the next.
- `DreamScheduler`: evaluates due dreams periodically, and is also triggered by deriver completions. Δ (M5, D7, D36, D41) It runs on a timer (`Dream:ScanIntervalSeconds`) in the worker, and the deriver handler pokes it (`IDreamTrigger.Poke()`) after each successful commit. Each scan runs in a fresh DI scope, pages candidate collections (§11.10) and enqueues an idle `omni` only when all three gates hold. One singleton `DreamScheduler` is forwarded to both `IDreamTrigger` and the `IHostedService`, because registering the type twice would create two instances; `AddDreamer()` registers it, and replaces the `NoOpDreamTrigger` that `AddDeriver()` adds with `TryAddSingleton`, so the deriver never needs to know whether a scheduler exists. When the test host (`NachosApiFactory`) turns worker loops off, the forwarded hosted service is removed, so API tests never run the scheduler by default; a deployed API process on the in-memory provider does run it, because it hosts the worker loops itself (`Nachos.Api/Program.cs`). A tick that throws is logged and waited out: the wait starts at the scan interval and doubles on each consecutive failure, up to eight times the scan interval, and a good tick resets it, so no failure wait is shorter than the scan interval. An unset `dream.enabled` or `reasoning.enabled` means enabled (§8). Δ (M5, review; the switches are those of D18 and D33, and no D-row states the session and custom-instructions limitation itself) Only the **workspace** configuration (over the deployment default) is resolved for these two switches, by `ScheduleDreamAsync`, the scheduler and the handler alike; a session's `dream` configuration is accepted and stored but does not currently affect dreams, and `dream.custom_instructions` at any level is accepted and stored but no dream prompt reads it. Δ (M5-14, parent D-43) The handler also resolves the workspace's `peer_card.create` (over the deployment default; unset means `true`) from the same read. When false, it gates only card writes for `omni`, but cancels `card_refresh` as `cancelled_disabled` (§11.10, **Card writes**). Dreams do not read `peer_card.use` or the session's `peer_card` configuration.
- `WebhookDeliveryService`: drains `WebhookDeliveries`.
- The API also triggers bounded **immediate embedding** of freshly inserted messages, as best-effort. The reconciler is the guarantee.

---

## 11. Agents and memory behaviors

### 11.1 LLM layer

- Builds on **`Microsoft.Extensions.AI`** (`IChatClient`, `GetResponseAsync<T>` structured output, streaming).
  - Δ (M4) **Microsoft Agent Framework is not adopted in M4.** Nachos owns the dialectic's tool loop (§11.7) over the same `IChatClient` pipeline, with plain `AIFunction` tools (the `Microsoft.Extensions.AI` tool type), and uses no `FunctionInvokingChatClient`. Checked in `Microsoft.Extensions.AI` 10.10.0:
    - once its iteration count reaches `MaximumIterationsPerRequest`, `FunctionInvokingChatClient.GetResponseAsync` clones the options without the function tools and makes one more inner call inside the same non-streaming call. That conflicts with a synthesis that is a separate call under the same provider pin and streams its tokens;
    - it returns every turn's messages in one `ChatResponse`, where Nachos measures and admits each round itself (§11.7);
    - it catches a function's exception while the request is not cancelled and hands it to the model as a result, rethrowing only after `MaximumConsecutiveErrorsPerRequest` (default 3) consecutive failing rounds. That conflicts with the rule that an unexpected tool exception is a `500`.
  - `ChatClientAgent` wraps the same function-invocation client, and the dialectic is stateless per request (no threads, no memory providers), so an agent type adds nothing here. Agent Framework 1.4.0 also brings packages unused in Nachos (`Microsoft.Agents.AI.Abstractions`, `Microsoft.Extensions.AI.Evaluation`, `Microsoft.Extensions.Compliance.Abstractions`, `Microsoft.Extensions.VectorData.Abstractions`), each needing a licence review and widening the vulnerability surface. Because the tools are plain `AIFunction`s, adopting an agent framework later (for example for the M5 dream specialists) does not change them. Δ (M5, D8) The M5 dream specialists did not adopt one either: they run on the Nachos-owned `DreamAgentLoop` (§11.10), for the same reasons.
- `ModelProfile` options: model or deployment, max output tokens, temperature, and a fallback profile chain. Each agent names a profile (`Llm:Agents:{agent}`, else `default`).
  - Δ (M4) **Levels and profiles.** Each dialectic level may name a profile (`Nachos:Dialectic:Levels:{level}:Profile`, §8). `NachosChatClients.ForProfile(name)` returns the pipeline of that profile and its fallback chain, the same instance `ForAgent` returns for an agent mapped to it; a null level profile uses `ForAgent("dialectic")`. A profile has no reasoning-effort, structured-output-mode or tool-iteration field in M4: the iteration cap is the level's, the structured output is validated by Nachos (§11.7), and `reasoning_level` selects a level, not a provider setting.
- The `IChatClient` pipeline includes:
  - `UseOpenTelemetry()`.
  - A tagging step that adds `nachos.agent`, `nachos.workspace` and `nachos.prompt` to the OpenTelemetry span (callers pass them in `ChatOptions.AdditionalProperties`), so the GenAI token-usage data is attributable without a separate accounting client (§19).
  - `NachosFallbackChatClient`, which retries on the next profile for retryable errors.
    - Δ (M4) **Provider pin.** Once a request has a provider, it never falls back to another one. A request-scoped `FallbackPin` travels in `ChatOptions.AdditionalProperties` under `FallbackPin.PropertyKey`, one new pin per dialectic request. The first successful call records which link of the chain answered; every later call of that request (the remaining tool rounds, the synthesis and its structured retry) goes to that link only.     A first call that fails before any link has answered leaves the pin unset, so the chain still falls back then, but only on a retryable failure (408, 429, 5xx, a timeout or a connection error). `ChatOptions.Clone()` copies the property references, so the synthesis options, which are a clone of the loop's, share the one pin. Without a pin, the Deriver and the Summarizer behave as before. A pipeline of one profile has no fallback client, so its pin is never consulted. A pin belongs to one chain, and keeping it there is a caller invariant: it stores a link index, not the chain's identity, so only an index past the end of a chain is rejected as an error; an in-range index from another chain is not detected.
      - Planned (future): `UseDistributedCache()` for deterministic calls. The built pipeline does not install it.
- `IEmbeddingGenerator` with dimension validation at startup (the schema fixes 1536). Token-based chunking (20% overlap) arrives with message embeddings in M3.
- Budgets count `o200k_base` with a managed counter that matches tiktoken 0.14.0 and runs in near-linear time; chunking uses the embedding model's encoding through `Microsoft.ML.Tokenizers`.

### 11.2 Deriver (explicit-fact extraction)

**Input:** a batch of messages from one session for one observed sender, plus a little surrounding context, limited to what the observers it is extracted for could read (see Δ below). Each message is speaker-tagged and timestamped. Resolved custom instructions are included.

**Behavioral requirements for the (clean-room) prompt:**

- Extract only **atomic, self-contained facts about the target peer**, grounded in the target's own messages.
- Other speakers' messages are context only.
- Explicit assent ("yes, that's right") may incorporate details from what the target agreed to.
- Convert relative dates to absolute dates using message timestamps.
- Skip pleasantries and trivia. There is no quota; returning zero facts is valid.

**Output:** `ExtractionResult { facts: [{ content, source_message_ids }] }`, validated.

**Persistence:**

1. Embed the distinct facts, at most 64 to a request. If a request fails, nothing is stored and the batch is retried; a fact the provider refuses is stored without a vector (see Δ below).
2. For each observer collection, run exact then semantic dedup (≤ 0.05). On a duplicate, either record a corroboration (`ConclusionCorroborations`, with the source batch key) or replace the existing fact when the new one is richer.
3. Insert the remaining facts with provenance.
4. Update the dream-scheduler counters.

Δ (M2) As shipped:

- **Q5:** an explicit conclusion's wire `source_ids` is **empty** (deriver- and API-created alike). The source message ids are kept in `InternalMetadata.source_message_ids`, with the prompt id and version and the embedding model (`embedding_model`). `ConclusionSources` holds conclusion-to-conclusion premises only. To revisit with black-box SDK evidence.
- **Q8:** the Deriver writes **no peer cards** in M2, even when `peer_card.create` is true; cards are set with `PUT P/card` until dreams maintain them (M5). Δ (M5, D8) A `card_refresh` dream now maintains the card (§11.10); the deriver still writes none. Δ (M5-14, parent D-43) For dreams, `peer_card.create` is now read: the dream handler resolves the **workspace** value over the deployment default (unset means `true`), and when it is `false` no dream writes the card (§11.10). `PUT P/card`, `peer_card.use` and the session-level value are unchanged by this, and dreams do not read them.
- Corroboration is not a `ConclusionCorroborations` row: one fenced derivation commit applies the batch (D14).
- Workspace and session `custom_instructions` (and their `reasoning.custom_instructions`) go in the system prompt. Message-level `reasoning.custom_instructions` travel in the user message as data (`message_instructions`), which the prompt says cannot override its rules. Blank messages are not sent to the model.
- Δ (issue 2, parent DECISION deriver-visibility@1) **An observer never receives a fact extracted from a model input that held a message it could not read.** An observer's readable set is the batch's target messages whose enqueued snapshot names it, plus the targets and context messages that its membership windows cover or that it sent itself (§9.4 entry 19). The snapshot is authoritative: the visibility read only narrows what an input holds. It never adds an observer, and an observer it wrongly hides a target from still gets that target and its facts, but none of the context it cannot read. The sender, observing itself, follows the same rule. Observers with the same readable set share one model call, so a batch that everyone could read makes exactly one. `message_instructions` hold only those of the call's own targets. A fact still reaches an observer only if every message it cites has that observer in its snapshot. A batch makes at most max(4, target messages) calls, one after the other: with more distinct readable sets than that, each target gets one call for its snapshot's observers, with at most 10 earlier messages that all of them could read as context. That can lose context but never leaks. Each observer's facts from all its calls are deduplicated together, once per collection, and the batch still commits once, so a fact found by two calls counts once. Conclusions stored before this rule are not checked again.
- Δ (issue 2) **An incomplete answer stores nothing.** An answer the provider marks with finish reason `content_filter` or `length` fails the attempt, even when its JSON parses, as in chat's structured answers (§11.7) and dreams (§11.10); an answer without a finish reason is accepted. The batch stores nothing, not even from its other calls, and the attempt counts, so a batch whose answer is incomplete every time is dead-lettered after `MaxAttempts`. The recorded error names the failure's type. The logs name its type and a reason from a fixed set of codes, which tells an answer cut at the output limit from one the content filter stopped; neither holds the answer's text.
- Δ (issue 2) **A fact the embedding provider refuses is stored without a vector.** A permanent refusal of the input is HTTP 400, 413 or 422. The first refusal of an attempt sends a short fixed probe text, once for the whole attempt and before anything is split: if the probe is refused or fails, the cause is not the facts and the attempt fails. Otherwise the refused request, and every refused half of it, is halved until each refused fact stands alone, and only those facts go without a vector. One refused fact in a full request of 64 costs 14 requests in all (the request, the probe, and two halves on each of six levels); a request refused for every one of its n facts costs at most 2n with the probe. Every other failure (401, 403, 404, 408, 429, 5xx, a timeout, a connection error, vectors of the wrong number or size), of a request, a half or the probe, fails the attempt and stores nothing. A fact without a vector is a normal, pending conclusion in every observer's collection. It names no `embedding_model`, semantic reads leave it out, and dedup recognises it by its exact text only, so a reworded copy is stored beside it. The reconciler tries to embed it like any pending conclusion and marks it failed after `Reconciler:EmbeddingMaxAttempts` counted ticks; deriving the same text again corroborates it and does not queue it again.

### 11.3 Summarizer

- Short and long summaries are independent and cumulative (prior summary + new messages). If both are due, they run concurrently.
- Short summaries emphasize concise factual coverage. Long summaries add themes, context, and apparent preferences or personality.
- Each stored summary records the message ID it covers through and its token count.

### 11.4 Working representation and peer context

`RepresentationBuilder` blends three sources, deduplicates them, orders them deterministically, and formats them as Markdown sections by level:

- top-k semantic matches for an optional query,
- the most-frequently-derived conclusions (`include_most_frequent`),
- the most recent conclusions,

Inputs: `max_conclusions`, `search_top_k`, `search_max_distance`, and session allowlists. Allowlists restrict results to explicit conclusions attributable to the listed sessions. `PeerContextService` returns `{ representation, peer_card }` for `(observer = caller or target perspective, observed)`.

### 11.5 Search

`HybridSearchService` runs vector and lexical candidate retrieval concurrently (each up to 4 × limit) and fuses the results with reciprocal rank fusion (k = 60): a message scores `Σ 1 / (60 + rank)` over the lists it appears in, appears once, and ties go to the newest message (`CreatedAt`, then `Seq`, descending), then the lowest public id. The top `limit` (1–100, default 10) are returned. Scopes:

- **workspace**: all sessions.
- **session**: one session.
- **peer perspective**: sessions the peer attended, constrained to the peer's `Seq` membership windows (§9.4 entries 18-19).

Filters come from the filter compiler.

- **Lexical matching.** A message matches when it contains **any** term: a word or word prefix while the full-text index serves the query, a case-insensitive substring otherwise (a superset). Matches rank by the number of distinct terms matched, then newest (`CreatedAt`, then `Seq`, descending, then public id). Full-text `RANK` and occurrence counts are not used, so every provider orders the same matches the same way. Any-term matching lets a question such as "what did the user say about lemons" find a message that only mentions lemons.
- **Term sanitizer.** User text never reaches the lexical store. `LexicalQuery.Terms` keeps only Unicode word tokens (maximal runs of letters, digits and marks), lower-cased and deduplicated. A token longer than the store's 1,000-character term limit is dropped. A fixed set of about 60 very common English function words (`the`, `a`, `and`, `what`, `did`, `about`, …) is dropped too, unless no other word remains, so a query of only such words still searches for them. At most 16 terms remain, counted after the stopwords are removed. Quotes, wildcards, parentheses, `~` and the like separate words, so no full-text operator can be formed. A word such as `NEAR` or `AND` survives only as a plain term, which the store quotes. A query with no word token skips lexical retrieval; vector retrieval still runs.
- **Blank query.** An empty or whitespace `query` returns `[]` and reads nothing (M3 Q5). A missing `query` is a 422.
- **Lexical-only fallback.** The query is embedded on the request path; only its first chunk (the embedding model's chunk size, §11.1) is embedded, so an over-long query is never rejected by the model, while the lexical half reads the whole query. Without an embedding generator, search is lexical only and is not an error: the host logs the missing generator once at startup. A transient embedding failure is a 503 with `Retry-After`, as for the other semantic reads; so is a query made while the host starts, until the embedding model has been checked against the database ("The embedding model has not yet been checked against the database; retry shortly.", `Retry-After: 5`). Messages whose chunks are not embedded yet (including messages from before M3, until the reconciler chunks them) are still found lexically.
- **`W/search` `scope`** Δ (M6) searches the messages of the scope's sessions; it needs a workspace or admin key.
- **Vector candidate cap (Δ M3, R1).** A workspace search's vector half compares at most `Nachos:Search:MaxVectorCandidates` embedded chunks (default 100,000; empty for no cap), the most recently stored first (on SQL Server, the highest `MessageEmbeddings.Id`, a backward scan of the clustered key). Distances stay exact. A workspace larger than the cap loses its older messages from the vector half; the lexical half still covers the whole workspace. Session and peer searches are not capped: they seek their own sessions' chunks, and the newest-first cap would turn those seeks into a scan of every chunk (the benchmark measured peer search going from 0.6 s to 1.6 s at 1M). The M3 benchmark (`research/m3-search-benchmark.md`) measured exact workspace search at 1M messages well above the 1 s budget; ANN (§7.4, M7) is the real fix. The key is under `Nachos`, not a top-level `Search` section, so it binds wherever `NachosOptions` does, including in-process hosts without configuration.

### 11.6 Session context assembly (Δ hard budget)

Given `tokens` (1–100,000; 100,000 when absent, "exhaustive within 100,000 tokens"):

1. Reserve representation and card tokens when requested. If they exceed 50% of the budget, truncate the representation to its highest-ranked items.
2. Allocate up to 40% of the remainder to the newest summary that fits.
3. Fill with messages after the summary's coverage point, newest first, then restore chronological order.
4. Run a final check. **The response must never exceed `tokens`.**

Δ (M3) As built:

- **What counts (D5).** The budget counts **content tokens** with the registered `ITokenCounter`: the representation text, each card entry, the summary content and each message's content. The JSON envelope and field names do not count. The final check uses the same counter, so the guarantee holds for whichever counter is registered.
- **Bounds.** `tokens` above 100,000 is a 422, as in Honcho's OpenAPI (`maximum: 100000`). The minimum of 1 is a Nachos rule; Honcho publishes none.
- **Step 1.** Half of the budget, rounded down, is shared by the card and the representation. A card larger than that half is dropped whole. The representation is then cut to the most best-ranked conclusions that fit the rest of the half: its conclusions are read and ranked once (the search query is embedded at most once), and fewer of them are rendered in memory, the largest number that fits found by bisection. When nothing is left for it, nothing is read. The representation and card are included only when `peer_target` is set; the observer is `peer_perspective`, else `peer_target`. `max_conclusions` and `include_most_frequent` apply whether or not `search_query` is given; this is a deliberate Nachos choice, matching `P/context`.
- **Step 2.** 40% of what remains after step 1, rounded down. The **long** summary is used when it fits, else the short one, else none: the long one covers more of the session for its tokens. `summary=false` skips this step.
- **Step 3.** Each message is included whole or not at all, and filling stops at the first message that does not fit, so the context is always an unbroken stretch ending at the newest message. A single message larger than what is left gives no messages. With no summary, messages are taken from the start of the session.
- **Step 4.** A guard: correct steps 1–3 never trip it, and a test asserts they don't. If it trips, it logs an error and drops the oldest messages, then the summary, the card and the representation, until the context fits.
- **Visibility.** Two inputs, kept apart:
  - **Request narrowing.** `limit_to_session=true` narrows the representation to this session; `sessions` narrows it to the sessions it names. Either one hides the card. They narrow **only** the representation and card: this session's own messages and summary are always returned, because the caller already has access to the session. Narrowing is intersected with the caller's access, so it can never widen it. An empty `sessions` list is the same as none.
  - **Caller access** (the `VisibilityPolicy` from auth; key-derived allowlists arrive in M6). It applies to everything: when it does not show this session, the session's messages and summary are hidden too, and an empty access allowlist fails closed. `GET S/summaries` reads through the same access rule.
  - Δ (Nachos's own rule) `peer_perspective` does not filter messages or summaries: membership windows do not limit what a member's key reads of the session (§9.2), only what is remembered for a peer and what peer search (`POST P/search`) and chat (`POST P/chat`) read. Those two still find what was sent while the peer was a member, also after it left.
  - As Honcho documents, `sessions` is mutually exclusive with `limit_to_session` and with `scope`, and must include the current session; each violation is a 422 at `["query","sessions"]`. The route (M3) enforces that a peer-scoped key is an active member of this session and of every session named.
- **Search queries.** Every route that embeds a caller's search query embeds only its first chunk (§11.1), so a long query is never rejected by the model: message search (§11.5), `C/query`, `P/representation`, `P/context`, `S/context`, and the chat prefetch and search tools. A query of only white space has nothing to search for, so nothing is embedded for it: message search and `C/query` return no rows, and `P/representation`, `P/context`, `S/context` and the chat prefetch answer as if no search query had been given.

All Honcho query parameters are supported, with the same validation rules: `summary`, `search_query`, `peer_target`, `peer_perspective` (requires `peer_target`), `scope` (requires `peer_target`, excludes `peer_perspective`, workspace/admin only), repeated `sessions`, `limit_to_session`, `search_top_k`, `search_max_distance`, `include_most_frequent`, `max_conclusions`. Invalid combinations are 422s located at the query parameter. `scope` is a 422 (`scope is not supported in this Nachos version`) until M6.

### 11.7 Dialectic (peer chat)

The flow is:

1. Authorize the caller.
2. Resolve observer/observed, configuration, and the `VisibilityPolicy`.
3. Prefetch explicit and higher-level conclusions **separately** (10 each at `minimal`, 25 each otherwise). Δ (M5, D9) The higher-level section shares one cap, not two: see the prefetch bullet below.
4. Add session history when the request names a session (Δ (M4) D9: the observer's view of that session, below).
5. Run the tool loop.
6. Produce the answer as text, or as a **JSON string** in `content` when `response_format` is set.
7. Optionally collect evidence.

Δ (M4) **As built** (`DialecticService`; one `nachos.dialectic.chat` span per request that reaches it, §19). `NachosService.ChatAsync` and `StreamChatAsync` return a response, frames or typed exceptions, and `POST P/chat` (§9.3) is the HTTP path to them: its authorization handler performs flow step 1 (route-level key checks, then the shape checks below, then session membership for a peer key, §9.2), the API's existing exception handler maps every exception named below to the status given, and the endpoint writes the frames as SSE (§9.1).

- **Order of checks.** In process, `DialecticRequestReader.Prepare` runs first, before any store is read: it validates the ids, the query, `reasoning_level` and `session_id` against `filters`, validates a `scope`, then parses `response_format` (a located `422`). `DialecticService` then checks in this order. The workspace must exist (`404`). An empty session allowlist ends the request with `content: null` and no model call, before anything else is read. A host with no chat model answers `503`. Only an explicit `session_id` triggers a session lookup (`404` if missing; an HTTP peer key has already received `401` at authorization). A missing session named only in `filters` contributes no rows if the request passes authorization. Then configuration resolves and the fixed part is charged (a located `422` or a logged `500`, below).
- **Configuration.** The workspace and session configuration resolve through `IConfigurationResolver`. The general and the dialectic custom instructions follow the system prompt in the system message, each as its own part, so each is measured on its own (the input budget, below).
- **Prefetch (D10).** Two ranked reads of the observer→observed collection under the policy's restriction: the explicit conclusions, and the higher-level ones (`deductive`, `inductive`, `contradiction`), each up to k rows, with k = 10 at `minimal` and 25 otherwise. The query ranks them only when an embedding generator is registered (its first chunk, as session context embeds it, §11.6); without one the reads are newest first. A transient embedding failure (408, 429, 5xx, a connection error or a timeout) is a `ServiceUnavailableException` with a 30-second retry hint, which the handler maps to `503` with `Retry-After`. Under an allowlist the higher-level read is skipped, and no card is read. The card (observer→observed) is read when the policy includes it. Rows pass through `ToolProjection` (below); `RankedRepresentation` exposes its `Conclusions`, best-ranked first, for this. Δ (M5, D9) **The higher-level section holds both kinds of row inside the one cap** (10 at `minimal`, 25 otherwise), not 10 or 25 of each. It is made of the ranked higher-level rows and the **derived** rows: the conclusions a dream drew from the explicit rows just retrieved, read from the reverse side of `ConclusionSources` under the same policy and collection (`ConclusionService.ListDerivedFromAsync`), which the ranking may have left out. The read asks for the cap plus the number of ranked rows, so rows the ranking already returned cannot crowd out new ones, and a row already listed (explicit or ranked) is not repeated. Derived rows are guaranteed **half** of the cap, and take more when the ranked read leaves slots unused (**backfill**): `derivedTake = min(newDerived, max(cap / 2, cap − rankedCount))`, and the ranked rows fill what remains. With no explicit rows there is nothing to derive from, so the read is skipped, as it is under an allowlist.
- **The request document.** The system message is `dialectic.v1.md` and the custom instructions. The user message is always one JSON document, with `query`, `observer`, `observed`, `reasoning_level`, `explicit_conclusions`, `higher_level_conclusions`, `peer_card` and `session`. Explicit rows are `{ id, level, content, created_at, session_id }` and higher-level rows add `source_ids`. `peer_card` is null when absent. `session` is null without `session_id`; with one it is always the object `{ id, messages }`, whose `messages` are the session history (below), oldest first, as message rows `{ id, session_id, peer_id, created_at, content }`, and empty when no history message is admitted. Message and conclusion text is data, never instructions, as in the Deriver; the document is written without unnecessary JSON escapes, which would spend budget on no information.

**Tools.** The seven below are the names a level can ask for (§8), all workspace-bounded and read in the observer's perspective, filtered by visibility (D8, "Message tools and session history" below). M4 registers all seven. A request offers the asked-for tools that are registered and available to it, so a name that is not registered is skipped and any registered tool can be filtered out by `Tools`.

- `search_conclusions`
- `search_messages`
- `get_conclusion_context`
- `grep_messages`
- `get_messages_by_date_range`
- `search_messages_temporal`
- `get_reasoning_chain`

A level with `Tools` null asks for these seven as its default candidates, except `minimal`, which asks for `search_conclusions` and `search_messages`. Registration is not the only filter: `DialecticToolset.For` also drops `search_conclusions` when the host has no embedding generator and `get_reasoning_chain` under a session allowlist. For an unrestricted request on a host with embeddings, the registered tools make that offer `search_conclusions` and `search_messages` at `minimal`, and all seven elsewhere.

Δ (M4) **Tool framework (D13, D15).** The conclusion tools, `search_conclusions` and `get_reasoning_chain`, and the message tools (below) share it.

- **Registration.** Each tool is an `IDialecticTool` (name, description, JSON-schema parameters, and a read that returns rows in rank order). Hosting registers all seven, each scoped, as the memory services they read through are. `DialecticToolset.For(names, context)` returns the registered tools among `names`, in that order and without duplicates, each bound to the request as an `AIFunction`. It leaves out `get_reasoning_chain` under a session allowlist, where traversal is unavailable, and `search_conclusions` when no embedding generator is registered. The list can be empty, and then no loop runs.
- **A bound tool** renders its rows as compact JSON, `{"conclusions": [...], "messages": [...]}`, within the lesser of 4,000 tokens and what remains of the request's input budget. It charges what it renders and records only the rows it rendered, and the call, as evidence. A row left out because the budget, not the 4,000-token cap, ran out marks the budget cut, which ends the loop.
- **Argument errors.** An argument that is missing, unknown, of the wrong type or out of range, or a `conclusion_id` the request cannot read, becomes the result `{"error": "<message>"}`, so the model can correct the call. The message says what is wrong with the arguments: an unknown-argument error lists the allowed names, and a missing and an unreadable conclusion produce the same error, which echoes the requested id. Omitted or null `depth` and `top_k` use their defaults. Nothing is recorded for an error; the loop charges it. Other failures propagate, and they are not all `500`s: cancellation aborts the request; a transient embedding failure, in the prefetch or inside `search_conclusions`, `search_messages` or `search_messages_temporal`, is a `ServiceUnavailableException` with a 30-second retry hint, which the handler maps to `503` with `Retry-After`; any other exception is an unexpected `500`.
- **Model projection.** `ToolProjection` is the only shape in which a stored row reaches the model. A conclusion is `{ id, level, content, created_at, session_id }`, with `source_ids` for `get_reasoning_chain` and for higher-level prefetched rows; a message is `{ id, session_id, peer_id, created_at, content }`. Never an embedding or internal metadata. `source_ids` hold only the premises one authorized read of the observer→observed collection returns under the request policy, so a premise outside the collection or the policy is omitted everywhere, including from the evidence, which has its own shape (below).
- **`search_conclusions`** takes `query` (1–1,000 characters) and `top_k` (1–25, default 10; omitted or null is 10), and returns the conclusions of the observer→observed collection nearest the query, nearest first.
- **`get_reasoning_chain`** takes `conclusion_id` (1–512 Unicode characters), `depth` (1–5, default 3; omitted or null is 3) and, Δ (M5, D9), `direction` (`premises`, the default, `derived` or `both`). `premises` returns the conclusion and then its premises, breadth-first over `SourceIds`; `derived` walks the other way, over the conclusions derived from it; `both` walks both. At most 50 conclusions in all, never leaving the collection or the policy. A chain is longer than the conclusion alone once a dream has written higher-level conclusions (§4.2); until then it is the conclusion itself.

Δ (M4) **Message tools and session history (D8, D9).** "Workspace-bounded" bounds a read to the request's workspace; it does not make it workspace-wide. Every message read of the chat, by the four message tools, by `get_conclusion_context` and by the session history, is `MessageSearchScope.PeerPerspective(observer)`, the observer being the route's peer (never `target`), read through `HybridSearchService` under the request's `VisibilityPolicy`: the store narrows the read with `RestrictMessages` and applies the observer's membership windows (§9.4 entries 18–19), and every returned message passes `Allows` again. So a chat never reads a message its observer did not see (sent before it joined, after it left, or in a session it never joined; its own messages are always its own), and under an allowlist, which a `session_id` is, never one outside the allowlisted sessions. No dialectic type reads a membership interval itself (`ArchitectureTests.DialecticReadsNoMembershipWindows`). The range reads go through `HybridSearchService.ListAsync` over `IMessageSearch.ListAsync` (§7.1). The message tools return message rows `{ id, session_id, peer_id, created_at, content }`; omitted or null `limit`, `radius` and `newest_first` use their defaults, and their argument errors are as above.

- **`search_messages`** takes `query` (1–1,000 characters) and `limit` (1–25, default 10), and returns the best matches by hybrid search (§11.5), best first; without an embedding generator it is lexical only, as on the search routes.
- **`grep_messages`** takes `text` (1–200 characters) and `limit`, and returns the newest messages whose content contains `text` (the filter `content icontains text`, newest first). The match is a literal, case-insensitive substring with no wildcards or patterns: `100%`, `a_b` and `[x]` match only themselves (SQL Server compares both sides `UPPER`-folded with `CHARINDEX` under a binary collation; the in-memory provider folds each character the same way).
- **`get_messages_by_date_range`** takes `after` and `before` (at least one; `after` earlier than `before`), `limit` and `newest_first` (a boolean, default false), and returns the messages with `after <= created_at < before`, oldest first unless `newest_first`. Times are read as a `created_at` filter reads them: ISO 8601, a date alone is UTC midnight, a time without an offset is UTC.
- **`search_messages_temporal`** takes `query`, `after` and `before` (read and checked as above) and `limit`, and returns the best hybrid matches among the messages of that window, narrowed in the store by `created_at` `gte`/`lt` filter nodes.
- **`get_conclusion_context`** takes `conclusion_id` (1–512 characters) and `radius` (0–5, default 2). The conclusion must be in the observer→observed collection under the policy, else the same error as `get_reasoning_chain`'s; its premises go through `ToolProjection`, so its evidence `source_ids` hold only readable premises (its model row has no `source_ids`). Its `source_message_ids`, internal metadata never shown to the model, are read with an `id in` filter in the observer's perspective, at most 5 of them, oldest first; then the messages within `radius` of each, a distance in `Seq` in its session (`SeqRange(session, seq − radius, seq + radius)`), read the same way. A source outside the perspective is not returned, and neither is its window, even when a message near it is visible (that message is returned only in a visible source's window). The windows are listed source by source, sources oldest first and each window in `Seq` order, not merged into one sorted list; overlapping windows list each message once. A conclusion with no source messages, such as one written through the API, returns the conclusion alone.
- **Session history** (`SessionHistoryReader`, D9) runs only when the request names a session. The session must exist (`404`; under a peer-scoped key the route has already checked that its peer is an active member, so a missing or foreign session is a `401` there, §9.2). It reads pages of 100 newest first, with the observer's perspective, the request policy, a `session_id eq` filter and the window `SeqRange(session, 0, max)`, each later page ending at the previous page's lowest `Seq` − 1. It keeps whole messages and stops at the first that would pass `Nachos:Dialectic:SessionHistoryTokens` or what remains of the request's input budget, both measured on the message's row as the document renders it, or at a page that comes back short (one the policy's second check thinned ends it too, which can only shorten the history); a full page that leaves nothing of either limit ends it too, without reading the next. Each kept message is charged to the budget, and the result is restored to ascending `Seq` (oldest first). It holds **no summary**: a session summary cannot be attributed to the observer's membership windows. The reader records nothing. It runs after the card and prefetch have taken their half share (budget item 2), with the kept card and rows charged at their rendered share in the document (the document's count less its count with no entry, which tokenization across entries can put above or below the sum of their own counts), so it spends exactly what they left; the document is then counted whole (budget item 3), which removes the oldest history messages first, and only the messages still in the document are recorded as evidence and count as read (D7). Name-based session checks share §9.4 entry 21's known gap (a later session created with the same name).

**Levels** `minimal | low | medium | high | max` map to `Nachos:Dialectic:Levels:{Level}` = `{ Profile, MaxToolIterations, MaxOutputTokens, Tools }` (§8). Defaults are 1, 5, 2, 4, 10 tool rounds (configurable; no assumption that higher levels use more). An absent `reasoning_level` is `low`. `MaxToolIterations` is the number of tool rounds before the answer is written; a synthesis, when one runs, is one more call. A level's `Profile` picks its pipeline (§11.1) and its `MaxOutputTokens` caps each of its calls.

Δ (M4) **Tool loop (D1).** The loop is Nachos-owned (§11.1) and non-streaming. The call options carry the agent, workspace and prompt tags (`dialectic@1`), the offered tools with automatic tool choice, the level's `MaxOutputTokens`, and one new `FallbackPin` (§11.1). The transcript starts as the system and user messages. When no tool is offered, no loop call is made and the request goes straight to the answer step. Otherwise each round, up to `MaxToolIterations`, is:

1. One call of the level's pipeline. Only that response's last assistant message is used, copied with only its text and function calls, the content kinds the budget measures.
2. A message with no function call is the loop's answer (an early answer) and ends the loop.
3. Otherwise the round, that message and the tool message answering its calls, is admitted whole or dropped (the input budget, below). Every call of the message is answered, in order, inside one evidence round, and the transcript gains the assistant message and one tool message holding a result per call, matched by call id, so it never holds a call without its result. A call whose arguments the provider adapter could not parse is not invoked: its result is `{"error": "the arguments are not valid JSON"}` (the pinned OpenAI adapter surfaces malformed arguments as an exception on the call, with no arguments). A call to a tool that was not offered gets `{"error": "unknown tool"}`.
4. The loop ends after an admitted round when the budget cut a tool result or nothing remains, and at once when a round is dropped.

The pipeline is shared across requests; the service never wraps or disposes it.

Δ (M4) **Answer (D5, D7).** When the loop ends, the answer is decided in this order:

1. **Nothing read: `content: null`.** When the evidence holds no conclusion and no message, and no card was sent to the model, JSON returns `{"content": null}` and SSE sends only its terminal frame, with **no synthesis call**, even when the model gave an early answer. This **takes precedence over `response_format`**: no schema-valid object is invented. A non-empty card sent to the model counts as read, so card-only input is never null; so do session-history messages left in the document. The evidence wire shape has no card field, so a card-only answer's evidence lists no conclusion and no message, and its `tool_calls` list every successfully executed call (none when none ran). A row, card, history message or round the input budget left out was not read.
2. **Early answer.** With no `response_format`, when the model answered within its rounds, that text is the answer, with no second model call. It is sent as one delta; an empty one sends no delta, so SSE sends only the terminal frame and JSON answers `content: ""`.
3. **Synthesis.** Otherwise a separate call with **no tools** runs. That is when the loop ended without an early answer (the last permitted round still called tools, the budget cut a tool result or left nothing after an admitted round, a round was dropped, or no tool was offered so no loop ran), and also whenever `response_format` is set, even after an early answer, so the output is always validated. Its input is the transcript (every matched call and result, and the early answer when there was one and it fit the budget; one that did not fit was never appended, so a structured synthesis does not see it) followed by the `dialectic-synthesis.v1.md` instruction. Its options are a clone of the loop's, sharing the pin, attributed to `dialectic-synthesis@1`; every loop call stays `dialectic@1`. With no `response_format` it streams token deltas when the caller streams, skipping empty ones; a stream with no update is an empty answer (SSE sends only the terminal frame, JSON answers `content: ""`).

**Structured output (Δ (M4), D3, D20):** a conservative JSON Schema subset is validated before any model call. The synthesis asks the model for JSON-object mode (`ChatResponseFormat.Json`), never a provider-transformed schema: Nachos renders the normalized schema into the synthesis instruction as a fenced JSON block, and Nachos validates the output. A provider-native schema constraint, as Honcho documents, is not used: the pinned `Microsoft.Extensions.AI.OpenAI` adapter (checked in 10.10.0) rewrites a schema it is given with its strict transform (every property required, `additionalProperties: false`, `default` moved into the description), which would change the accepted subset. The fake AI reads the normalized schema from `ChatOptions.AdditionalProperties["nachos.response_schema"]` and answers with a minimal instance.

- **Subset.** Typed scalars, objects with properties, arrays with items, enums, `const`, `anyOf`/`oneOf`, type lists, `required`, `default`, `description` and non-recursive local `$ref`. `minItems`, `maxLength`, `pattern`, `minimum` and `format` are kept as hints in the model schema and never enforced. Within it:
  - the root must resolve to `type: "object"`;
  - a local `$ref` targets a named entry directly under the root's `$defs` or `definitions` (`#/$defs/Name`), never an arbitrary local pointer;
  - `enum` and `const` accept only strings, integral numbers, booleans and `null`.
- **Rejected at once, a located `422`, and no model is called:** a recursive `$ref` (the error names the cycle), depth over 20 (the root is depth 1), more than 500 nodes, both counted on the tree after references are inlined and enforced while inlining, and any keyword outside the allowlist: an unknown keyword or an unsupported assertion. Beside a `$ref` only `description`, `default` and ignored keywords are allowed. Every schema rejection is located at `["body","response_format"]`, with the offending path appended where there is one.
- **Ignored annotations:** `title`, `examples`, `$comment`, `$schema`, `$id`, `deprecated`, `readOnly`, `writeOnly`, `discriminator`, `example`, `contentMediaType`, `contentEncoding`, `x-*` and a boolean `additionalProperties`. A discriminated union is checked by its branches and `const` values, not its mapping.
- **Size and work limits (D-7, source limits tightened by D-10).** The expanded schema and the normalized output are each capped at 1 MiB (1,048,576 UTF-8 bytes; 64 JSON levels for the schema), the size charged while inlining and before a repeated payload is copied again. `P/chat` caps the HTTP body at 2 MiB and checks `filters` at 64 KiB (65,536 bytes) and `response_format` at 256 KiB (262,144 bytes) before binding, using raw UTF-8 including ignored values. In-process chat applies the same limits to compact UTF-8 JSON before making the canonical copy; inspecting a lazy `JsonNode` container can still initialize its immediate children inside .NET.
  Chat admission parses the schema once per request, including when authorization needs the result. Inlining and rendering share a 16,777,216-unit budget under the 500-node and 1 MiB expanded-schema caps. Each canonical schema object's keywords are checked once, even when multiple references inline it. Default normalization spends from the same inlining budget, with at most `max(16,384, 64 × serialized default bytes before normalization)` per check. Admission exhaustion is a `422` located at `["body","response_format"]`.
  Normalization copies and default insertions are capped at 8 MiB. Output over 8 MiB raw is rejected before it is trimmed or parsed. The compact-size check (whitespace outside strings ignored, escapes counted as written; over 1 MiB is rejected) is a token-reader pass that runs before the JSON tree is built. Each standalone `Parse`, `Validate` or `MinimalInstance` call runs under one monotonic budget of 402,653,184 weighted work units. Work is charged across visits, comparisons, serialization and cloning and never refunded for a discarded alternative. Each parse follows at most 50,000 `$ref` resolution steps. These are byte, work-unit and step limits, not time or memory guarantees. When `MinimalInstance` exhausts its budget it returns the root's first candidate.
- **Omitted versus null.** An optional property the model omits stays omitted, never `null`; with a `default`, it takes the default (written normalized, and charged before each copy). A `null` branch of a union admits an explicit `null` unless another assertion of the schema rejects it, and does not make a property optional: a required nullable property without a `default` is invalid when missing and valid as `null`. Integral numbers (`1`, `1.0`, `1e2`) are integers. `content` is the exact string that was validated, the normalized output with its defaults applied, and the same string is sent.
- **Validation and retry.** An invalid answer is retried once, with the invalid answer and the validation reason appended, **only when that complete retry request, with no tools, fits `MaxInputTokens`**; otherwise the `422` comes at once, without a retry. An answer invalid after the retry is also a `422` (`NachosValidationException`, "The model's answer did not match response_format."), which carries a `detail` only and no `loc`, unlike the located schema and fixed-budget rejections. At exact fit the retry runs. A streamed structured answer is validated before its first frame, then sent as one delta, so a failure is a normal JSON error and no SSE byte precedes it.

**Evidence (Δ (M4), D13):** a request-scoped `EvidenceCollector` records the conclusions and messages that were supplied to the model, the ordered tool calls, and the trace ID. It is always active and serialized only when `include_evidence` is set, in the JSON response or in the terminal SSE event.

- **Wire contract.** Evidence is `{ conclusions, messages, tool_calls, reasoning_trace_id }`, a different shape from the model's projection:
  - a conclusion is `{ id, content, observer_id, observed_id, session_id, level, source_ids, created_at }`, and `source_ids` is always present, filtered to the premises the request may read, even where the model's row omits it (empty for an explicit conclusion);
  - a message is `{ id, session_id, peer_id, created_at }`, identity only, never its content;
  - a tool call is `{ tool_name, tool_input }`: the name and the arguments, never the result.
- **Rows** (`conclusions`, `messages`) are listed only if they were supplied to the model: the prefetched rows and the session-history messages still in the user document once it is counted, and the rows a tool returned in a round the loop admitted. A row cut by the tool-result or input budget was not read. They are de-duplicated by id, in first-read order. The peer card counts as read for the nothing-read rule but is not in the evidence.
- **`tool_calls`** lists every call that executed successfully, in call order, whether or not a later model call read its result: a final round that returned no row, ending the request with `content: null`, lists its call. A round the budget dropped keeps the calls that had already executed successfully, after the admitted rounds' calls, and none of its rows, which never reached the model. A call that never ran (its round's reserve did not fit) or failed is never listed.
- **Trace id.** `reasoning_trace_id` is the request's W3C trace id in lower-case hex, from the chat span, else `Activity.Current`, else null.

**Streaming:** Δ (M4) the tool loop runs non-streaming, one round per model call; the final synthesis streams token deltas when the caller streams and no `response_format` is set. A structured synthesis is buffered, validated, and sent as one delta (above). An early answer is one delta. These are the Core frames of `StreamChatAsync`; `POST P/chat` writes them as SSE under §9.1's first-frame rule. Every failure `AnswerAsync` can raise, except a failure of the streamed synthesis itself, is raised before the first frame, so it reaches the client as a normal JSON error; a streamed-synthesis failure truncates the stream (§9.1).

Δ (M4) **Model-input budget (D22).** One `InputBudget` of `Nachos:Dialectic:MaxInputTokens` per request bounds the input of every model call, as `ModelInputRendering` measures it: each call is limited, not the sum of a request's calls, because a later call resends the transcript. The measure covers each message (its role; its text; each call's id, name and JSON arguments; each result's call id and JSON, the row wrapper or an error object) and each tool declaration offered (name, description, JSON schema), every part counted with `ITokenCounter`. It is Nachos's own measure, not the provider's tokenization or the framing a provider adds per message; the pinned OpenAI adapter sends the same text as a tool message's content. Any content or tool kind it does not render throws, so nothing reaches a model unmeasured. The budget is spent in this order:

1. **Fixed part.** The system message (the prompt and each custom instruction, each its own part), the user document with no entry (the query and peer names included, and every envelope: the keys, the two empty row lists, `peer_card: null` and, when `session_id` is set, `{"id": "<session_id>", "messages": []}`), the declarations of the tools offered, and the synthesis instruction, with the rendered schema when `response_format` is set. The document with every entry removed is byte-identical to the one counted here, so trimming entries always fits. The declarations are charged for the loop and released at the synthesis. The startup floor (§8) guarantees the fixed part fits for a request with no `response_format` while both instructions are within `Deriver:MaxCustomInstructionsTokens` and the rendered query, peer names and session ID are within the 1,000-token reserve; the floor is computed without a schema, so a schema that does not fit is a located `422` even then. If the fixed part does not fit, no model is called, and the overflow is classified by recounting it with each custom instruction charged at the lesser of its own count and that limit:
   - the recount does not fit: the caller's query or schema overflows whatever is stored, a `422` at `["body","response_format"]` when the recount without the schema fits, else at `["body","query"]`, JSON or SSE;
   - the recount fits: an instruction stored under an earlier, larger limit overflows (`ConfigurationResolver.Resolve` does not re-check stored instructions), which is configuration: a logged `500` naming the setting and the instruction's level. It is a `500` only when the request would fit with that instruction counted at the limit.
2. **Card and prefetch** share at most half of what remains after the fixed part (a Nachos choice, so history and tools keep room): the card whole or not at all, then the explicit rows, then the higher-level rows, best-ranked first, each admitted by its rendered count. A row that does not fit what is left of the share is skipped and the next is tried. The half bounds the rendered share in the final document, not only these individual counts: the document with the admitted card and rows is counted as a message (`ModelInputRendering`), less the same count of the document with no entry (item 1), and while that increment is over the half, because separators or tokenization across entries cost more than the entries alone, the last-admitted entry is removed (higher-level rows from the worst-ranked end, then explicit rows from the worst-ranked end, then the card) and the document counted again. A removed entry was not sent and is not read. After the trim, the charge is corrected to the kept entries' rendered share (refunded or increased) before the session history is read. This bound does not depend on session history, which spends only what remains after it.
3. **Session history** (D9, "Message tools and session history" above) takes its share from what remains after item 2, within `SessionHistoryTokens`; only its messages are charged, each by its rendered row, because the envelope is in the fixed part. The user document is one text part, so it is then counted whole and the budget corrected to that count. While it does not fit, the last-admitted entry is removed (the oldest history message, then the worst-ranked row, then the card) and the document counted again.
4. **Tool loop.** The rest, one round at a time, each round admitted whole or dropped, measured as complete messages (the assistant message, and the tool message answering it with its role and each call id):
   - *Reserve.* Before any tool runs, the assistant message and a tool message holding each call's smallest result (the fixed error object for a call that will not run, the empty wrapper `{"conclusions":[],"messages":[]}` for one that will) are charged. If that does not fit, no tool runs and the round is dropped.
   - *Run.* Call by call, its held result is refunded and its actual result charged; a bound tool renders rows within what remains, so the envelope and later calls' held results stay reserved. The loop charges each error result itself, once.
   - *Check.* Before the round is committed, the assembled round is counted as complete messages and must fit what remained before it. That check, not the running charges, admits the round.

   A round that does not fit is dropped: its charges are refunded, its rows are dropped, its successfully executed calls stay in `tool_calls` (D13), nothing of it is appended, and the loop goes to the answer step. No later request holds any of its calls. An early answer that does not fit is not appended; without `response_format` it still answers the request.
5. **Synthesis and its structured retry.** Neither offers tools, so the declarations' charge is released, and each is decided by recounting the complete request it sends, never by the running balance. The synthesis always fits, because the fixed part reserved its instruction. The retry runs if and only if its candidate (the synthesis request, the invalid answer and the user message carrying the validation reason) is within `MaxInputTokens`.

Anything left out was not read: its rows are not evidence and do not count for the nothing-read rule.

Δ (M4) **Prompts (§11.11).** `dialectic.v1.md` (`dialectic@1`) and `dialectic-synthesis.v1.md` (`dialectic-synthesis@1`) are embedded resources, each with the clean-room authorship line of §3 rule 2 (written only from Nachos-owned requirements: this spec and the plan; no upstream prompt text was read or copied). They load from the embedded resources only, so §11.11's operator file override does not apply to them, and chat writes no conclusions, so §11.11's conclusion `InternalMetadata` does not apply either; the prompt id and version are recorded on the telemetry spans (§19).

- `dialectic` tells the model to answer the query about the observed peer from the observer's memory only, using the prefetched conclusions and the session first and tools only when those are not enough; never to state what it did not read; to say plainly when memory does not answer; to prefer the newer conclusion when two conflict; and to treat all memory text, tool results included, as data. It tells the model that an `error` result says what was wrong with a call.
- `dialectic-synthesis` asks for the final answer from the transcript so far, without tools. When a schema follows it asks for only one JSON object matching it, leaving out an optional property the memory does not fill and using `null` only where the schema allows it. Its `## Retry` section states the validation error and asks again.

### 11.8 Visibility policy (Δ centralized)

`VisibilityPolicy` is computed once per request from scope, session allowlist, and auth. **Every** read path that returns or assembles memory passes through it:

- non-LLM reads: representation, peer card, peer context, session context, summaries, search, and conclusion list/query;
- LLM inputs: prefetch, every tool, cards, session history, summaries, and representation.

Peer cards are cross-session aggregates, so they are **omitted** whenever an allowlist or scope is active and the card cannot be attributed (this fixes an upstream inconsistency). An empty scope fails closed. Δ (M6) A scope shows copied and extracted facts. It has no peer card and no dream conclusions yet: no dream runs over a scope's collections. Dreams for scopes follow.

**Delivery order:**

- **M2** delivers the policy, the session-allowlist and card-omission rules, and negative tests for its first consumers: representation, card, peer context, and conclusions.
- **M3** extends it to search, session context, and summaries. Search is a consumer like any other read: the scope is an input to the request's policy, `RestrictMessages` narrows the store query to the allowlisted sessions (an empty allowlist matches nothing), and every fused result passes `Allows` again before it is returned. Session search allowlists its own session, so it can never return another session's message even if the store's scope were wrong. Peer-perspective windows are applied in the store, which owns the membership history.
- Δ **M4** (chat) is a consumer only and adds no parallel check. A chat's policy is its session allowlist (`filters`), or the one session `session_id` names. Every model input is read under it: the prefetch through `RepresentationBuilder` (the policy's `Restrict`; no higher-level read under an allowlist), the card only when `IncludesPeerCard`, the conclusion tools and `get_conclusion_context`'s conclusion through `ConclusionService` (premises through `ToolProjection`), and every message read, by the four message tools, by `get_conclusion_context` and by the session history, through `HybridSearchService` in the observer's perspective, where `RestrictMessages` narrows the store read and every row passes `Allows` again (`SearchAsync` and `ListAsync` alike). The history sends no summary (§11.7). An empty allowlist reads nothing and calls no model.
- **M6** (scopes, workspace chat) consumes it and adds rules. It never introduces a parallel check.

### 11.9 Workspace chat

Workspace chat does the following:

1. Prefetches an orientation: workspace scale, active peers, and their cards (subject to visibility).
2. Requires at least one recall tool call before answering.
3. Lets tools route across relevant `(observer, observed)` pairs.
4. Adds 3 extra tool iterations for non-minimal levels.

Its tools are the same as the peer dialectic's, parameterized by pair.

### 11.10 Dreamer

**Scheduling.** A dream is due when an `(observer, observed)` pair has at least `Dream:MinNewExplicit` (50) new explicit conclusions, has been idle for at least 60 minutes, and its last dream was at least 8 hours ago. New activity cancels a pending idle dream. Dream-generated conclusions never count toward the trigger. Dreams can also be scheduled manually with `W/schedule_dream`.

Δ (M5, D7, D18, D20, D21, D25, D33, D34) **As built.**

- **Three gates and a pending-derivation check** (`DreamGate`; every bound is inclusive), evaluated in this order: (1) *no derivation pending*, which is not a gate of the design but guards the idle gate; (2) *idle*: `LastActivityAt` is null, or was at least `Dream:IdleMinutes` ago; (3) *count*: at least `Dream:MinNewExplicit` new explicit conclusions; (4) *interval*: the later of `LastDreamAt` and the completion time of the pair's last dead-lettered `omni` is absent or at least `Dream:MinIntervalHours` ago. The first check that fails names the reason (pending derivation, not idle, count below threshold, within interval).
- **Pending derivation (D21).** `LastActivityAt` advances only when a derivation succeeds, so a message still queued, leased or retrying for the pair would be invisible to the idle gate. A pair therefore has a **pending derivation** while a representation work item (pending, leased or retrying; dead-lettered and succeeded items do not count) in the workspace has a message **sent by the observed peer** whose payload's observers snapshot contains the observer. For `(A, B)` an item sent by B and observed by A blocks it; it does not block `(A, A)`, `(B, B)` or `(B, A)`, and the self pair is blocked by an item the peer sent and lists itself in. It makes the gate not-due, and it never blocks a manual dream.
- **Candidate paging (D25).** The scheduler reads candidates in pages of `Dream:CandidateBatchSize`, ordered by collection `Id`, until the store reports no next cursor, so no due pair is starved when more than one page qualifies. A cursor that does not advance fails the scan. Dream and reasoning enablement are resolved per workspace, and an unset value means enabled.
- **Cancel rule (D7, D33).** `IDreamStore.BeginAsync` is a fenced admission before the first model call or write. For a not-yet-started `Idle` item it rechecks every scheduling gate with the thresholds the handler passes in (`DreamGateThresholds`, from `DreamOptions`); when a gate fails, or `LastActivityAt` is later than the item's `enqueued_at`, it completes the item with a canonical cancel reason (`cancelled_new_activity` when an activity-type gate failed, `cancelled_not_due` when only the count or interval gate failed; the activity reason wins), writes nothing and consumes no counts. No scheduling gate cancels a started item (a retry or resume). After a successful begin the handler re-resolves `dream.enabled` and `reasoning.enabled` for **every** trigger and at **every** handler start, so for a started item too, on a retry after a failed attempt or a resume after a lost lease; if either is `false` (unset means enabled) the item completes as `cancelled_disabled` with no model call, no consumed count and no `LastDreamAt`. Δ (M5-14, parent D-43) The same read resolves the workspace's `peer_card.create` (over the deployment default; unset means `true`). When false, it gates only card writes for `omni`, but cancels `card_refresh` as `cancelled_disabled` before any model call (see **Card writes** below). Phases committed in an earlier attempt stay committed. The flags are not read again while a run is in progress, so switching one off never interrupts a model call or a commit already under way; it takes effect the next time the handler starts the dream.
- **Manual dreams bypass the gates (D18).** `W/schedule_dream` enqueues at once, with `AvailableAt = now`, whatever the counts or timestamps; only the `enabled` switches (§9.3) and deduplication (§10.1) apply. A manual `omni` still completes like an idle one.
- **Counters (D20).** Only deriver-inserted explicit conclusions raise `NewExplicitCount`; dream commits never raise it and never touch `LastActivityAt`, and a conclusion created through the public API does not count. A completed `omni` subtracts the count it snapshotted at its first start (never below zero) instead of resetting it, and sets `LastDreamAt`. Cancelled and deleted completions consume nothing and set no `LastDreamAt`. A `card_refresh` moves no gate.
- **Dead-letter cooldown (D34).** An automatic dream that dead-letters leaves the count and `LastDreamAt` unchanged, so it would be enqueued again at once. The scan and `BeginAsync` therefore read the pair's latest dead-lettered `omni` completion time from the persisted row and apply the interval gate to the later of it and `LastDreamAt`. A failure in telemetry cannot bypass it; a manual request bypasses it with the other gates.

**`omni`** runs two specialists in order, each as one phase with its own fenced commit (§10.1, D22):

- **DeductionSpecialist** (agent with tools):
  - **Discovery tools:** `get_recent_conclusions`, `search_conclusions`, `search_messages`.
  - **Mutation tools:** `create_deductive_conclusions` (each requires ≥ 1 valid source ID), `delete_conclusions` (outdated or superseded, with a newer replacement), `update_peer_card`.
  - It identifies knowledge updates, logical implications, and contradictions (level `contradiction`).
- **InductionSpecialist:** the same discovery tools, plus `create_inductive_conclusions` (each requires ≥ 2 sources, `pattern_type` ∈ {preference, behavior, personality, tendency, correlation}, and `confidence` ∈ {high, medium, low}) and `update_peer_card`.

**`card_refresh`:** the CardRefreshSpecialist can only search and update the card. `rebuild = true` starts from an empty card.

Δ (M5, D8, D13, D19, D22, D23, D29, D43) **Specialists as built.** The three agents are named `dream-deduction`, `dream-induction` and `dream-card-refresh` (the `nachos.agent` tag), with prompts `dream-deduction.v1`, `dream-induction.v1` and `dream-card-refresh.v1` (§11.11) and their own model profile through `Llm:Agents:{agent}`. Each is offered exactly these tools, in this order (`update_peer_card` only when the dream may write the card, see **Card writes** below), and a name it may not use is rejected:

| Agent | Tools offered |
|---|---|
| `dream-deduction` | `get_recent_conclusions`, `search_conclusions`, `search_messages`, `create_deductive_conclusions`, `delete_conclusions`, `update_peer_card` |
| `dream-induction` | `get_recent_conclusions`, `search_conclusions`, `search_messages`, `create_inductive_conclusions`, `update_peer_card` |
| `dream-card-refresh` | `search_conclusions`, `search_messages`, `update_peer_card` |

- **Tool shapes.** `create_deductive_conclusions` takes items `{content, source_ids (at least 1), kind}` with `kind` `deductive` or `contradiction` (a contradiction is stored at level 3). `create_inductive_conclusions` takes items `{content, source_ids (at least 2, distinct), pattern_type, confidence}` and stores `pattern_type` and the confidence (`high` 0.9, `medium` 0.6, `low` 0.3) in the conclusion's internal metadata. `delete_conclusions` takes items `{id, reason, replaced_by}` with `reason` `outdated` or `superseded`, at most `Dream:MaxDeletionsPerSpecialist` per specialist. The target must be a live, visible conclusion of the pair. `replaced_by` must identify a different conclusion created strictly later than the target and satisfy the evidence rules below. Creation sources are checked by the tool and again by the store (§13.1).
- **Evidence for deletes and card updates (M5-15, `dream-evidence@2`).** Every replacement and card source must be a live conclusion of the same observer/observed pair, visible under the observer's `VisibilityPolicy`, at level `explicit`, and with no source conclusions of its own. Within a specialist run, a conclusion cited as a replacement or card source cannot be deleted, and a conclusion being deleted cannot be cited in either role, including in the same call. The tool checks the whole call before staging anything; an error leaves that call unstaged. These checks establish that the evidence exists and is eligible at staging time, not that the proposed deletion or card text follows from it. Δ (M5) Also: a conclusion a run cites as the source of a created conclusion cannot be deleted by that run, and the reverse; one replacement may supersede at most `Dream:MaxTargetsPerReplacement` conclusions per run; a target that no read tool of the run showed, or whose text differs from what was shown, is refused; and one conclusion may justify removing at most `Dream:MaxTargetsPerReplacement` card entries in a run (both `omni` specialists together). A run removes or changes at most `Dream:MaxCardRemovalsPerRun` card entries in total; a rebuild is exempt from both card limits, and so, in a `card_refresh` covering a deletion, is each entry that lost evidence (**Card entry sources**, below). The totals are per run, so a run that loses its lease and starts again counts again: at most twice the total per dream.
- **Staging.** The mutation tools write into `DreamStagedChanges`, not the store; the phase's single fenced commit applies them. `card_refresh` has no tool that creates or deletes conclusions.
- **Session scope (D29).** A manual dream's session narrows exactly `search_messages` and `get_recent_conclusions`, through `VisibilityPolicy.Narrow`, so it can never widen what the dream may read; `search_conclusions` and every other read stay unscoped, and the dream reads as the observer. A scoped `get_recent_conclusions` lists only that session's explicit conclusions, because derived conclusions carry no session.
- **Loop (`DreamAgentLoop`).** Nachos-owned, as the dialectic's is (§11.1), and sharing its tool wrapper, so each read still emits the existing `nachos.dialectic.tool` span. It stops only on a non-blank final text with no tool call. After `Dream:MaxToolRounds` tool rounds it throws a `DreamSpecialistException` with `tool_round_cap`. Δ (M5) One reply runs at most `Dream:MaxToolCallsPerRound` of its calls, and none after a tool result was cut for the budget; each other call, read or staging, is answered with a fixed error charged in the round's reserve, and stages nothing. A malformed or unknown call gets an error result the model can correct. A transient provider failure, a lost lease and cancellation propagate unchanged. Every call carries the `nachos.agent` and `nachos.prompt` tags and one `FallbackPin` per run. All input is charged to an `InputBudget` of `Dream:MaxInputTokens`; when a round does not fit, the agent gets one final tool-less call. The loop is registered through a factory, so a host with no chat model still starts, and a dream on such a host fails at run time through the normal retry policy. With the fake AI (`UseFakeAI`) the three agents answer deterministically with no tool call and the text "no changes", so no dream changes anything (the other unknown agents still fail).
- **No embedder.** `search_conclusions` is not offered when the host has no embedding generator. `update_peer_card` is then withheld from a `card_refresh` too, so it leaves the card unchanged.
- **Failure and partial results (D23, D43).** A specialist failure contributes `deduction_failed` or `induction_failed` (plus `tool_round_cap` when the cap caused it; a truncated or blank final answer contributes only the phase reason); the reasons are unioned and persisted on every commit, and the store adds `card_conflict` and `invalid_reference`; Δ (M5) a specialist that runs out of `Dream:MaxInputTokens` adds `input_budget` and logs a warning. One phase failing gives `PartiallySucceeded` and the other phase's work stays; **both** failing throws, so the queue's normal retry and dead-letter policy applies. A `card_refresh` failure always goes through that policy (one specialist cannot be partial); its partial reasons are `card_conflict`, `invalid_reference`, `input_budget` and Δ (M5) `card_cleared`. Induction starts from the card deduction left, and a card write is a compare-and-set on the card's `UpdatedAt`, so a concurrent `PUT P/card` or dream write is detected and not overwritten (every card write moves `UpdatedAt` forward, by one tick when the clock has not advanced). A phase that committed is recorded (`phase_done`) and not rerun after a retry or a lost lease. If dreaming is switched off on a retry after deduction committed, the item ends `cancelled_disabled` and the committed work stays.
- **Card refresh (D19, D20).** The `card_refresh` run reads the live card from `BeginAsync`'s snapshot. With `rebuild = true` the model is shown an empty card and builds from the current conclusions; an empty entries list clears the card, and a rebuild in which the agent makes no `update_peer_card` call leaves the existing card. It commits once and moves no gate.
- **Card writes (M5-14, parent D-43, parent D-44).** `peer_card.create` is resolved with the two run switches from one read of the **workspace** configuration when the handler starts the dream (unset means `true`; the session value, `peer_card.use` and custom instructions are not read). When it is `false`: an `omni` dream still runs both specialists and commits and completes as usual, but neither is offered `update_peer_card` (the table above lists the tools offered when it is `true`), and their prompts say to leave the card as it is; a `card_refresh` dream, which can do nothing else, ends as `cancelled_disabled` with no model call. Every `card_refresh` (manual or deletion, with or without rebuild) is still queued normally and `schedule_dream` still answers `204` when otherwise valid; the switch takes effect when the worker starts the dream. `PUT P/card` is unchanged. The two omni prompts (`dream-deduction.v1`, `dream-induction.v1`) got one line in place, saying `update_peer_card` is offered only when the workspace lets dreams maintain the card; this is a deliberate in-place edit of `v1` (parent D-44), not a version bump. Δ (M5) The one time a card is changed without the model: a `card_refresh` covering a deletion **ends** while entries that rest on a conclusion no longer live remain. They are removed, read under the card's lock, the others and those without recorded sources are kept, and one fresh refresh is queued; with none lost nothing changes and nothing is queued. This covers every ending: a refused write once the requeues of §10.1 are used up, a finish without a card write or with one that left such an entry (all three `card_cleared`), a cancellation (in its transaction), and a dead letter (settled once by the reconciler, marked `card_settled` in the payload). Each is logged as an error without memory text. A refresh that has not ended, because no worker runs or an outage keeps releasing it, has not cleaned the card yet.
- **Card entry sources (M5, `dream-commit@3`).** The card stores, beside its entries, the conclusions each entry rests on, keyed by the entry's exact text (`PeerCards.EntrySources`, a nullable JSON column, an auto-safe addition; the wire card is unchanged). A dream records the cited ids of each new or changed entry, in the same statement as the card. An entry whose text is unchanged keeps its ids exactly, whatever the model sends; only a `card_refresh` covering a deletion replaces them, and only for an entry that lost evidence. `PUT P/card` keeps the ids of unchanged text and records none for other entries, which marks them as written through the API, as are cards written before the column existed. When a commit supersedes conclusion A by B it replaces A by B in the card's ids in the same transaction, never for a deletion the commit dropped. An entry **lost evidence** when any of its conclusions is no longer live; supersession alone does not cause that, a later deletion of the replacement does. A `card_refresh` covering a deletion treats each entry on its own: one that lost evidence is cited again or left out, with no `removed` entry and outside both limits; every other follows the ordinary rules. Which entries lost evidence is decided at `BeginAsync`. The commit rechecks only the ids cited in this run (a dead one refuses the card write, and a deletion refresh is requeued), never carried-over ones, or one deleted conclusion would refuse every card write; a source deleted during a run is handled by the refresh that deletion itself queued (§10.1). Behaviour change: a deletion no longer drops entries an application wrote through `PUT`; the application removes those itself.
- **Deletion reason (`dream-commit@4`).** A staged tombstone carries the `reason` the specialist gave `delete_conclusions` (`outdated` or `superseded`), and the commit stores it on the deleted conclusion. The addition is optional: a tombstone without a reason is valid and is stored without a cause.
- **Contention.** Store contention at `BeginAsync` or `CommitAsync` (SQL 1205, or the application-lock contention exception) propagates unchanged to the consumer, which releases the item uncharged: it is not dead-lettered, consumes no attempt, and the dream succeeds on a later lease.

**Peer card policy:** at most 40 entries. Each entry is prefixed with a category: `IDENTITY`, `ATTRIBUTE`, `RELATIONSHIP`, or `INSTRUCTION`. Cards hold only durable identity facts and stated standing instructions, never inferred traits or transient events. Δ (M2, Q4) The cap and the prefixes bind **agent-written** cards (dreams, M5). `PUT P/card` stores the entries the caller sends, with no cap or prefix check (the wire has no bound). Δ (M3 review) `PUT P/card` is bounded by size, because card entries are tokenized when a context is assembled: at most 100 entries, 2,000 characters per entry and 40,000 in all, else `422`. Session context uses only the leading entries of a stored card that are within those limits. Search queries (message search, conclusion query and every `search_query`) are at most 10,000 characters, as chat queries are, else `422`. These are Nachos limits: Honcho's public documentation gives no query length limit and limits cards to 40 facts. Δ (M5, D19, M5-15) `update_peer_card` takes the **whole** proposed list of `{text, source_ids}` entries. Each entry needs 1 to 10 conclusion IDs meeting the evidence rules above. An `omni` specialist may send `source_ids: []` for an entry whose text is unchanged from its starting card; induction starts from the card returned by deduction's commit. Δ (M5) An unchanged entry may have none, except, in a `card_refresh` that covers a deletion, one that lost evidence (§11.10, **Card entry sources**). `PeerCardPolicy` validates the whole list: at most 40 entries; text is trimmed, non-empty and prefixed `IDENTITY:`, `ATTRIBUTE:`, `RELATIONSHIP:` or `INSTRUCTION:` followed by text; no duplicates; an empty card is valid. Δ (M5) An entry unchanged from the current card may stay whatever its form, and a card already over 40 entries may keep its size or shrink but not grow; new and changed entries follow every rule. The card still stores plain strings, and `PUT P/card` is unchanged. The prompts allow only durable identity facts and stated standing instructions (messages only corroborate). Δ (M5) A new or changed agent-written entry is at most 500 characters. An `omni` specialist cannot empty a card that has entries. A call that leaves out or changes an entry of the current card must list it in `removed` with conclusions meeting the evidence rules, which should contradict or supersede it (only their eligibility is checked); a `card_refresh` covering a deletion needs no list for an entry that lost evidence.

All mutation tools validate their inputs server-side (source existence, collection ownership, level rules) and write with fencing tokens. Dream outcomes are recorded as `Succeeded` or `PartiallySucceeded`. Δ (M5, D2, D23) Those names are the **outcomes**, with the other outcomes of §10.4: the persisted status of a finished dream is always `Succeeded`, and the canonical `Error` text carries the rest. Δ (M5) Each dream commit logs how many conclusions it created, tombstoned and dropped, each applied deletion's id and replacement id, and for a card write its entry and removal counts with the ids listed as justifying removals, never memory text; a discarded commit is logged as discarded. No dream history is persisted.

### 11.11 Prompt management

Prompts are Markdown templates with typed placeholders, stored as embedded resources. Each has a `PromptId` and a version that are recorded on telemetry spans and conclusion `InternalMetadata` for evaluations and audit. Operators can override prompts by file path (advanced).

---

## 12. Webhooks

- Endpoints are workspace-scoped and use get-or-create by URL (`201` when created, `200` when the URL already exists).
  - Admin or workspace keys only.
  - At most `Webhooks:MaxEndpointsPerWorkspace` endpoints (default 10); the next one returns `409`.
  - URLs must be absolute `http`/`https`. IP literals in private, loopback, link-local, reserved, multicast, or unspecified ranges return `422`.
  - Δ Hostnames are resolved and checked against the same ranges **at delivery time**, and the request goes to the checked address, so DNS rebinding cannot bypass the check.
- Events:
  - `queue.empty`: `data = { workspace_id, queue_type: "representation"|"summary", session_id, observer, observed }`. Fired once per drained work unit, not per workspace. Optional values are explicit `null`.
  - `test.event`: `data = { workspace_id }`.
  - Δ `work.dead_lettered`: `data = { workspace_id, task_type, work_unit_key, error }`.
- Payload envelope (wire-compatible): `{ "type", "data", "timestamp" }`. There is **no** top-level `id` or `workspace_id`. The delivery ID is sent only in a Δ `X-Nachos-Delivery-Id` header.
- Signature: hex HMAC-SHA256 of the **exact raw body bytes**, keyed with `Webhooks:Secret` (Key Vault). The body is serialized **compactly with sorted keys**. The signature is sent as both `X-Honcho-Signature` and `X-Nachos-Signature`. Startup fails if webhooks are enabled with no secret (Δ; upstream silently drops events).
- Delivery: `IHttpClientFactory` with a 30 s timeout. Each endpoint has its own `WebhookDeliveries` row. Δ Delivery is retried with exponential backoff (up to 8 attempts over about 24 h), then dead-lettered (upstream does not retry). Status is visible in `W/jobs`.

---

## 13. Deletion semantics

| Operation | Behavior |
|---|---|
| `DELETE S` | Sets the session to `Deleting` (§13.1), so the wire shows `is_active = false`, and returns 202. A deletion job removes messages, embeddings, summaries, and session-attributed conclusions. Cross-session derived conclusions remain unless they become **unsupported** (all of their sources deleted). Then they are tombstoned, and a `card_refresh` dream is enqueued (from M5; M3 enqueues none, since the dream handler does not exist yet, and in M3 only API-created conclusions can have sources: M3 plan D7). Δ (M5, D11) The cascade runs, and the refresh is enqueued, as described under the table. Δ (M5-14, parent D-43) Whether that refresh can change the card depends on `peer_card.create` (§11.10). |
| `DELETE W` | Returns 409 while active sessions exist. Otherwise it sets the workspace to `Deleting` (§13.1), returns 202, and a job cascades the delete. |
| `DELETE C/{id}` | Tombstones the conclusion immediately (hidden from all reads) and returns 204. The reconciler hard-deletes it later. Δ (M5, D37) It first takes the workspace admission (§13.1): a `Deleting` workspace answers `409` and an unknown workspace `404`. A missing or already tombstoned conclusion remains a no-op `204` that enqueues no refresh, Δ (M5) except one a dream left restorable, or one that an entry of the pair's card or of a run's copy still rests on: the window ends, the copies go and the refresh is queued (**Dream history** below). Dependents that lose their last live source are tombstoned too, and the pair's card is refreshed (below). |
| Scope session removal | Tombstones the copied explicit facts and dependent derived conclusions, then enqueues a card rebuild and a reconsolidation dream. Δ (M5, D11) Scopes are M6: nothing in M5 implements this row. Δ (M6) The tombstones are built. No dream runs over a scope yet, so neither the card rebuild nor the reconsolidation dream is queued. |

Δ (M5, D11, D26, D28, D37, D38, D42) **Unsupported conclusions, as built.**

- **Fixpoint cascade (D38).** A conclusion is *unsupported* when it has at least one source and none of its sources is live (a source is live when it exists and is not tombstoned). A shared `ConclusionSupportCascade` tombstones unsupported conclusions repeatedly until no live row qualifies. There is **no iteration cap**: every round tombstones only live rows whose sources are all non-live, so every round strictly reduces the set of live rows and the loop ends. A tombstoned id is never visited again, which is the guard against cycles. **Limitation:** a group of conclusions that support each other in a cycle, with no tombstoned root, stays live, because each still has a live source. The session purge steps and a direct `DELETE C/{id}` both run the cascade.
- **Card refresh (D11).** For each affected `(observer, observed)` pair the cascade enqueues one `card_refresh` dream with trigger `Deletion`, **delayed by five minutes** (`DreamDefaults.DeletionRefreshDelay`, a fixed constant, not an option), unscoped and without `rebuild`, in the same transaction as the tombstones, and deduplicated against a pending one (§10.1). A delayed item counts as `Pending` in the queue status (§18.2). The **affected pairs** are the pairs of the dependents the cascade tombstoned, and also the pair that owned a conclusion that was itself removed: a **session purge refreshes the pairs whose own conclusions it physically removed**, even when nothing depended on them, and a direct tombstone refreshes its own pair even with no dependents. A tombstone of an unknown or already tombstoned id is a no-op and enqueues nothing. Δ (M5-14, parent D-43) The refresh is enqueued whatever `peer_card.create` says; the deletion itself changes no card. Δ (M5) However the refresh ends, the entries that lost evidence are then gone from the card (§11.10, **Card writes**).
- Δ (M5) **Dream history.** A dream commit leaves what it tombstones, the cascade included, restorable for `Reconciler:DreamHistoryRetention` (`RestorableUntil`), without its embedding. A row that derives, through any source and transitively, from one that is purged or deleted without being restorable is not left restorable. A direct tombstone and a session purge, in their own transaction, end the window of everything derived from what they delete, in any collection, and of every restorable row of the same collection with the same content hash and ordinally equal content, whatever its level, with what derives from it, and set `CardBefore` and `CardAfter` to null on all runs of every collection touched; so does `PUT P/card` for its pair's copies, and the end of a refresh that covers a deletion. A purge at a window's end revokes in the same way, and clears the copies that cite a purged or revoked row; a dream commit that leaves a tombstone not restorable clears all copies of its pair. Deleting a replacement does not revoke the older conclusion it stood for unless that one derives from it or has exactly its text. Nothing restores a row yet.
- **Deleting workspace (D28).** The purge path already holds the workspace admission, so it never fails because its own workspace is being deleted: when the workspace is `Deleting` it silently skips the enqueue. `W` deletion clears pending refresh items with the rest of the workspace's work.
- **Started scoped dream (D42).** The session deletion job removes the session's work items, including a scoped dream, and bumps the fencing token of each affected unit. A started scoped dream therefore loses its lease: its next `BeginAsync` or `CommitAsync` throws and writes nothing. What a committed deduction phase already wrote stays unless this purge's own cascade tombstones it. **No terminal `deleted` outcome is emitted for it**, because its row is physically gone and the handler stops silently on a lost lease.

Documentation states the guarantees plainly: a 202 means "accepted", and job status is available via `W/jobs`.

### 13.1 Deletion write barrier (normative)

`Workspaces` and `Sessions` carry `LifecycleState` (`Active`, `Inactive`, `Deleting`) and `DeletionJobId`, which is the `WorkItems.Id` of the owning deletion item. Retries reuse the same item, so the id is stable. Honcho's wire `is_active` is derived from `LifecycleState`: it is `true` only for `Active`.

**Lock order (every transaction, no exceptions):** workspace row → session row → child rows.

- *Parent checks* use `WITH (REPEATABLEREAD)`. This takes a shared (S) key lock held to the end of the transaction, even under RCSI. It is a single isolation-level hint, never combined with `HOLDLOCK` or `READCOMMITTEDLOCK`.
- *Exclusive lifecycle barriers* are taken with an `UPDATE` of the target row. Its X lock is incompatible with S and is held to commit.

**Workspace deletion acceptance** (one transaction):

1. `UPDATE Workspaces SET LifecycleVersion += 1 OUTPUT inserted.LifecycleState, inserted.DeletionJobId WHERE Id = @w`. This takes **X first**, before any predicate is evaluated:
   - It waits for every in-flight writer that holds S on the workspace.
   - It blocks every new writer.
   - If the workspace is already `Deleting`, return 202 with the existing `DeletionJobId` (idempotent).
2. With X held, check `EXISTS (Active sessions in @w)`. No session can be created or reactivated concurrently, because those writers need S on the workspace row first. If an active session exists, roll back and return `409`.
3. Set `LifecycleState = Deleting` and insert the deletion work item. Set `DeletionJobId` to its id. Commit and return 202.

**Session deletion acceptance:** take S on the workspace (reject with 409 if it is `Deleting`), then run the `UPDATE` (X) on the session. If the session is already `Deleting`, return 202 with the existing job. Otherwise set `Deleting`, enqueue the job, and set `DeletionJobId`.

**Write admission.** Every ordinary API write follows the lock order:

1. Take S on the workspace row; reject if it is `Deleting`.
2. Take S on the session row (or X, when updating the session itself); reject if it is `Deleting`.
3. Perform the write.

Rejection is `409 {"detail": "<resource> is being deleted"}`. Writes that change a session row (update and **reactivation**) use `UPDATE … WHERE LifecycleState <> 'Deleting'` and treat `@@ROWCOUNT = 0` as a 409. Covered writes:

- message append and upload;
- session update and reactivation;
- membership changes;
- conclusion create;
- get-or-create of a session or peer under a `Deleting` workspace;
- get-or-create of the deleting session's own name;
- Δ (M3) every other write under a deleting resource as well: workspace update and get-or-create of the deleting workspace's own name, peer update, message metadata update, peer-card set, and grant creation for the workspace.

**Ordinary worker commits** (derivation, summary, dream, backfill, webhook fan-out) take the same S locks in the same order alongside their fencing-token check. A result for a `Deleting` resource is discarded, and the item completes as `Succeeded` with reason `resource_deleted`. Δ (M5, D23) That completion is the `Deleted` dream outcome (§10.4); a dream whose own resource was physically removed has no row left and emits none (§13).

Δ (M5, D26, D27) **Dream and cascade locking, as built.**

- **Producers.** The dream enqueue (`schedule_dream` and the deletion refresh) admits the workspace (S), then a named session (S), then takes the per-unit application lock (§10.1). A direct tombstone takes the workspace admission before it writes.
- **Admission queries.** `WriteAdmission.OpenItemsAsync` reads the open items through the clustered primary key with `INDEX(PK_WorkItems), FORCESEEK`. Without the hint the query used the status index, where a purge held a shared lock while it waited for a support lock and a dream held that support lock while it needed an exclusive lock on the same index: a deadlock cycle the hint removes.
- **Dream transitions.** `BeginAsync` and `CommitAsync` resolve the pair's collection with a snapshot read and take the transaction-owned **support lock** (`nachos:support:{collectionId}`, shared with the deletion cascades) before they touch the leased item; then the `Collections` row, then conclusions. Δ (M5) `CancelAsync` takes it too, and a commit that deletes takes, in one ascending pass, the support locks of its own collection, of every collection its cascade can reach and of everything those rows derive from. Deletion-side cascades take the sorted support locks, of their rows' collections and of every collection with a row derived from them, before their conclusion writes, and not the `Collections` row locks, which would invert the order against a refresh. The affected row's collection is thus common to a commit and a deletion of anything it derives from. A collection reached only after the pass fails the attempt as contention, never a later lock. The reconciler's purge of ended windows and its settling, and `PUT P/card`, take them at the same place. A purge and a dream commit on one collection therefore serialize.
- **`CommitAsync` order.** Inside the one fenced transaction: the fence, the admission, the work items, then the collection (a completing `omni` applies its count subtraction and `LastDreamAt` here), then conclusions: (1) tombstone the listed ids that belong to **this** collection (an id from another collection is ignored with reason `invalid_reference`); (2) run the support cascade; (3) lock and re-resolve every source of each created conclusion: it must exist in the **same collection**, be live and not purged, and meet the level minimum (deductive and contradiction at least 1 live source, inductive at least 2 distinct live sources); (4) insert the survivors; a dropped row adds `invalid_reference` and the others still commit. The plan's step (5), a second cascade over the new rows, is **omitted**: under those source locks a concurrent purge either finishes first (the row is dropped) or waits (the row is inserted and the purge's own cascade then sees it), so the second pass is provably redundant. Δ The first of these steps that changes something, the card included, finds or inserts the work item's `DreamRuns` row; the rows the commit inserts or tombstones, the cascade's included, are marked with it. The card's entries and sources are kept from before the run's first card change and after its latest, except when the run covers a deletion, an entry of an earlier card has lost a source to anything but this run, or another writer changed the card between two of the run's changes: then no copy is kept, for the rest of the run. A completing commit sets the run's end and outcome even when it changes nothing itself. Δ (M5) The only `card_refresh` a dream commit enqueues is the successor of a `card_refresh` that covered a deletion and whose card write was refused (§10.1, §11.10); its tombstones enqueue none.
- **Contention.** The producers retry, as §9.3 says, three attempts in all, only for application-lock timeout (`-1`), deadlock victim (`-3`) and a raw SQL 1205; a `-2` result is caller cancellation only when the token is cancelled, and otherwise a failure that is not retried. The collection support locks serialize the ordinary cascades: a session purge, a direct tombstone and a dream's begin and commit each take the exclusive application lock `nachos:support:{collection}` before their first conclusion lock, so two of them on one collection run one after the other. A residual 1205 is therefore narrow. It can still surface between a dream cascade and a deletion cascade for a collection that does not exist yet when the dream's support lock is looked up, so no lock is taken, and that is created concurrently (`SqlDreamStore.AdmitAndLockItemAsync`: it "can at worst close a transient cycle (1205)"). The other residual is the application-lock timeout itself (each lock waits at most 10 seconds, `DreamEnqueue.LockTimeoutMilliseconds`): a dream producer retries it up to the three attempts and then rethrows the contention exception, while a direct tombstone or a purge batch gets no retry in the store. The worker's transient release handles either for jobs, and the API adds no retry for `DELETE C/{id}`, which then answers a generic `500` (distinct from the `409` deletion state).

**Deletion-maintenance path (the only exemption).** A `deletion` handler may write under a `Deleting` resource only when **all** of the following hold:

- the resource's `DeletionJobId` equals the item's id;
- the item's lease `FencingToken` is current;
- the operation is one of:
  - (a) a bounded purge batch (≤ `Deletion:BatchSize` rows, child-first);
  - (b) a progress checkpoint (`InternalMetadata.deletion_progress`);
  - (c) the final row removal.

Every other handler stays blocked.

**The deletion job** (idempotent, resumable from its checkpoint):

1. Cancel the resource's other work, **excluding its own work unit `deletion:{ws}:{kind}:{id}`**:
   - delete pending non-deletion `WorkItems` for the resource;
   - mark pending child-session deletion items as `Succeeded` with reason `superseded_by_workspace_deletion`;
   - bump the `FencingToken` of every *other* active lease on the resource's work units, so in-flight ordinary handlers fail their fencing check.
2. Cascade the deletes in bounded batches, checkpointing progress after each batch.
3. Remove the row last. After that, the name can be reused.

*As built (M3).* Step 1 is one transaction that takes the job's own lease row, then every other lease row it bumps (other deletion units first, then the rest, each in ordinal order), and only then the parent rows: a job step never waits for a lease while it holds a parent row. Every step also reads its own deletion item under S, after its lease row and before the parents, and stops as a lost lease when that item is no longer open (a session job superseded by its workspace's job). Step 2 runs `PurgeBatchAsync` until it reports nothing left, renewing the lease between batches; each batch is one transaction of at most `Deletion:BatchSize` rows (default 500, at most 4,000), deleted child first with `DELETE TOP`. The checkpoint is the set of rows left: a resumed job, in any process, carries on from what the store still holds, and no `deletion_progress` is written. The order is:

- session: message chunks → summaries → the session's conclusions (with their own source rows), and in the same transaction each conclusion citing one just removed is tombstoned when none of its sources is still live (present and not tombstoned), and so on down the chain until nothing left is unsupported; the candidates are locked before that check, so two jobs removing one source each cannot both miss it. Known gap: a `POST C` whose `source_ids` name a conclusion a job is removing at that moment reads its sources from a snapshot and can create a conclusion that is born unsupported, which no job re-evaluates → its work items other than its own deletion → memberships → messages;
- workspace: all its sessions' rows table by table (chunks → summaries → every conclusion with its source rows, none tombstoned → work items other than its own deletion → memberships → messages → sessions) → dream runs → collections → peer cards → idempotency records → its grants → peers.

Step 3 takes the job's lease row, then X on the target's row, removes what is left, the row itself and the lease. A session's deletion item stays as its `W/jobs` record; a workspace's work items go with it.

Failures retry with backoff on the same item. A dead-lettered deletion leaves the resource `Deleting`, so writes stay blocked, and is surfaced in `W/jobs` and metrics. An operator can re-enqueue it with `nachos` (M7 `inspect`).

**Required tests** (§17, item 2). Each uses a deterministic pause hook between the predicate check and the state transition:

- workspace acceptance vs. concurrent session create, in both orders (one must win, and the 409 rule must hold);
- session acceptance vs. message append and reactivation;
- late ordinary worker persistence after acceptance (discarded);
- repeated `DELETE` (same job returned);
- **crash after a partial purge**, with retries until the job completes and the row is removed, while ordinary writes stay rejected throughout;
- the deletion job's own lease and work item survive step 1.

---

## 14. Scopes

A scope is a named set of sessions with its own observer (an internal peer named `scope.{name}`, `IsInternal = 1`, hidden from peer listings). Behavior:

- **New messages** in member sessions fan out to the scope observer through normal derivation.
- **Adding a session** that already has messages enqueues `scope_backfill`. Backfill **copies** existing explicit conclusions without re-running the LLM. Progress is reported by `Q/status`.
- **Removing a session** enqueues `scope_removal` (§13).
- **Reads:** a single `scope` selects the scope collection, while a list of scopes is a session union. An empty scope fails closed.
- Only workspace and admin keys can call scope routes. A pre-existing peer that already uses the reserved name causes a `409`.

---

## 15. MCP server

The MCP server uses `ModelContextProtocol.AspNetCore`, hosted in `Nachos.Api` at `/mcp` (streamable HTTP) with the same auth. A second host, `nachos mcp` (§16), serves the same tools over stdio. Tools are authored fresh and cover:

- workspace: inspect, search, chat, queue status, schedule dream
- peer: create, list, chat, card, context, representation
- session: create, list, delete, clone, membership, context
- message: add, list, get
- conclusion: list, query, get, create, delete
- scope: create, list, membership, status

Until M7, the upstream TS MCP server is run against Nachos as a conformance client.

Δ (M7) **Not built yet:** the tools for workspace chat, session clone and scopes. The REST routes of workspace chat and session clone still answer `501`.

Δ (M7) **The stdio host calls Nachos over HTTP.** `nachos mcp --server <url>` runs on the user's machine and reaches Nachos only through `NachosHttpClient`, with the caller's own key from `NACHOS_API_KEY`. The first design ran it in-process against `INachosClient`, on the data layer. That is dropped for two reasons: a developer's machine must hold no database access, and the REST API must authorize every call. As built:

- **Same tools.** Both hosts register the tools with `AddNachosMcp`, so names, texts, limits and error codes are the same. `--enable-deletes` and `--enable-dreams` stand for `Nachos:Mcp:EnableDeletes` and `EnableDreams`, and are off by default. One difference: `/mcp` lists only the tools that the caller's key type could be allowed, while the stdio host does not read the key and lists them all; the API answers a call that the key does not allow, and the tool result is `unauthorized`.
- **Limits.** At most 16 MiB of one answer is read, as at `/mcp`, and of the answer to a tool that changes something only the outline, so a change that was made is not reported as an error for its size. At most 4 tool calls run at the same time; further ones wait. A call may take 10 minutes in all, because a chat runs a model; the wait for one of the 4 places does not count. One request may last as long as the whole call, so a slow one is never repeated because of time; one whose connection breaks is repeated as by any `Nachos.Client` (§16), and within each of its 3 attempts .NET's own handler can send a `GET` or `DELETE` without a body again, so the server may receive such a request up to 12 times. Making a connection has a limit of 30 seconds for each attempt. Every request has a connection of its own, which is closed after the answer, because one that is kept can die unnoticed, as when the machine sleeps.
- **Failures.** The host starts without contacting the server. A server that cannot be reached, a lost answer, a time limit and `429` are tool results with the code `unavailable`.
- **Streams.** Standard output carries protocol messages only. Warnings and logs go to standard error, at `Warning` unless `Logging__LogLevel__Default` says otherwise. A log never holds up a call: 1,000 entries wait at most, and a line says how many more were dropped.
- **End.** The process ends with exit code 0 when its input closes, when its output closes (not seen on Windows until the input closes too) or when it is told to stop. After the input closes, running calls have 2 seconds, so that an answer that is being written gets out whole and Nachos can finish the requests it works on; an answer that is ready only then is not sent. After the 2 seconds, or at once in the other cases, running calls are cancelled, and 1 second later the process ends even if the client does not read its answers.
- **Proxy.** The variables that name a proxy apply, except for a server on the same machine.
- **Team tools.** Plain `nachos mcp` serves the memory tools of this section. This changes the design for team memory, whose tools will be chosen with `--tools team`; that option is not built yet.

Δ (M7) A `created_at` without an offset in `message_add` is UTC at both hosts, so it does not depend on the time zone of the machine that runs the tools.

---

## 16. .NET client SDK and CLI

**`Nachos.Client`** (NuGet):

- `NachosHttpClient : INachosClient`, built on `IHttpClientFactory` with **operation-aware** resilience. Retries on 429/5xx/transport errors (honoring `Retry-After`) apply **only** to:
  - reads: `GET`, plus the read-only `POST …/list`, `…/search`, `…/query`, and `…/representation`;
  - idempotent writes: `PUT`, get-or-create `POST` keyed by `id`, and `DELETE`.
  `GET H/test` and all chat calls are never auto-retried.
  Non-idempotent mutations (message batch create, upload, session clone) are retried **only** when the client sends an `Idempotency-Key` (§9.1). `NachosHttpClient` always generates one for these calls. Without a key, they are never replayed automatically. Conclusion create (`POST C`) has no key support in M2, so it is never auto-retried, even when a request carries a key.
  Retry policy details (Δ, recorded on PR #6):
  - **Never auto-retried:** `501` (permanent "not implemented", §9.1); `POST /v3/keys` and `/v3/admin/grants`. Linking sessions to a scope and removing them are retried: repeating either changes and queues nothing (§14).
  - **Status precedence:** once a response status is received, that status decides. A non-retryable status (`4xx` other than `408`/`429`, and `501`) is final even if reading its body then fails; the client surfaces it without resending. A transport failure while reading the body of a `2xx` or retryable status may be retried, but only for operations that are retryable under the rules above, so a lost successful response to a keyed mutation is replayed safely.
  - **`Retry-After`:** honored as seconds or an HTTP-date. A delay longer than 30 s is not waited out; the error is surfaced to the caller with the requested delay.
  - **Problem identity:** clients match problem `type` exactly against the constants in `ProblemTypes` (for example `ProblemTypes.IdempotencyKeyReused`), never by suffix.
- Typed handles: `Workspace` → `Peer` / `Session`.
- `GetOrCreateAsync`.
- `IAsyncEnumerable<T>` auto-pagination.
- Δ (M4, D16) **Chat.** `ChatAsync(workspace, peer, options)` always sends `"stream": false` and `StreamChatAsync` always sends `"stream": true`, whatever `options.Stream` says. Neither is ever retried, for any status or transport failure, and neither sends an `Idempotency-Key`: a chat runs a model, so a replay costs and can answer differently. For the same reason neither is bound by the per-attempt timeout (`NachosClientOptions.AttemptTimeout`, 30 s by default) that bounds every other call, so a model whose answer starts late is not cut off. Only the caller's `CancellationToken` and `HttpClient.Timeout` bound a chat; `AddNachosClient` keeps the latter at its 100 s default (it does not make it infinite). For `ChatAsync` it covers the headers and the answer body; for `StreamChatAsync` only the time to the response headers, after which the frames are bounded by the caller's token alone, so callers should pass one. `StreamChatAsync` yields `IAsyncEnumerable<DialecticStreamFrame>`, not `IAsyncEnumerable<string>`: evidence rides on the terminal frame (§9.1), so string-only streaming is not sufficient for `include_evidence`. The text is `frame.Delta?.Content`; the enumeration ends after the `done` frame, and a stream that ends before it throws `IOException`. An error status before the first frame throws the same mapped exception as any other call. The client reads evidence leniently, because the manifest requires none of `Evidence`'s members: an omitted or `null` row list reads as empty, an omitted `source_ids` as empty, an omitted or `null` `tool_input` as `{}`, and an omitted `reasoning_trace_id` or conclusion `session_id` as `null`. This is normalized in `NachosHttpClient`'s chat read, not in the shared wire JSON. `INachosClient` has 42 methods with these two.
- `CancellationToken` on every call.
- Filter builders.
- `SessionContext.ToChatMessages()`, which returns `Microsoft.Extensions.AI.ChatMessage`.
- `WaitForQueueAsync(timeout)`.
- Entra (`TokenCredential`) or NachosKey auth.

**`Nachos.Cli`** (`dotnet tool install -g nachos`). Delivered in two stages:

- **M1 (bootstrap, required by `azd up`):**
  - `schema status|report|upgrade [--allow-data-loss]`
  - `keys create` (including the first admin key)
  - `grants add|list|remove`
  These are built and run from source by the azd hooks (`dotnet run --project src/Nachos.Cli`), so a clean-clone deploy needs no published tool.
- **M7:**
  - `inspect workspace|peer|session|queue`
  - `mcp --server <url> [--enable-deletes] [--enable-dreams]`: the MCP server over stdio. Δ It is a client of the REST API and needs no database; the key comes from `NACHOS_API_KEY` only, because a process's arguments can be read by others on the machine. Reasons and limits in §15.
  - packaging as a NuGet global tool

---

## 17. Testing strategy

1. **Unit** (`Nachos.Core.Tests`):
   - xUnit, Shouldly, and NSubstitute, matching Ignixa.
   - Runs on the in-memory provider. Δ (M4) A test that needs a model uses one of two named doubles (not the only ones a test may use), which are not interchangeable:
     - **`FakeChatClient`** is the fake AI (`UseFakeAI`, §18.1), not a scripting tool. It never calls a tool. It answers only the `deriver`, `summarizer` and `dialectic` agents, deterministically: the `deriver` with one fact per `target` message, the `summarizer` with the leading characters of the newest messages, and the `dialectic` from the conclusions in its input document (or, for a structured synthesis, a minimal instance of the schema it is given). Every answer carries `ModelId` `nachos-fake-chat` and usage counted in characters (input: the call's message text; output: the answer), so offline token totals are exact. It lets the pipelines, the AppHost smoke and SDK conformance run without a model; it is not a memory-quality mode.
     - **`ScriptedChatClient`** (`test/Nachos.Testing`, test-only) is the one that scripts responses: queued text, JSON, tool calls, streams, blocking calls and failures, and it records every request. Only a queued text, JSON or single tool-call response accepts a usage override. Tests of the dialectic loop, the agent tools and the provider fallback use it, and the offline eval script (item 4) plays through it.
   - Covers the config resolver, filter compiler, RRF, context budget (property tests), dedup, visibility policy, the auth policy matrix, and agent tool validation.
2. **Integration** (`Nachos.DataLayer.SqlServer.Tests`):
   - Testcontainers with a SQL Server 2025 image that includes full-text search.
   - Deploys the **Sql2025 dacpac** via `SchemaDeployer` (no `AllowIncompatiblePlatform`; §7.3).
   - Covers queue claim, lease, and fencing under contention **with `READ_COMMITTED_SNAPSHOT ON`**, including expiry/reclaim races (never two owners; looped 20+ times under parallel load); seq allocation; `VECTOR_DISTANCE` queries; FTS and its fallback; the schema deployer's auto-safe classifier; and deletion cascades, including the §13.1 write-barrier races.
   - Includes an **ordering/deadlock test** with parallel workers.
3. **API and conformance:**
   - `WebApplicationFactory` golden HTTP fixtures, plus the OpenAPI diff check.
   - **Conformance CI job:** runs the upstream `honcho-ai` (PyPI) and `@honcho-ai/sdk` (npm) packages, as **installed black-box clients**, against an Aspire-launched Nachos. The curated scenarios cover CRUD, pagination, filters, scoping matrix, member-read, context, SSE framing (arbitrary chunk boundaries), structured chat, upload, deletion, scopes, and webhooks.
   - Includes an auth route-policy test: the member-read allowlist must contain no mutating routes.
   - Includes a **retry-boundary regression**: commit a message batch, fail its response at the transport layer, and let `NachosHttpClient` retry. Assert exactly one batch exists. Then repeat without an `Idempotency-Key` and assert no automatic replay happens.
4. **Memory-quality evaluations** (`test/evals`):
   - Δ (M4) **Corpora.** Fixed conversation corpora with question/answer pairs, in `test/evals/corpora`: three synthetic corpora written fresh for Nachos (`household-preferences`, `team-project`, `travel-timeline`), with invented people and no third-party text; each file records its `authorship`. This replaces the earlier "LongMemEval-style subsets" plan: a public subset is a follow-up after a licence check (plan Q6).
     - A corpus is `{ id, version, description, authorship, peers, sessions, facts, questions }`. `sessions[].messages[]` are `{ peer, content, created_at }`; `facts[]` (`{ observer, observed, text }`) are the gold set for conclusion precision; `questions[]` carry an `id`, an `observer`, an optional `target` and `session_id`, the question, the complete reference `answer`, a `kind`, optional gold `answer_values` and an `offline` script (the `low`-level `steps` plus the `expected` outcome). Schemas: `test/evals/README.md`.
     - `kind` is `fact`, `temporal`, `cross-session`, `cross-peer`, `structured` (with a `response_format` and `answer_values`, the gold key/value pairs) or `abstention` (the answer is not in the observer's memory). The corpora cover multi-peer and multi-session cases, dates that move, and peers the observer never met.
   - Δ (M4) **Harness** (`Nachos.Evals`, a console app, not a test project). It hosts Nachos in-process (`AddNachos` on the in-memory provider, `AddNachosWorker`), gives each corpus a fresh workspace, appends every message with its `created_at`, waits until the work queue has no pending or in-progress work and no embedding is left pending, then stops the worker and the reconciler and waits for them to finish (the Deriver publishes a batch's `nachos.dedup.ratio` sample only after the commit that completes its unit, so a drained queue can still owe the last sample), and only then asks every question at every requested reasoning level through `NachosService.ChatAsync` with `include_evidence: true`. A timeout, a dead-lettered work item, an embedding that was given up on, or work still outstanding once the worker has stopped fails the run.
   - Δ (M4) **Offline** (CI's portable lane, `Nachos.Evals.Tests`; no network, no credentials). There are two checks, and **neither is a quality number**:
     - the **scripted run**: the real Deriver, on the fake AI, builds each corpus's memory, and each question's `offline` script (its model calls, by role, then its expected outcome) is played by `ScriptedChatClient` through the real dialectic loop. The tool calls, the outcome and the exact token totals per prompt are asserted;
     - the **fake-AI smoke** (`--mode offline`): the console app end to end on the fake AI and the deterministic embedding generator, which proves the harness and the results format.
   - Δ (M4) **Live** runs only through the owner-gated `azure-live` environment, by the workflow `evals-live.yml` (§18.3), never on PRs or on a schedule. They use Azure OpenAI through `UseAzureOpenAI` with `DefaultAzureCredential`. The live guard requires `NACHOS_EVALS_LIVE_APPROVED` to equal `azure-live` exactly, an absolute HTTPS endpoint, and nonblank chat and embedding deployments. Its place in the startup order is fixed: it runs after the options are parsed and the mode and levels are checked (an unknown or malformed option, a missing required option, a `--mode` other than `offline` or `live`, an unknown or repeated level), and before the corpora are loaded, so before `--corpus` and `--pricing` are checked, and before the eval host is built. A refused live run therefore exits `3` even if its `--corpus` is invalid, and an invalid option or level exits `2` before the guard is consulted. The variable is a CLI guard, not proof of GitHub approval: only `evals-live.yml` sets it, and agents never do.
   - Δ (M4) **Exit codes**, with errors on stderr: `0` success, `1` a handled run or report failure, `2` invalid arguments, `3` live mode refused. Incorrect verdicts alone never fail a run. A failed run step skips the artifact upload in `evals-live.yml`.
   - Δ (M4) **Judge.** In live mode `LlmJudge` grades the answers that reach it (see Scoring for the ones that do not) `correct`, `incorrect` or `abstained` against the reference `answer`, and each derived explicit conclusion `supported` or not against the corpus `facts`. Its prompt, `eval-judge@1`, is clean-room (§3): written only from Nachos requirements, with an authorship line in its front matter.
   - Δ (M4) **Scoring** (`AnswerScorer`, `EvalRunner`, `LlmJudge`). The recorded verdict depends on the mode and the answer, and the judge grades an answer only on the last live branch below:
     - A structured answer that ends as the API's `422` is recorded `incorrect` without a judge call, in either mode. The `422` comes from a validation failure after the one retry, or with no retry at all when the complete retry request would exceed the input budget (`DialecticService`).
     - Offline, a text answer is `correct` when its normalized form contains the normalized `offline.expected.answer_contains`; a structured answer must match every `answer_values` entry. `content: null` is `correct` for an abstention question and `abstained` for any other. Any non-null answer to an abstention question is `incorrect`.
     - Live, `content: null` bypasses the judge and is scored as offline. Any other answer is graded by the judge, except that for an abstention question a judge verdict of `abstained` is recorded as `correct`; only `incorrect` is wrong.
     - A derived conclusion whose observer/observed pair has no gold `facts` is `unsupported` without a model call.
   - Δ (M4) **Metrics.** The harness tracks:
     - answer accuracy, per reasoning level and per question kind;
     - conclusion precision: the share of derived explicit conclusions the judge found supported (live only; null offline);
     - dedup rate: the mean of `nachos.dedup.ratio` from the worker's meter over the run;
     - tokens, attributed by `nachos.prompt`, per prompt id and version (`dialectic@1` for loop calls, `dialectic-synthesis@1` for the synthesis and its structured retry, `deriver@1`, `eval-judge@1`; an empty tool list skips the loop, so such a request has no `dialectic@1` call) and per model or deployment actually used, read from the LLM spans (`gen_ai.usage.*`, with the response's model, else the answering profile's configured `Model`, else "unknown model", which is never priced; never the profile name). Embedding calls are counted separately, per model, as input tokens.
   - Δ (M4) **Cost** is tokens times a pricing file that the owner supplies (`--pricing`, or `report --results <run>.json --pricing <path>` on a recorded run), with separate input and output rates per million tokens (format in `test/evals/README.md`). No pricing file is committed. Without one, or for a model the file does not list, the report says "not priced". Cost covers measured usage only: a call whose span carries no `gen_ai.usage.*` count has unknown usage, not zero, so its usage row counts it in `incomplete_calls` and is never priced, and a question with such a call has null tokens. Prices are keyed by a usage row's `model` exactly as recorded, with no fallback to a deployment alias. `model_deployments.chat` is the guarded default deployment, which a profile configured with its own `Model` does not use.
   - Δ (M4) **Results.** Each run writes `<out>/<run-id>.json` and a Markdown summary `<out>/<run-id>.md` from the same record (schema in `test/evals/README.md`): run id, mode, git SHA, corpus versions, prompt ids and versions, model deployments (live), the metrics, the token and cost table, and one row per question and level (verdict, evidence counts, tokens). `report` writes a separate `.priced` pair, never changes the recorded run, and refuses to overwrite an existing `.priced` output.
   - Δ (M4) **Baseline.** The comparison against a pinned Honcho baseline run is **deferred** (plan Q10, D17): only that comparison needs an owner account on Honcho's hosted service, and it is not an agent action, so M4 does not make it. M4 records Nachos's own first baseline instead, which gates the release tag, not the merge: after the M4 PR merges to `main`, the owner dispatches `evals-live.yml` and an agent writes `research/m4-eval-baseline.md` from the downloaded `evals-live-results` artifact. The workflow passes no pricing file, so pricing is optional: the owner may price the artifact separately with `report` and their own pricing file, and otherwise the baseline says "not priced" (tokens per prompt version and model are recorded either way). Goal 4 (§1) stays a goal until the owner supplies a Honcho run to compare against.
5. **Infra:** offline `az bicep build` and `bicep lint` on PRs. `what-if` and `azd up` / `azd down` smoke tests run **only** through the owner-gated `azure-live` environment (§18.3), never on a schedule.

---

## 18. Azure deployment

### 18.1 Local (Aspire)

`Nachos.AppHost` wires up:

- the SQL Server 2025 container (custom Dockerfile adding `mssql-server-fts`, persistent volume),
- a Sql2025 dacpac deploy on start (Development only),
- `Nachos.Api` and `Nachos.Worker`,
- either an Azure OpenAI connection (from user secrets or `azd env`) or a **mock AI** resource (`FakeChatClient` and a deterministic embedding generator) for offline development,
- the Aspire dashboard.

### 18.2 Azure (`azd up`)

Bicep in `infra/` (modules like Ignixa's `deploy/azure/modules`) provisions:

| Resource | Notes |
|---|---|
| Resource group, Log Analytics, Application Insights | OTel export via the Azure Monitor distro |
| User-assigned managed identity | Used by both apps. AcrPull, Key Vault Secrets User, Cognitive Services OpenAI User, SQL access. |
| Azure Container Registry | Images built by `azd deploy` |
| Container Apps environment | Workload profile: consumption |
| `nachos-api` Container App | External ingress, min 1 / max N replicas, HTTP scaling |
| `nachos-worker` Container App | No ingress. **Default `minReplicas = 1`**, because the worker hosts timer-driven services (dream scheduler, reconciler, webhook retries) that have no other wake source. Scale-out uses the **KEDA `mssql` scaler** on `dbo.GetDueWorkCount` (see below), or CPU if that scaler is unavailable. Δ (M2, D2 and R7) As shipped the worker scales on **CPU** with `minReplicas = 1`; the `mssql` rule is written but commented out, and `dbo.GetDueWorkCount` is not created, until an owner-approved run verifies R7 (the scaler authenticating with managed identity). |
| Azure SQL logical server + database | **Entra-only auth**, MI as a contained user, serverless General Purpose by default (auto-pause off for the worker) |
| Azure OpenAI / Foundry account | Chat and embedding deployments as parameters, with quota guidance. Δ (M2, Q6) **Not provisioned:** Bicep takes an existing endpoint (`openAiEndpoint`) and deployment names (`openAiChatDeployment`, `openAiEmbeddingDeployment`), and grants the managed identity the Cognitive Services OpenAI User role on the account when `openAiAccountName` is given. With no endpoint both apps get `Nachos__Ai__Mode=Fake` explicitly; a host outside Development with neither an endpoint nor that setting refuses to start. |
| Key Vault (RBAC) | JWT signing secrets, webhook secret |
| (optional) Azure Managed Redis, Front Door/APIM | Disabled by default |

Hooks:

- `postprovision`:
  - Create the SQL contained user for the MI **without a Microsoft Graph lookup**: `CREATE USER [<mi-name>] WITH SID = <clientId as binary>, TYPE = E`, then grant the least-privilege roles.
    - This avoids the requirement for the SQL server identity to hold the Entra **Directory Readers** role, which `FROM EXTERNAL PROVIDER` needs.
    - The hook runs as the Entra admin set by Bicep (the deploying principal).
    - M1 verifies the syntax on a real Azure SQL database. The documented fallback is to assign Directory Readers to the server identity and use `FROM EXTERNAL PROVIDER`.
  - Run `nachos schema upgrade` (auto-safe only).
  - Generate the bootstrap admin key into Key Vault.
- `postdeploy`: smoke `GET /health/ready`.

**Scale-to-zero gate (opt-in, `workerMinReplicas = 0`).** Bicep rejects this setting unless **both** conditions hold:

1. **Every wake source is persisted and counted.** `dbo.GetDueWorkCount` counts each of these, with no in-memory timer acting as the sole trigger:
   - eligible work units;
   - dreams that are due, computed from the persisted per-pair dream state (last activity, new explicit count, last dream); Δ (M5, D35, D40) a dream that is already enqueued is an ordinary work item, so it is a wake source like any other: queue status counts an open dream item as `Pending` (or `InProgress` while its lease is live) **whatever its `AvailableAt`**, so the five-minute delayed deletion refresh (§13) appears as `Pending` in the unfiltered totals on both providers. The finer question "is work truly outstanding?" (an eval drain, a test gate) is answered by `IWorkQueue.CountOutstandingAsync(workspace)`, which uses the store clock and counts every open derivation or other non-dream item, every item under an unexpired lease, and a dream item that is due, but **not** an unleased dream item whose `AvailableAt` is still in the future; dead-lettered and succeeded items are never counted. The observer and sender filters never match a dream item, and a deletion refresh (which has no session) appears only in the unfiltered totals.
   - `WebhookDeliveries` with `NextAttemptAt <= now`;
   - `Pending` embeddings;
   - tombstones past their purge time (Δ (M5) for one a dream left restorable, the end of its window) and dream runs past their retention.
2. **R7 is verified.** ACA's KEDA `mssql` rule authenticates with managed identity.

Until both hold, the worker stays at `minReplicas = 1`.

### 18.3 Azure deployment consent (owner rule, normative)

**Nothing is deployed or provisioned to Azure without explicit, per-occasion consent from the owner (@brendankowitz).** This applies equally to agents, CI, and scripts.

- **Agents never run** any of the following against any subscription unless the owner has approved that specific run in a comment on the issue or PR:
  - `azd up` / `provision` / `deploy` / `down`;
  - `az deployment …`;
  - `az group create|delete`, or any other `az` / ARM / Bicep command that creates, changes, or deletes Azure resources;
  - `sqlpackage /Action:Publish` against an Azure database;
  - pushing images to a registry that an Azure resource pulls from.
  This rule also covers read-only ARM calls that authenticate as the owner (`what-if`, `azd provision --preview`).
- **Approval mechanics:**
  - An approval is an **untagged** owner comment that names the action and the target (environment or resource group).
  - An approval covers one run. A changed action or target needs a new approval.
  - Tagged agent comments can never approve.
- **CI never deploys automatically.** No workflow that touches Azure runs on `push`, `pull_request`, or `schedule`. Any such workflow:
  - is `workflow_dispatch` only;
  - runs in a GitHub Environment named `azure-live` whose **required reviewer is the owner**;
  - authenticates with OIDC federated credentials that the owner configures. Agents never create, store, or rotate Azure credentials or repository secrets.
- Δ (M4) **`evals-live.yml` is the eval path through `azure-live`** (§17, item 4), and the only workflow that runs live evals:
  - It is `workflow_dispatch` only (inputs `corpora`, default `all`, and `levels`, default `low`) and has one job, `live`, in the environment `azure-live`, with job permissions exactly `contents: read` and `id-token: write`.
  - Its **first step** refuses any ref but `refs/heads/main`, before the OIDC login. That step has no `if:` or `continue-on-error`, and no later step has `continue-on-error` or a status function (`always()`, `failure()`, `cancelled()`, `success()`) in its `if:`, so a failed check stops the login, the run and the upload.
  - Inputs reach the run step only through `env:`. The run step sets `NACHOS_EVALS_LIVE_APPROVED: azure-live` (the harness's own last guard) and passes no pricing file, and the results directory is uploaded as the `evals-live-results` artifact.
  - That ref check lives in the workflow revision being dispatched, so it only backs the environment's rules, which are the binding control. Owner actions, **required before the first dispatch** (agents cannot and do not change environment protection or credentials): make the **owner the required reviewer** of `azure-live`, so every job waits for approval before it can request an OIDC token, with **Prevent self-review** cleared (the owner dispatches and approves the same run; with it set, a second required reviewer must approve); restrict its deployment branches to **`main` as the sole rule under "Selected branches and tags"**, so GitHub refuses a job from any other ref; turn **administrator bypass off** ("Allow administrators to bypass configured protection rules" cleared), so no administrator can run a job past those rules; and configure the OIDC federated identity with Azure OpenAI access. The owner also creates the `azure-live` environment variables the workflow reads (listed in `.github/workflows/evals-live.yml` and `test/evals/README.md`). No secret is needed.
  - `eng/ci/Test-WorkflowPolicy.ps1` enforces the file's reviewed profile, and its mutation tests reject, among others, an added trigger, a changed environment, a missing or moved ref check, a bypass of it by a later step, an unpinned action, and `id-token: write` outside the reviewed jobs (the only two are the `docs-site.yml` `deploy` job and the `evals-live.yml` `live` job).
  - Three separate owner acts, none a substitute for another: the **consent comment** (an untagged comment naming the action and the `azure-live` target, per the approval mechanics above), the owner-only **`workflow_dispatch`** (possible once the file is on the default branch), and the owner's **GitHub environment approval** of the waiting `live` job. The comment is not the GitHub approval, and the approval is not the comment. Only the approval is a GitHub control: the consent comment and the owner-only dispatch are this procedure's rules, which GitHub does not enforce (anyone with write access can dispatch; the job still waits for the owner's approval). **Agents neither dispatch nor approve.** The "Running live (owner only)" section of `test/evals/README.md` has the step-by-step owner procedure, including these three acts.
- **What agents and CI may do without consent:** offline checks only. These include `az bicep build`, `bicep lint`, `azd package`, Bicep parameter and schema validation, local Aspire runs, and Docker/Testcontainers. Live LLM calls for evaluations (§17, item 4) use the same `azure-live` gate, through `evals-live.yml` only.
- **Milestone exits that need Azure** (for example M1 `azd up`, M2 "end to end on Azure") are satisfied by an **owner-approved** run. The agents prepare a deployment checklist and the exact commands, then wait.

---

## 19. Observability

- OpenTelemetry traces, metrics, and logs flow through `Nachos.ServiceDefaults` to Azure Monitor. An optional Prometheus `/metrics` endpoint and OTLP exporter are available (Langfuse-compatible for LLM traces).
- **Spans:** HTTP, SQL, every agent run, every tool call, and every LLM call, using GenAI semantic conventions. Spans carry token usage, model/profile, prompt ID/version, and workspace.
  - Δ (M4) **LLM span tags.** The `Nachos.Llm` chat span of each call carries `nachos.agent`, `nachos.workspace`, `nachos.prompt` (`{id}@{version}`, so token use is attributable per prompt version) and `nachos.llm.profile` (the profile that answered, so a fallback link is visible; a single-profile pipeline tags its configured profile, and a fallback chain whose every link failed has no answering profile, so the span has no tag; a fallback stream sets the tag on its first update or on a clean empty completion, so a stream that fails after an update keeps the tag). The caller supplies the first three in `ChatOptions.AdditionalProperties`; the pipeline sets the profile, never the caller. They are written only to the span the call's own OpenTelemetry middleware started, identified by its source instance and parent, never to an enclosing span (such as a dialectic chat span) or to a same-named span from another source. A dialectic request's loop calls are `dialectic@1` and its synthesis and structured retry `dialectic-synthesis@1`.
  - Δ (M4) **Dialectic spans**, on the `Nachos.Dialectic` source: `nachos.dialectic.chat`, one per chat request that reaches `DialecticService` (a request rejected before it, such as a malformed query, scope or `response_format`, has no span), tagged `nachos.agent`, `nachos.workspace`, `nachos.prompt` (the loop's), `nachos.dialectic.level`, and, when it ends, `nachos.dialectic.outcome` and `nachos.dialectic.tool_calls`; and `nachos.dialectic.tool`, one per bound tool invocation, tagged `gen_ai.operation.name` = `execute_tool` and `gen_ai.tool.name`, with `error.type` on an argument error (the call is not marked failed) and an error status on an unexpected exception thrown by the tool invocation itself (argument conversion before it and result rendering after it run outside that catch, so a failure there sets no error status). A call the loop answers itself, with unparsable arguments or for a tool that was not offered, runs no tool and has no tool span. `nachos.dialectic.tool_calls` counts calls as the loop begins to answer them, so it includes those malformed and unknown calls, a call that then throws, and a call in a round the budget drops after execution began, but not a round dropped at its reserve. The chat span has an error status only when its outcome is `failed`; `structured_invalid` throws a `422` and keeps its own outcome, with no error status.
- **Metrics:**
  - `nachos.queue.eligible_units`, `nachos.queue.oldest_age`, `nachos.queue.dead_lettered`
  - `nachos.deriver.facts`, `nachos.dedup.ratio`
  - `nachos.llm.tokens{agent,profile}`, `nachos.llm.cost_estimate`
  - `nachos.conclusions.embedding_pending` (gauge)
  - Δ (M2) Shipped on the `Nachos.Worker` meter: `nachos.queue.dead_lettered` (counter), `nachos.deriver.facts` (counter), `nachos.dedup.ratio` (histogram), and the gauges `nachos.queue.eligible_units` (`{unit}`), `nachos.queue.oldest_age` (seconds, age of the oldest unfinished item) and `nachos.conclusions.embedding_pending` (`{conclusion}`). The gauges are cluster-wide values refreshed once per reconciler tick and reported only by the replica holding the reconciler lease, so sum and max agree. Token usage comes from the GenAI spans and metrics of the `Nachos.Llm` source (`gen_ai.client.token.usage`), not a separate `nachos.llm.tokens`; `nachos.llm.cost_estimate` is not built in M2.
  - `nachos.dream.outcome`, `nachos.webhook.retries`
  - Δ (M5, D12, D30, D31, D43) **Dream telemetry**, deliberately minimal. The `Nachos.Dream` source and meter (registered in `Nachos.ServiceDefaults`, with the name pinned by an architecture test) define exactly one span, `nachos.dream` (one per handled dream lease; tags `type` and `trigger`), and one counter, `nachos.dream.outcome` (tags `type` and `outcome`, one of `succeeded`, `partially_succeeded`, `cancelled`, `deleted`, `failed` and `unknown`). `DreamHandler` emits the first four, taking the value from the typed terminal result of the persisted completion (§10.4); `failed` is emitted by the dead-letter hook; `unknown` is only a read-side classification and is never emitted. A lost lease or a cancelled handler token counts nothing. There is no "scheduled" counter and no tool-call histogram: the per-call `nachos.agent` and `nachos.prompt` tags cover model calls, and each read tool still emits the `nachos.dialectic.tool` span. A partial or cancelled completion also logs a Warning. The outcome is not exposed on any HTTP route (§9.3).
  - Δ (M4) Shipped on the `Nachos.Dialectic` meter: `nachos.dialectic.requests` (counter, `{request}`; tags `level` and `outcome`, one of `answered`, `truncated` (a text answer cut at the model's output limit, returned with a warning), `nothing_read`, `structured_invalid` and `failed`) and `nachos.dialectic.tool_calls` (histogram, `{call}`; tag `level`; the tool calls the loop began to answer per request, counted as for the span above). A request that reaches `DialecticService` counts once, when it ends, as `failed` unless it set another outcome, so one that throws or is cancelled there is never missed; validation before the service is not counted. `structured_invalid` is a `422` for an answer that did not match `response_format`; it throws, yet keeps its outcome rather than `failed`. `Nachos.ServiceDefaults` registers the `Nachos.Dialectic` source and meter with OpenTelemetry beside `Nachos.Llm`.
  - `nachos.schema.version`
- Prompt and message payload capture is **off by default**. When enabled, it is redacted and has a retention setting.

---

## 20. Milestones (build order for the implementation plan)

| M | Deliverable | Exit criteria |
|---|---|---|
| **M1 — Foundation** | Solution skeleton, CPM, ServiceDefaults, Aspire, sqlproj/dacpac + SchemaDeployer, in-memory provider, Workspaces/Peers/Sessions/Membership/Messages CRUD, filter compiler, pagination, error shape, NachosKey + Entra auth, keys route, health, `Nachos.Client` CRUD, **bootstrap CLI (`schema`, `keys`, `grants`; §16)**, Bicep + `azd up` (api only + SQL + KV + MI, hooks run the CLI from source), **README + Starlight docs scaffold + Pages workflow (§22.3)** | CRUD conformance scenarios pass with upstream SDKs. Bicep builds and lints offline. An **owner-approved** `azd up` from a clean clone (§18.3) works with no M2+ artifacts. Docs site builds with zero broken links. |
| **M2 — Memory formation** | Queue/leases/worker host, transactional enqueue, embeddings + reconciler, LLM layer (profiles, fallback, accounting), Deriver, dedup/corroboration, conclusions routes, representation, peer card get/put, peer context, queue status, **`VisibilityPolicy` + negative tests for these consumers (§11.8)** | Deriver produces conclusions end to end locally (Aspire), and on Azure via an owner-approved run (§18.3). Integration tests are green. No M2 read path bypasses `VisibilityPolicy`. |
| **M3 — Recall** | Summarizer, hybrid search (all scopes), session context (hard budget), summaries route, deletion jobs + `W/jobs`, visibility rules extended to search/context/summaries | Context and search conformance pass. Budget property tests pass. Visibility negative tests are green. |
| **M4 — Dialectic** | Peer chat: levels, tools, prefetch, streaming SSE, structured output, evidence; all inputs go through the existing `VisibilityPolicy` | Δ (M4, as built) **SDK conformance, per pinned SDK.** Both pinned SDKs (`honcho-ai` 2.5.1 and `@honcho-ai/sdk` 2.5.1) are **wire-only** for M4 and get **no §20 "SSE/structured conformance pass" claim**: the plain `chat_stream` call (a streaming chat whose text iterator yields the answer) is unconfirmed in both, so it is exercised over raw HTTP as wire-only: both suites run a raw terminal-frame assertion for it. The four confirmed calls, `chat`, `chat_structured`, `chat_evidence` and `chat_stream_evidence` (eight named calls across the two SDKs), passed through the SDKs. The first eval baseline is a **release prerequisite**, not a merge prerequisite. |
| **M5 — Dreaming** | Dream scheduler, omni (deduction → induction), card_refresh, reasoning chain, `schedule_dream` | Eval shows an improvement over M4 on cross-session questions. Δ (M5, D14, as built) **The exit criterion is split.** *Offline evidence (merged):* the `cross-session-dreaming` corpus runs a dream comparison with scripted models (`DreamComparison`, an optional `dream_comparisons` result and a Markdown section), apart from ordinary scoring. It shows that a dream conclusion, with its explicit premises, reaches the dialectic prefetch inside the shared cap (§11.7) and is cited in the evidence of the answer. It is **deterministic wiring evidence only**: it measures no model quality, makes no comparison with M4 and says nothing about how often a pattern holds. The comparison fails the run on a pending queue item, a wrong prefetch or an unused script; the dream-scripted questions are left out of ordinary scoring; a live run skips this corpus, and `--corpus` naming it in a live run is refused with exit `2`. *Live M4-versus-M5 comparison:* **OUTSTANDING**. The criterion is a controlled comparison of M4 and M5 on matched scenarios (the same corpora and questions, the same models and settings), run by the owner with results and cost recorded, and its first result is a **release prerequisite**, not a merge prerequisite (as the M4 baseline is). It is not the same build with and without a dream, and the harness as merged, with its default workflow and settings, does not produce it. The default live run does not schedule a dream: `EvalHost.DreamAsync` is reached only from the offline `DreamComparison`, which refuses every other mode, and `evals-live.yml` runs the ordinary live command, which skips the comparison-only `cross-session-dreaming` corpus. With the default `Dream:*` settings the ordinary corpora do not reach an automatic dream either: the idle gate needs 60 minutes without a new derivation (`Dream:IdleMinutes`), while a live run ingests into a fresh in-process memory and stops the worker as soon as the queue has no outstanding work, within a 30-minute limit; the count gate (`Dream:MinNewExplicit`, 50) depends on what the model derives from corpora of 11 to 13 messages and is not relied on here. Custom settings that lowered the gates would still not make a controlled live arm. A live with-dream arm over scenarios shared with the M4 run therefore needs a scenario set and a procedure the owner decides in a follow-up outside M5; none is provided or approved here, and the gate stays outstanding. Until a comparison is recorded, nothing in this repository claims that dreaming improves answers. |
| **M6 — Parity completion** | Scopes (+ backfill/removal), workspace chat, webhooks (durable), upload, session clone | Full curated conformance suite is green. |
| **M7 — Ecosystem & hardening** | Native MCP server, CLI `inspect`/`mcp` + tool packaging, rate limiting, optional distributed cache, ANN optimization (int-keyed side tables, readiness-gated index creation, recall@k validation; §7.4), surprisal prioritizer (flagged), docs polish + "Deploy to Azure" button (§22.3), NuGet packaging | Upstream MCP tool scenarios also pass against native `/mcp`. Release checklist complete. |

---

## 21. Risks and open questions

| # | Risk / question | Mitigation / proposed answer |
|---|---|---|
| R1 | Exact vector search (the baseline on both platforms) may be slow for large workspace-wide message search. ANN has hard prerequisites: an `int` clustered PK, ≥ 100 rows, and no dacpac deployment. | Search is always pre-filtered (collection/session/time). Cap candidate rows. Benchmark exact search at 1M messages/workspace in M3. The ANN side-table design in §7.4 ships in M7 only if it meets the recall@k threshold. |
| R2 | SQL Server Linux containers lack FTS by default. | Custom dev/test image with `mssql-server-fts` plus the `LIKE` fallback. Azure SQL has FTS. |
| R3 | Clean-room prompts may underperform Honcho's tuned prompts. | Eval harness from M4. Prompt versions are tracked and iterated. |
| R4 | Wire-compatibility drift as Honcho evolves. | Conformance pins the **public** OpenAPI document `https://honcho.dev/docs/v3/openapi.json` (canonical; `docs.honcho.dev/v3/openapi.json` redirects there with the same bytes) (version 3.6.0, raw-bytes SHA-256 `d1b75cea…40060f`). Only a Nachos-generated manifest of interface facts, `test/contracts/honcho-v3-wire.json`, is committed; the raw document never is (§3). Re-pinning is a deliberate commit that regenerates the manifest. A scheduled job may report upstream drift, but it never re-pins automatically. |
| R5 | Tokenizer differences (.NET vs tiktoken) affect budgets and batching. | Count with tiktoken's vocabulary, pattern and merge rule; checked-in tiktoken vectors compare the results. |
| R6 | Azure OpenAI model availability and quota differ by region. | Model/deployment names are Bicep parameters. Fallback profiles. Quota preflight in `azd` hook. |
| R7 | The KEDA `mssql` scaler needs a database identity. Upstream KEDA documents workload identity for mssql from 2.20+, but that does not prove Azure Container Apps exposes this version or auth path. | **Deployment-verification gate in M2.** If ACA supports managed identity for the mssql scale rule, use it. Otherwise scale on CPU with `minReplicas = 1`. **No SQL-login fallback**: the database is Entra-only (§18.2). |
| R8 | Serverless Azure SQL auto-pause conflicts with a polling worker. | Auto-pause is disabled by default. Documented. |
| R9 | **Decided (Cortado + Cedar, PR #1):** should the in-process mode allow the in-memory provider for production "embedded" use? | **No.** In-memory is test/dev only and documented as non-durable. Production in-process hosting requires SQL Server / Azure SQL. `UseInMemory()` logs a warning at startup outside the `Development` environment. |
| R10 | **Decided (Cortado + Cedar, PR #1):** Honcho data import tool? | **Out of scope for M1–M7.** It will be a separately specified follow-up after M6: [#3](https://github.com/brendankowitz/nachos/issues/3). Legacy `/v2` compatibility is tracked separately as [#4](https://github.com/brendankowitz/nachos/issues/4). |

---

## 22. README and documentation site

### 22.1 README (`README.md`, Ignixa style)

The README follows the structure and visual style of `ignixa-fhir/README.md`, with Nachos content. It is created in M1 and refreshed every milestone. Sections, in order:

1. **Centered hero:** a `<div align="center">` block containing:
   - the logo (`docs/assets/nachos-logo.png`, transparent background, about 350 px);
   - the `<h1>` title "Nachos";
   - the bold tagline: "Memory for stateful agents, built on .NET and Azure".
2. **Badge row** (shields.io): .NET 10, Azure Container Apps, SQL Server / Azure SQL, Microsoft.Extensions.AI, NuGet, container image (ghcr.io), License MIT, Docs (GitHub Pages), CI status.
3. **Project status callout:** the reference-implementation status, the clean-room note (MIT, with Honcho v3 API compatibility as a goal), and the note that it is developed with AI agents under manual review.
4. **Overview:** what Nachos is (peers, sessions, conclusions, dialectic), library and server modes, and a link to the docs.
5. **✨ Key Features:** emoji subsections:
   - 🧠 Memory & Reasoning
   - 🔌 Honcho-compatible API
   - ☁️ Azure-native
   - 🧩 Embeddable .NET library
   - 🔐 Security
6. **📦 Deployment:**
   - `azd up` quick path, plus the resources it creates;
   - "Deploy to Azure" button once a compiled ARM template is published (M7);
   - Docker / self-hosted SQL Server 2025.
7. **🛠️ Quick Start (Local Development):** prerequisites; clone → `dotnet run --project src/Nachos.AppHost` (Aspire); a first request with `curl` and with the Python SDK pointed at Nachos.
8. **🧩 Use as a library:** an `AddNachos()` snippet and an `INachosClient` example.
9. **🏗️ Architecture:** the mermaid diagram from §6.1 and a short project table.
10. **📚 Packages / 💻 Tools:** tables of NuGet packages (`Nachos.Abstractions`, `Nachos.Core`, `Nachos.Client`, `Nachos.DataLayer.SqlServer`, …) and the `nachos` CLI.
11. **✅ Compatibility & conformance:** a Honcho v3 route coverage summary, the deviations from §9.4, and a link to the latest conformance results.
12. **🤝 Contributing**, **📄 License** (MIT), and **🙏 Acknowledgments**: credits Honcho / Plastic Labs for the concepts and API design, stating plainly that no source is shared.

README rules:

- Every command shown is exercised by CI or a doc test. No placeholder or future-tense features in the README: it lists what has shipped, with a short "Roadmap" link for the rest.
- Images live in `docs/assets/`.
- Honcho documentation text is never copied (§3).

### 22.2 Documentation site (`docs/site/`, Astro + Starlight)

- **Stack:**
  - [Astro](https://docs.astro.build/) with the **[Starlight](https://starlight.astro.build/)** documentation theme;
  - MDX content;
  - Starlight's built-in Pagefind search;
  - Expressive Code for code blocks;
  - mermaid diagrams rendered at build time via `rehype-mermaid`, so no client-side JS is required;
  - Node LTS, with versions pinned in `docs/site/package.json` and `package-lock.json`.
- **Branding:**
  - Nachos logo and favicon;
  - custom accent palette via a Starlight CSS custom-properties override;
  - light and dark themes;
  - a splash landing page (`template: splash`) with a hero, quick-start tabs (Azure / Docker / Library), and a feature card grid.
- **Information architecture:**
  - *Getting started:* Introduction, Quick start (Aspire), Deploy to Azure (`azd`), Self-host with SQL Server 2025, Use as a .NET library.
  - *Concepts:* Workspaces & peers, Sessions & messages, Conclusions & representations, Peer cards, Summaries & context, Dialectic chat & reasoning levels, Dreaming, Scopes, Visibility.
  - *Guides:* Using the Honcho Python/TS SDKs with Nachos, the .NET client, MCP, Webhooks, Auth (keys and Entra), Configuration reference, Schema upgrades, Observability, Scaling the worker.
  - *Reference:*
    - REST API, generated from the OpenAPI document produced by `Nachos.Api` at build time and rendered with `starlight-openapi`;
    - configuration options, generated from `NachosOptions` XML docs;
    - CLI reference, generated from `nachos --help`;
    - Honcho compatibility matrix and deviations.
  - *Architecture & ADRs:* published from `docs/superpowers/specs/` (excluding `research/`) and future ADRs.
  - *Contributing.*
- **Generated content:** a `dotnet run --project eng/DocsGen` step runs before `astro build`. It writes the OpenAPI JSON, the CLI and options reference pages, and the conformance results into `docs/site/src/content/docs/reference/_generated/`. The build fails if generation fails.
- **Deployment to GitHub Pages:** `.github/workflows/docs-site.yml` does the following:
  - On PRs, it builds the site and runs the link check (`starlight-links-validator`) only.
  - On pushes to `main` (and on `workflow_dispatch`), it builds with `withastro/action` and deploys with `actions/deploy-pages`. It uses the `pages` concurrency group and `pages: write` / `id-token: write` permissions.
  - `astro.config.mjs` sets `site: 'https://brendankowitz.github.io'` and `base: '/nachos'`, both overridable for a custom domain.
  - Publishing is gated on the repository's Pages setting ("GitHub Actions" source). Until it is enabled, the deploy job is skipped and the build still runs.
- **Quality gates** (part of each milestone's Done criteria):
  - the site builds with zero broken internal links;
  - every new public route, option, or CLI command has a reference entry (enforced by generation);
  - every new concept has a Concepts or Guides page;
  - the README feature list is updated.

### 22.3 Delivery

| Milestone | README / docs work |
|---|---|
| M1 | Logo + README skeleton (hero, badges, overview, quick start, library, architecture). Starlight site scaffold with landing page, Getting started, Concepts (workspaces/peers/sessions/messages), auth and schema guides, generated REST/CLI/config reference, and the Pages workflow. |
| M2–M6 | Each milestone adds its concept pages and guides, and updates the README feature list and compatibility table. |
| M7 | MCP guide, "Deploy to Azure" button, polish pass (screenshots, diagrams), and a docs versioning decision. |

---

## 23. References

- Honcho repository and docs: <https://github.com/plastic-labs/honcho>, <https://docs.honcho.dev> (behavioral reference only, per §3)
- Independent cross-check: [`research/2026-10-07-honcho-feature-map-astra.md`](research/2026-10-07-honcho-feature-map-astra.md)
- Microsoft Agent Framework (considered, not adopted in M4; §11.1): <https://learn.microsoft.com/agent-framework/>
- Microsoft.Extensions.AI: <https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai>
- SQL vector data type: <https://learn.microsoft.com/sql/t-sql/data-types/vector-data-type>
- SQL Database Projects (Microsoft.Build.Sql): <https://learn.microsoft.com/sql/tools/sql-database-projects/sql-database-projects>
- DacFx: <https://learn.microsoft.com/sql/tools/sqlpackage/sqlpackage>
- Aspire + Azure Container Apps: <https://aspire.dev/integrations/cloud/azure/configure-container-apps/>
- KEDA MSSQL scaler: <https://keda.sh/docs/latest/scalers/mssql/>
- MCP C# SDK: <https://github.com/modelcontextprotocol/csharp-sdk>
- Astro: <https://docs.astro.build/>, Starlight: <https://starlight.astro.build/>, Astro GitHub Pages deployment: <https://docs.astro.build/en/guides/deploy/github/>
- README style reference (internal): `ignixa-fhir/README.md`
- Ignixa schema-deployment pattern (internal reference): `ignixa-fhir/docs/site/docs/server/configuration.md` § SQL Server Schema Deployment
