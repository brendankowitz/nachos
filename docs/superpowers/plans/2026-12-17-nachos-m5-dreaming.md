# Nachos M5: Dreaming Implementation Plan

> **For agentic workers:** Use the `implement-task-next` skill, one task per task slug (`issue-2-M5-<n>`, for example `issue-2-M5-1`; tracking issue #2), and tick the checkbox steps as you go. Each task states what it **Depends on**. Do not start a task until its **whole** dependency is merged into the integration branch: the dependency's build is green (`dotnet build Nachos.slnx -warnaserror`) and every test it names passes. A partial or interface-only commit never starts a dependent. Before starting, merge the pinned integration SHA that the coordinator names in the task assignment (initially `25a7ca9f80612db4789efc65495053dc9d4ee4e8`) into your branch; nobody rewrites history. Open decisions are in [Owner questions](#owner-questions); every question has a default that this plan already applies.

**Goal:** Ship the Dreamer (spec §20, M5), on top of the M4 dialectic:

- a worker-hosted `DreamScheduler` that enqueues an automatic `omni` dream for a peer pair when all three gates hold (§11.10);
- the `omni` dream (Deduction, then Induction) and the `card_refresh` dream, both run by tool-using specialist agents whose writes are validated on the server and fenced by the work lease;
- `POST /v3/workspaces/{w}/schedule_dream` (`204`), replacing its `501`;
- the reverse (derived) reasoning-chain query, returned by the M4 `get_reasoning_chain` tool and the dialectic prefetch;
- unsupported-conclusion tombstoning that reaches a fixpoint on deletion, plus the `card_refresh` it enqueues (§13);
- the deriver's corroboration citation union (§9.4 item 14);
- the `Succeeded` / `PartiallySucceeded` outcomes (§10.4);
- offline evaluative evidence (cross-session and dream scenarios with a deterministic with/without-dream comparison), the M5 docs, and the spec amendments.

**Architecture:**

- **Dreams are work items, not a new subsystem.** A dream is one `WorkItems` row (`TaskType = Dream`, key `dream:{type}:{ws}:{observer}:{observed}`, §10.1) whose JSON payload carries the request and its durable progress. It is leased, fenced, retried, dead-lettered and counted by the existing queue. The scheduler and the API only *enqueue*.
- **One new store seam, `IDreamStore`,** owns the producer side (admitted, serialized, dedupe-aware enqueue; candidate paging), the fenced **begin** (the one place an idle dream is cancelled) and the fenced dream **commit**. `IConclusionStore` gains one read (`ListDerivedFromAsync`) and `DerivationChanges` gains one optional field (`CorroborationSources`). Both providers implement everything; the InMemory store is the behavioural reference (§7.3).
- **Agents reuse the M4 building blocks, not the M4 loop.** The dream agents get their own small `DreamAgentLoop` and `DreamToolset` (the M4 `DialecticService` loop is private and `DialecticToolset` rejects names outside `DialecticToolNames.All`). They reuse `InputBudget`, `ModelInputRendering`, `BoundDialecticTool` (read tools only), `ToolProjection`, `AgentCallTags` (telemetry `nachos.agent` and `nachos.prompt`), `FallbackPin`, `ScriptedChatClient` and the fake AI. No Agent Framework (§11.1, M4 D1): plain `AIFunction`s keep a later adoption possible (Q1).
- **Mutations are staged, validated, then committed.** A specialist's mutation tools validate against the stores (source existence, collection ownership, level rules, visibility) and stage changes in memory. After each specialist the run makes **one fenced commit** (`IDreamStore.CommitAsync`) that also records the finished phase in the item's payload. Nothing a model says reaches storage except through that commit.
- **Gates are pure, state is stored.** The scheduler needs no in-memory state beyond its timer: a candidate scan reads `Collections.NewExplicitCount`, `LastActivityAt` and `LastDreamAt` (the seam M2 left) plus whether the pair has a derivation still pending, and a pure `DreamGate` evaluates the gates against the clock. "New activity cancels a pending automatic idle dream" is enforced inside `IDreamStore.BeginAsync`, a fenced admission that runs before the first model call (D7, D21).
- **Schema is additive and AutoSafe.** One new nonclustered index on `Collections` (a `Create` of an index is AutoSafe in `DeployReportClassifier`). No table or constraint alteration; `PartiallySucceeded` is recorded as a succeeded item with a canonical reason text (D2, D23). The InMemory provider matches behaviour exactly.

**Tech Stack:** .NET 10, ASP.NET Core minimal APIs, `Microsoft.Extensions.AI` (`IChatClient`, `AIFunction`), EF Core with raw SQL on SQL Server (sqlproj/dacpac), xUnit, Testcontainers SQL Server, `ScriptedChatClient` and `FakeChatClient` for deterministic model behaviour.

**Spec:** [`../specs/2026-10-07-nachos-design.md`](../specs/2026-10-07-nachos-design.md) §20 (M5), §4.2, §7.2, §7.3, §8, §9.3, §9.4 (items 13 and 14), §10.1, §10.4, §10.5, §11.1, §11.7, §11.8, §11.10, §13, §13.1, §17, §18, §19. Roadmap: [`2026-10-07-nachos-roadmap.md`](2026-10-07-nachos-roadmap.md). Previous milestone: [`2026-12-11-nachos-m4-dialectic.md`](2026-12-11-nachos-m4-dialectic.md). Wire manifest: `test/contracts/honcho-v3-wire.json` (Honcho 3.6.0). Tracking issue: #2.

**Stacking:** The M5 pull request is stacked on the M4 branch `personal/bkowitz/nachos-full-design` (#44) while #38 and #44 are unmerged. Authors branch from the pinned base `25a7ca9f80612db4789efc65495053dc9d4ee4e8` (or the integration SHA the coordinator names) and merge newer pinned SHAs into their branch. The parent publishes from `personal/bkowitz/nachos-m5` and retargets `main` once #38 and #44 merge. Nothing in this plan edits history, deletes branches or creates worktrees.

---

## Global Constraints

- **Clean-room.** Behaviour is specified from Honcho's **public documentation and wire schema only**. No Honcho source, SDK internals or prompt text is read, quoted or paraphrased. Dream prompts are written from Nachos requirements and carry an authorship line in their front matter (like the M2 and M4 prompts under `src/Nachos.Core/<Area>/Prompts/*.v1.md`).
- **Public-doc evidence** (verified verbatim from the public pages on 2026-12-17; the page `core-concepts/dreaming` is a 404, the dreaming page is `features/advanced/dreaming`):
  - Dreaming (`https://honcho.dev/docs/v3/documentation/features/advanced/dreaming`):
    - "A dream cycle runs two specialized agents in sequence" (Deduction, then Induction).
    - "Inductive conclusions require evidence from at least two source conclusions".
    - "At least 50 new conclusions have been created since the last dream for that peer representation."
    - "At least 8 hours have passed since the last dream for that peer representation."
    - Idle timer: "a timer is set (default: 60 minutes) that waits for user inactivity. If new messages arrive during the waiting period, the pending dream is cancelled and the timer resets."
    - "Manual dreams bypass the threshold and cooldown checks, but are still subject to deduplication--if a dream is already pending or in progress for the same peer representation, the request is a no-op."
    - "Dreams operate at the **peer representation** level--specifically, a (workspace, observer, observed) tuple."
    - Safeguards: "No concurrent dreams", "No duplicate pending dreams", and "Cancellation on new activity: When new messages arrive for a peer, any pending (not yet started) dream for that peer is cancelled."
    - "Dreaming is an experimental feature under active development."
  - Schedule Dream API reference:
    - "Manually schedule a dream task for a specific collection."
    - "This endpoint bypasses all automatic dream conditions (document threshold, minimum hours between dreams)"
    - "Currently this endpoint only supports scheduling immediate dreams."
    - Responses `204` and `422`. `ScheduleDreamRequest` requires `observer` and `dream_type`; `observed` "defaults to observer if not specified"; `session_id` "Session ID to scope the dream to if specified"; `rebuild` is "card_refresh dreams only: rebuild the peer card from the current conclusions, without injecting the existing card (use after removals)". `DreamType` is `omni` or `card_refresh`.
  - Reasoning concepts (`https://honcho.dev/docs/v3/documentation/core-concepts/reasoning`): "the **Deriver** extracts explicit and deductive conclusions from incoming messages as they arrive, and the **Dreamer** periodically revisits stored conclusions to consolidate them and draw inductive conclusions across patterns spanning multiple messages."
  - The M4 plan's verified quotes (chat, platform reference, filters, structured outputs, streaming) stay in force and are cited by reference, not repeated.
  - The public dream-run endpoints (`dreams/list`, `dreams/{run_id}`) are documented but are **not** part of spec §20 M5; they stay `501` (D4, Q2).
- **No live LLM, no Azure.** No task makes a live model request, deploys, sets `NACHOS_EVALS_LIVE_APPROVED`, or dispatches `evals-live.yml`. Every test uses `ScriptedChatClient` or the fake AI. `eng/ci/Test-WorkflowPolicy.ps1` and `LiveGuard` are untouched.
- **Schema.** Only additive, AutoSafe sqlproj/dacpac changes (D1), checked by the deploy-report classifier test. Every behaviour has a matching InMemory implementation and the same contract tests run against both providers (§7.3). A null `LastActivityAt` or `LastDreamAt` is **insert-only**: only collection creation leaves it null and no update path writes null over a set value (pinned by `DreamStoreContractTests.NullTimestampsAreInsertOnly`).
- **Visibility.** Every new memory read goes through `VisibilityPolicy` (§11.8): the dream tools, `get_recent_conclusions`, the reverse chain query and the prefetch. Dream agents read **as the observer** (M4 D8). A dream's own context never contains data the observer could not read through the API.
- **Admission and fencing.** Every write is made under the §13.1 barrier. A producer (`ScheduleAsync`, the deletion enqueue) takes the workspace row (S), then a named session row (S) when it names one, then its item locks. A worker write (`BeginAsync`, `CommitAsync`) first proves its lease, then takes `WriteAdmission.AdmitWorkerAsync`. Lock order is lease rows, workspace, sessions, child rows (items). A lost lease (`LeaseLostException`) stops the handler silently. A write under a `Deleting` resource is discarded and completes the item `Succeeded` with reason `resource_deleted`.
- **No stubs as features.** Anything `501` stays documented as `501`; no endpoint, tool or option ships that does nothing (a tool that exists is wired, validated and tested).
- **Interfaces flow forward.** Abstractions (A) → stores (A) → Core/Hosting (B) → Api/Client/evals/docs (C). No task adds a reference from a lower layer to a higher one (`Nachos.Architecture.Tests` guards this).
- **Docker.** Only tasks marked `Docker: yes` need it (SQL Server contract tests via Testcontainers, the AppHost smoke). Everything else runs without Docker. Local DB prefix, when a task needs a throwaway database: `salsa_<guid>`; this plan does not expect to need it.
- **Coding standards.** Sealed classes, one constructor, `CancellationToken ct` last, `IReadOnlyList<T>` on public signatures, nullable annotations on, one major type per file, comments explain why, no placeholder markers in code or docs, errors via the existing `NachosException` hierarchy.
- **Out of scope for M5 (stated, not deferred silently).** M6 and M7 work, `POST W/chat` (stays `501`), `dreams/list` and `dreams/{run_id}` (stay `501`), scope session removal, any change to `StrictJsonData` (D17) and any benchmark project work.

---

## Ownership and sequencing

Three authors work in parallel on **disjoint exact file lists**. A file appears under exactly one author. Cross-author needs are met by Task 1, which lands first and whole.

```
Task 1 (A: contracts, dream store, enqueue, cascade) ──┬── Task 2 (A: chain, corroboration, deletion stores)
                                                       ├── Task 3 (B: options, gate, scheduler) ──┐
                                                       ├── Task 4 (B: agent framework) ───────────┼── Task 5 (B: handler + omni) ── Task 6 (B: card_refresh)
                                                       └── Task 11 (C: schedule_dream API/client)  │                                      │
Task 2 ──┬── Task 7 (B: deletion behaviour, end to end)                                         │                                      │
         ├── Task 8 (B: derived chain + prefetch) ────────────────────────────────────┐          │                                      │
         └── Task 9 (B: corroboration union; also needs Task 3) ─────────────────────┤          │                                      │
Task 10 (B: Reconciler guard)  (independent; starts at once)                          │          │                                      │
Tasks 5, 6, 8 ── Task 12 (C: offline evals) ── Task 13 (C: docs, AppHost smoke, spec amendments; needs 1 to 12)
```

- **Author A: Abstractions and data layer** (Tasks 1, 2). Owns exactly:
  - `src/Nachos.Abstractions/**` **except** `src/Nachos.Abstractions/INachosClient.cs`;
  - `src/DataLayer/**`;
  - `test/Nachos.Testing/**` (the new contract classes and the files named in Tasks 1 and 2);
  - `test/Nachos.DataLayer.InMemory.Tests/**`, `test/Nachos.DataLayer.SqlServer.Tests/**`, `test/Nachos.Abstractions.Tests/**`.
- **Author B: Core, Hosting, Worker** (Tasks 3 to 10). Owns exactly:
  - `src/Nachos.Core/**` **except** `src/Nachos.Core/NachosService*.cs`;
  - `src/Nachos.Hosting/**`, `src/Nachos.Worker/**`, `src/Nachos.ServiceDefaults/**`;
  - `test/Nachos.Core.Tests/**`, `test/Nachos.Worker.Tests/**`, `test/Nachos.Architecture.Tests/**`.
- **Author C: Api, Client, evals, docs, spec** (Tasks 11 to 13). Owns exactly:
  - `src/Nachos.Api/**`, `src/Nachos.Client/**`;
  - `src/Nachos.Core/NachosService*.cs` and `src/Nachos.Abstractions/INachosClient.cs` (A must not touch either);
  - `test/Nachos.Api.Tests/**`, `test/Nachos.Client.Tests/**`, `test/Nachos.AppHost.Tests/**`, `test/Nachos.DocsGen.Tests/**`, `test/evals/**`;
  - `docs/**`, `README.md`, `eng/DocsGen/**`.

**One stated cross-ownership exception.** Adding `IDreamStore Dreams { get; }` to `IMemoryStore` breaks every wrapper that forwards the store's members. Task 1 therefore edits exactly one line (`public IDreamStore Dreams => inner.Dreams;`, or `_inner.Dreams` where the field is `_inner`; in `ObservedStore` the same forward) in five files that sit in other authors' directories:

- `test/Nachos.Core.Tests/Worker/ObservedStore.cs` (B),
- `test/Nachos.Api.Tests/Auth/AdmissionReplayTests.cs` (inner `CountingStore`, C),
- `test/Nachos.Api.Tests/IdempotencyTests.cs` (inner `CountingStore`, C),
- `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs` (C),
- `test/evals/Nachos.Evals/FailedEmbeddingsStore.cs` (C).

This cannot collide: no B or C task starts until Task 1 is merged, and the build is red without the lines. No other implementer or decorator of `IMemoryStore` exists (Task 1 Step 1 re-checks with a search and lists any more in its PR).

**Parallel-start rules**

1. Task 1 lands first and whole (build green and its named tests passing). Until it merges, only Task 10 (independent) may start. Author C may prepare the synthetic corpus JSON of Task 12 offline but opens no pull request until Tasks 5, 6 and 8 are merged.
2. After Task 1: Tasks 2, 3, 4 and 11 start in parallel. Task 5 starts when Tasks 3 and 4 are merged. Task 6 starts when Task 5 is merged. Tasks 7 and 8 start when Task 2 is merged. Task 9 starts when Tasks 2 and 3 are merged.
3. Task 12 (C) starts when Tasks 5, 6 and 8 are merged. Task 13 (C) is last and is the **only** task that edits the spec file.
4. A shared-file collision is a plan bug: if an author needs a file owned by another author, they stop and ask the coordinator rather than editing it. Files edited by two tasks of the same author (`DeriverService.cs`, `NachosDreamerBuilderExtensions.cs`) are sequenced by the dependency lines.

**Spec amendments: section → owning task.** Tasks 1 to 12 do **not** edit the spec; each records its Δ text in its PR description under the D-row it resolves. Task 13 is the one downstream documentation task that writes all of them into `docs/superpowers/specs/2026-10-07-nachos-design.md`.

| Spec § | Owner | Content (D-rows) |
| --- | --- | --- |
| §4.2 | Task 13 | Reasoning-chain row: M5 ships the derived direction and the prefetch includes it (D9) |
| §7.2 | Task 13 | One additive index on `Collections`; `LastDreamAt` now written by dreams; insert-only nulls (D1, D20) |
| §8 | Task 13 | `Dream` deployment section keys (D6) |
| §9.3 | Task 13 | `schedule_dream` implemented with `204`, `404`, `422`; `dreams/list` and `dreams/{run_id}` stay `501` (D4, D24) |
| §9.4 items 13, 14 | Task 13 | Corroboration citation union shipped; known gap closed (D10) |
| §10.1 | Task 13 | Dream payload, started marker, per-trigger dedupe and promotion, per-phase progress (D3, D5, D22) |
| §10.4 | Task 13 | `PartiallySucceeded` encoding, canonical reasons, cancelled and deleted completions (D2, D23) |
| §10.5 | Task 13 | `DreamScheduler` shipped, what triggers it (D7) |
| §11.7 | Task 13 | Dream agent names, tools and caps (D8) |
| §11.10 | Task 13 | Gate evaluation, derivation-pending block, cancel rule, counter semantics (D5, D7, D20, D21, D25) |
| §13, §13.1 | Task 13 | Fixpoint tombstoning, the delayed `card_refresh`, its admission and serialization (D11, D26) |
| §18, §19 | Task 13 | Dream work counted as due work; `Nachos.Dream` meter and span (D12) |
| §20 | Task 13 | M5 row: shipped scope, exit criterion split into offline evidence (merged) and the owner-run live comparison (outstanding) (D14) |

---

## Review Focus

Reviewers check these first. Each item is pinned by named tests; a reviewer who finds a gap here asks for a new failing test, not a comment.

1. **Visibility on every dream read.** `DreamToolsVisibilityTests.EveryReadToolFiltersThroughPolicy`, `DerivedChainVisibilityTests.ReverseQueryHidesDisallowedSessions`, `DreamAgentContextTests.ContextNeverIncludesInvisibleMemory`.
2. **Fencing, admission and lease loss.** `DreamStoreContractTests.CommitWithLostLeaseWritesNothing`, `BeginWithLostLeaseThrows`, `CommitUnderDeletingResourceIsDiscarded`, `ScheduleForDeletingWorkspaceConflicts`, `DreamHandlerTests.LeaseLostStopsSilently`.
3. **Scheduler gates, derivation-pending block and the cancel rule.** `DreamGateTests.AllThreeGatesMustHold`, `DreamGateTests.PendingDerivationBlocksDue`, `DreamStoreContractTests.PendingDerivationIsScopedToObservedSenderAndObserverSnapshot`, `DreamStoreContractTests.BeginCancelsIdleItemWhenActivityAdvanced`, `DreamStoreContractTests.BeginCancelsIdleItemWhileDerivationPending`, `DreamHandlerTests.CancelledIdleDreamCallsNoModel`, `DreamGateTests.DreamGeneratedConclusionsNeverCount`.
4. **A manual request survives idle cancellation and predecessor recovery.** `DreamStoreContractTests.ManualPromotesPendingIdleItem`, `ManualOntoLeasedUnstartedItemPromotes`, `PromotedItemSurvivesIdleBegin`, `ManualRebuildOntoStartedCardRefreshInsertsSuccessor`, `SuccessorIsLeasedSeparatelyFromStartedItem`, `SqlDreamConcurrencyTests.RacingScheduleAndBeginNeverLosesAManualRequest`.
5. **Deletion enqueue admission and race.** `DeletionContractTests.PurgeEnqueuesOneDelayedCardRefreshPerPair`, `PurgeEnqueuesNothingForAWorkspaceBeingDeleted`, `WorkspaceDeletionPurgesPendingRefresh`, `DeletionPurgeContractTests.DeletionDedupePreservesManualRebuild`, `SqlDreamConcurrencyTests.ConcurrentSessionPurgeAndWorkspaceAcceptanceRace`.
6. **Server-side validation of mutation tools.** `DreamMutationToolTests.DeductiveRequiresExistingSource`, `InductiveRequiresTwoDistinctSources`, `SourcesFromAnotherCollectionAreRejected`, `DeleteRequiresOutdatedOrSupersededReason`.
7. **Peer-card policy binds agents only.** `PeerCardPolicyTests.AgentCardCapsAtFortyEntries`, `EveryEntryNeedsACategoryPrefix`, `ScheduleDreamEndpointTests.PutCardStaysUnchecked`, `CardRefreshHandlerTests.RebuildStartsFromAnEmptyCard`.
8. **Outcomes and progress.** `DreamOutcomesTests.ClassifiesEveryCanonicalError`, `OmniHandlerTests.OneSpecialistFailingIsPartiallySucceeded`, `OmniHandlerTests.BothSpecialistsFailingFailsTheItem`, `OmniHandlerTests.RetryAfterLeaseLossSkipsCommittedDeduction`, `DreamStoreContractTests.CardConflictIsAddedToPartialReasons`.
9. **AutoSafe schema and provider parity.** `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe` plus every `DreamStoreContractTests`, `ConclusionCascadeContractTests` and `ConclusionChainContractTests` method running on both providers.
10. **Deletion fixpoint.** `DeletionContractTests.DerivedOfDerivedChainTombstonesToFixpoint`, `ConclusionCascadeContractTests.CascadeIsBoundedAndFailsLoudly`.
11. **Corroboration union.** `M3StoreContractTests.CorroborationMergesSourceMessageIdsInOrder`, `CorroborationCitationTests.CorroboratedFactCitesAllItsSourceMessages`.
12. **Derived chain and prefetch.** `GetReasoningChainToolTests.DerivedDirectionWalksConclusionsFromPremise`, `DialecticPrefetchTests.PrefetchEmbedsTheQueryOnce`.
13. **Wire and route registration.** `WireCoverageTests`, `ScopeMatrixTests`, `OpenApiContractTests`, `OpenApiPathParameterTests` (Task 11 reruns each by name).
14. **Evidence honesty.** `DreamComparisonTests.WithDreamArmSurfacesDreamConclusions` proves *wiring* offline; the docs and the Done checklist never describe it as a quality result.

---

## Spec-vs-code divergences (resolved by this plan)

| # | Spec or Honcho docs say | Code on the pinned base | Plan |
| --- | --- | --- | --- |
| D1 | §7.2: `Collections` carries the dream counters; §11.10 scans them every cycle | Columns exist, nothing reads them; no index serves a scan by count | One additive nonclustered index `IX_Collections_DreamDue (NewExplicitCount) INCLUDE (LastActivityAt, LastDreamAt)` (`Create` of an index is AutoSafe). No other schema change. The "nothing reads them yet" comment in `Collections.sql` is corrected. |
| D2 | §10.4: `PartiallySucceeded` is a status | `WorkItems.Status` CHECK allows 0 to 3; widening it alters an existing constraint and is **not** AutoSafe | `PartiallySucceeded` is stored as Status `Succeeded` with the canonical `Error` text in D23. `DreamOutcome` is the domain enum and the `nachos.dream.outcome` tag value (Q3). |
| D3 | `DerivationChanges` comment: a lease without items names a dream | Dreams need a payload, `AvailableAt`, a pending dedupe and progress that survive restarts | Dreams are enqueued `WorkItems` with a JSON payload. The comment is corrected in Task 2. |
| D4 | Honcho exposes `dreams/list` and `dreams/{run_id}` with run records | Both are in `NotImplementedEndpoints`; spec §9.3 lists only `schedule_dream` for M5 | Stay `501` and documented as such. A run history needs its own store and schema (Q2). `W/jobs` is unchanged: it lists deletion jobs only, and dream items never appear in it (`JobsEndpointListsNoDreamItems`). Only `schedule_dream` leaves the `501` list. |
| D5 | Docs: manual dreams are deduplicated against pending **or in-progress**; automatic dreams cancel on new activity; "No concurrent dreams" | Nothing | Triggers by type: `omni` is `Manual` or `Idle`; `card_refresh` is `Manual` or `Deletion` (`DreamRequest` rejects other pairs, and `Rebuild` on `omni`). The payload carries a `started_at` marker, set by `BeginAsync` under a row lock. SQL does not record which item a lease claimed, so this marker is the durable "started" fact. Dedupe (all inside the serialized admission of D26): **Idle** is a no-op while any open (pending, leased or started) item of the unit exists. **Manual omni**: an unstarted item (pending or leased) is *promoted* in place (`trigger = manual`, `AvailableAt = min(existing, now)`); a started item makes it a no-op. **Manual card_refresh**: an unstarted item is promoted (to `manual`, `rebuild |= requested`, `AvailableAt = min`) unless it already satisfies the request (then no-op); a started item satisfies a non-rebuild request (no-op) and any request when it is itself a rebuild; otherwise a pending manual successor is inserted and retained (never idle-cancelled; the lease serializes it behind the started item). **Deletion** (`card_refresh`): no-op while an unstarted item exists (so a manual rebuild is preserved untouched); behind a started item only, a delayed pending item is inserted. Because `BeginAsync` and promotion serialize on the item row and `BeginAsync` returns the authoritative post-promotion request, either order is consistent. Units are per type (`dream:omni:…` and `dream:card_refresh:…` are different keys), so an omni dream and a card refresh of one pair may overlap; card writes are compare-and-set (`ExpectedCardUpdatedAt`) and conclusion inserts are idempotent, which is why the overlap is safe. |
| D6 | §8 lists a `Dream` deployment section; §11.10 gives the defaults | `NachosOptions` has only the per-resource `dream` configuration | New `DreamOptions` bound from top-level `Dream` (like `Deletion`): `MinNewExplicit` (50), `IdleMinutes` (60), `MinIntervalHours` (8), `ScanIntervalSeconds` (60), `CandidateBatchSize` (200), `MaxToolRounds` (12), `MaxInputTokens` (32000), `MaxDeletionsPerSpecialist` (25). The deletion refresh delay is the fixed constant `DreamDefaults.DeletionRefreshDelay` (5 minutes), not an option (Q8), because direct conclusion deletion has no options access. Validated at start-up (Q4). |
| D7 | §10.5: scheduler "also triggered by deriver completions"; §11.10: new activity cancels a pending idle dream | No scheduler | `DreamScheduler` runs on a timer and is nudged (`IDreamTrigger.Poke()`) by the deriver handler after each commit. The scheduler enqueues an idle `omni` only when all gates hold. Cancellation is **inside `IDreamStore.BeginAsync`**, a fenced admission before the first model call or mutation: for a not-yet-started `Idle` item it completes the item `Succeeded` with `cancelled_new_activity`, writes nothing and consumes no counts, when `LastActivityAt` is later than the item's `enqueued_at` **or** the pair has a derivation pending (D21). A started item (retry or resume) is never cancelled. The scheduler re-evaluates on later scans. |
| D8 | §11.7: specialists `DeductionSpecialist`, `InductionSpecialist`, `CardRefreshSpecialist` | None | Agent names `dream-deduction`, `dream-induction`, `dream-card-refresh` (the `nachos.agent` tag), prompt ids `dream-deduction.v1` and so on (Q5). Tools: discovery `get_recent_conclusions`, `search_conclusions`, `search_messages`; Deduction mutations `create_deductive_conclusions`, `delete_conclusions`, `update_peer_card`; Induction mutations `create_inductive_conclusions`, `update_peer_card`; `card_refresh` has `search_conclusions`, `search_messages`, `update_peer_card`. Contradictions are recorded through `create_deductive_conclusions` with `kind = "contradiction"` (level 3). `confidence` `high`/`medium`/`low` maps to stored `0.9`/`0.6`/`0.3`. |
| D9 | §4.2: the chain walks premises only until M5 | `get_reasoning_chain` returns premises (BFS); prefetch of higher levels is empty in practice | `IConclusionStore.ListDerivedFromAsync` (reverse `ConclusionSources` query; the existing `IX_ConclusionSources_Source` serves it). `get_reasoning_chain` gains `direction` (`premises` default, `derived`, `both`). Prefetch includes derived conclusions of the retrieved explicit ones. Required in M5. |
| D10 | §9.4 item 14: corroboration citation union is a known gap, to be fixed with the M5 deriver work | Corroboration only bumps `TimesDerived`; `DeduplicationResult.Corroborations` is ids only | `DerivationChanges.CorroborationSources` (optional, additive): the stores merge an ordered, de-duplicated union into `InternalMetadata.source_message_ids` in the same fenced commit. `NewConclusion.SourceIds` and `PeerCardRecord.UpdatedAt` already exist on the pinned base (confirmed; no extension needed). |
| D11 | §13: unsupported conclusions are tombstoned and a `card_refresh` is enqueued | M3 tombstones one level of dependents (`SqlDeletionStore.TombstoneDependents`, "tombstoning does not cascade") and enqueues nothing | The shared `ConclusionSupportCascade` (Task 1) repeats to a fixpoint. Session purge steps and direct `IConclusionStore.TombstoneAsync` use it (Task 2) and enqueue one delayed (`DreamDefaults.DeletionRefreshDelay`), pending-deduplicated `card_refresh` per affected `(observer, observed)` pair, inside the same transaction, through the shared `DreamEnqueue` (D26). Scope session removal stays M6. |
| D12 | §18 counts due work; §19 lists `nachos.dream.outcome` | Dream items are ordinary `WorkItems` | Pending dream items already count as due work (pinned by a test, not new code). New `Nachos.Dream` source and meter: `nachos.dream.outcome` (counter, tags `type`, `outcome`), `nachos.dream.scheduled` (counter, tag `trigger`), `nachos.dream.tool_calls` (histogram, tag `agent`); a `nachos.dream` activity. Registered in `Nachos.ServiceDefaults`; the Architecture test that pins the shared source names gains the dream name. |
| D13 | M4 D14: fake AI throws unless the agent is deriver, summarizer or dialectic | Same | `FakeChatClient` answers the three dream agents deterministically (no tool calls, final text "no changes"), so the AppHost smoke completes a dream without a provider. |
| D14 | §20 M5 exit: "Eval shows an improvement over M4 on cross-session questions" | Evals harness is offline-scripted plus owner-gated live (M4 D17) | Owner proxy decision 2026-12-17 (D-12): M5 merges on **offline evaluative evidence** (cross-session and dream scenarios, deterministic with/without-dream comparison). The live improvement is **OUTSTANDING**, an owner-run controlled comparison on identical scenarios and a release prerequisite. No agent ever claims it. |
| D15 | M4 follow-up: Reconciler timer with invalid intervals | `AddNachosWorker` already validates `Interval > 0` and `MaxInterval >= Interval` with `ValidateOnStart`; `ReconcilerService` trusts the options when built directly | Keep registration validation; add a construction guard in `ReconcilerService` so a directly built service never calls `Task.Delay` with a non-positive delay. Pinned by failing-first tests (Task 10). |
| D16 | M4 follow-up: first chunk of a query embedded twice | `DialecticService.PrefetchAsync` calls `RankAsync` for explicit and for higher levels; each embeds the same query | Embed once, pass the vector through an optional pre-embedded vector on `RepresentationQuery` (Task 8). |
| D17 | M4 follow-up: `StrictJsonData.ToCanonical` clones each number element | `TryReadElement` does `JsonValue.Create(element.Clone())` per `Number` | **Out of scope for M5; no code, test or benchmark.** The detached clone preserves the digits as written, which canonical comparison needs, and no measurement shows it on a hot path. The decision (keep) is recorded here; the owner may open a follow-up issue if a measurement ever shows cost (Q7). |
| D18 | Honcho: manual dreams bypass threshold and cooldown only | No manual path | Manual dreams ignore the three gates and are not idle-cancelled. They are rejected with `422` when the resolved configuration has `reasoning.enabled = false` or `dream.enabled = false` (Q10). `W/chat` stays `501`. |
| D19 | Honcho card behaviour: the Deduction phase edits the card one entry at a time | `IPeerCardStore.SetAsync` replaces the whole card | The `update_peer_card` tool takes the full proposed `entries` list and the policy validates the whole list (at most 40; each prefixed `IDENTITY:`, `ATTRIBUTE:`, `RELATIONSHIP:` or `INSTRUCTION:`). The prompts instruct one-change-at-a-time edits. `PUT P/card` stays unchecked. |
| D20 | Scheduler counts "new explicit conclusions" | `NewExplicitCount` and `LastActivityAt` are written only by the Deriver commit (`SqlConclusionStore`, `InMemoryConclusionStore`) | Same: only deriver-inserted explicit conclusions count; dream commits never touch `NewExplicitCount` upward or `LastActivityAt`. A completed `omni` dream subtracts the count it snapshotted at first start (clamped at zero) instead of resetting, and sets `LastDreamAt`. **Cancelled and deleted completions consume no counts and do not set `LastDreamAt`.** `card_refresh` moves no gate. Conclusions created through the public API do not count (Q4). |
| D21 | §11.10: idle gate on user activity | `LastActivityAt` advances only when a derivation **succeeds**, so a message still queued (or retrying) for the pair is invisible to the gate | `DreamCandidate.HasPendingDerivation` and the same check inside `BeginAsync`: true when a representation work item (`TaskType` 1, `Status` 0 or 1, i.e. pending, leased or retrying) in the workspace has a message **sent by the observed peer** whose payload `observers` snapshot contains the **observer**. Self (`observer = observed`) is the case where the sender is the observed peer and lists itself. An item sent by B observed by A blocks `(A, B)` but not `(A, A)`, `(B, B)` or `(B, A)`. Dead-lettered and succeeded items do not block. It makes the gate not-due and cancels an unstarted idle dream; it never blocks a manual dream. |
| D22 | §10.4: retries must not redo committed work | An omni run is two commits | Each fenced commit records `phase_done` (`deduction`, `induction`) in the payload in the **same** transaction as the phase's writes; `BeginAsync` returns the committed phases and the handler skips them after a retry or lease loss. `started_at` and the count snapshot are persisted on first start, so a retry subtracts the original snapshot. |
| D23 | §10.4 outcomes | Only `Succeeded` and `resource_deleted` are encoded | The persisted item always ends `Status = Succeeded` and `Error` is canonical: `null` = Succeeded; `partially_succeeded:<reasons>` with reasons a sorted comma list from `{card_conflict, deduction_failed, induction_failed, tool_round_cap}` = PartiallySucceeded; `cancelled_new_activity` = Cancelled; `resource_deleted` and the existing `superseded_by_workspace_deletion` = Deleted. `DreamOutcomes.Classify(string?)` (Abstractions) is the only reader. Provider-side test inspection uses `DreamStoreContractTests.ReadDreamItemsAsync` (a test-side read per provider; see Task 1). Production visibility is telemetry and logs only (`nachos.dream.outcome`); `W/jobs` is unchanged. |
| D24 | Honcho docs list `204` and `422` for `schedule_dream` | Wire manifest agrees; Nachos peers and sessions are looked up by name | Documented choices, each with a default (Q10, Q11): `204` on success and on a deduplicated no-op; `404` for an unknown peer or session (as every other workspace route); `422` for a missing or invalid field, for `rebuild = true` with `omni` (docs say `rebuild` is a `card_refresh` option), and for a resolved `dream.enabled = false` or `reasoning.enabled = false`. The OpenAPI document lists `204`, `404` and `422` (plus the shared auth statuses) and the route is at the **workspace** access level. |
| D25 | §11.10 scan | Nothing | Candidates are paged by collection id (`ListCandidatesAsync(minNewExplicit, after, limit)` returning `DreamCandidatePage`), so no due pair is starved when more than `CandidateBatchSize` collections qualify. |
| D26 | §13.1: every write is admitted by the parent barrier | Existing producers (`SqlMessageStore`, `SqlDeletionStore`) run under `WriteAdmission`; the key-range serialization used for message idempotency is `UPDLOCK, HOLDLOCK` | `ScheduleAsync` and the deletion enqueue both go through one transaction-aware helper (`DreamEnqueue`, SQL; an equivalent over `WorkQueueState` under `InMemoryState.Gate`). The barrier is `AdmitWorkspaceAsync`, then `AdmitSessionsAsync` only when a session is named, then a key-range read on the unit key with `UPDLOCK, HOLDLOCK` over `IX_WorkItems_Status_WorkUnitKey_Id` (one equality seek per open status 0 and 1) held to commit. This is a designed pattern, not a copy of one producer: no existing producer serializes on a dream key. Deletion refresh items are written with `SessionId = null` (the session is being deleted) and `WorkspaceId` set, and are not written when the workspace is `Deleting`. A workspace purge removes pending refresh items. |

---

## Interfaces and seams (contract for all tasks)

Task 1 creates these; the shapes below are binding, details of parameter order follow the style of `IConclusionStore`.

```csharp
// src/Nachos.Abstractions/Domain
public enum DreamType { Omni = 0, CardRefresh = 1 }                // wire: "omni", "card_refresh"
public enum DreamTrigger { Manual, Idle, Deletion }               // priority Manual > Deletion > Idle
public enum DreamOutcome { Succeeded, PartiallySucceeded, Cancelled, Deleted }

// Construction owns the invariants: Omni allows Manual or Idle; CardRefresh allows Manual or Deletion;
// Rebuild is only valid for CardRefresh.
public sealed record DreamRequest(
    string WorkspaceName, DreamType Type, string ObserverName, string ObservedName,
    bool Rebuild, string? SessionName, DreamTrigger Trigger);

public sealed record DreamCandidate(
    string WorkspaceName, string ObserverName, string ObservedName,
    int NewExplicitCount, DateTimeOffset? LastActivityAt, DateTimeOffset? LastDreamAt,
    bool HasPendingDerivation);

public sealed record DreamCandidatePage(IReadOnlyList<DreamCandidate> Items, long? NextAfter);

public enum DreamScheduleResult { Scheduled, Promoted, NoOp }

// Authoritative state read at the start of a run, after any promotion.
public sealed record DreamSnapshot(
    int NewExplicitCount,                         // persisted on first start, returned unchanged on retry
    DateTimeOffset? LastDreamAt,
    DateTimeOffset? CardUpdatedAt,
    IReadOnlyList<string> PhasesDone);
// Exactly one of Snapshot and Ended is set: Ended means the store completed the item itself.
public sealed record DreamBegin(DreamRequest Request, DreamSnapshot? Snapshot, DreamOutcome? Ended);

// One fenced commit. PhaseDone ("deduction" | "induction" | null) is persisted in the same transaction.
public sealed record DreamCommit(
    IReadOnlyList<NewConclusion> Created,                 // levels 1, 2, 3 with source public ids (NewConclusion.SourceIds)
    IReadOnlyList<string> TombstonedConclusionIds,        // support cascade applied by the store
    IReadOnlyList<string>? CardEntries,                   // null = leave the card alone
    DateTimeOffset? ExpectedCardUpdatedAt,                // stale card write is dropped and reported
    string? PhaseDone,
    DreamCompletion? Completion);                         // null = intermediate commit, item stays leased

// Empty reasons = Succeeded. Reasons are canonical (D23); the store adds card_conflict itself.
public sealed record DreamCompletion(IReadOnlyList<string> PartialReasons);

public sealed record DreamCommitResult(bool CardConflict, int Created, int Tombstoned, bool Discarded);

public static class DreamOutcomes
{
    public static DreamOutcome Classify(string? error);              // D23
    public static string? PartialError(IReadOnlyList<string> reasons); // sorted, canonical; null when empty
}

public static class DreamDefaults { public static readonly TimeSpan DeletionRefreshDelay = TimeSpan.FromMinutes(5); }

// src/Nachos.Abstractions/Stores
public interface IDreamStore
{
    Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct);
    Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct);
    Task<DreamBegin> BeginAsync(WorkLease lease, CancellationToken ct);
    Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct);
}

// IMemoryStore gains:           IDreamStore Dreams { get; }
// IConclusionStore gains (Task 2):
Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
    string workspaceName, string observerName, string observedName,
    IReadOnlyList<string> sourcePublicIds, int limit, CancellationToken ct);
// DerivationChanges gains (Task 2, optional, default null):
IReadOnlyDictionary<string, IReadOnlyList<string>>? CorroborationSources
```

Payload of a dream item (JSON object, `WorkUnitKeys.Dream(type, ws, observer, observed)`): `dream_type`, `observer`, `observed`, `rebuild`, `session_id`, `trigger`, `enqueued_at`, and, once begun, `started_at`, `snapshot_new_explicit`, `phase_done`.

Core seams (Author B):

- `DreamGate`: pure, `Evaluate(DreamCandidate, DreamOptions, DateTimeOffset now) → DreamGateResult` (`Due`, or `NotDue(reason)` with reason one of `CountBelowThreshold`, `NotIdle`, `WithinInterval`, `PendingDerivation`).
- `DreamScheduler : BackgroundService`, `IDreamTrigger` (`Poke()`).
- `DreamHandler : IWorkHandler` (task type `Dream`, `WorkBatchPolicy.Immediate`): calls `BeginAsync`, then dispatches to a **keyed** `IDreamRun`. `IDreamRun` (`Task RunAsync(DreamRunContext, CancellationToken)`) and `DreamRunContext(WorkLease Lease, DreamRequest Request, DreamSnapshot Snapshot)` are defined in Task 5 and registered keyed by `DreamType`: `OmniDream` by Task 5, `CardRefreshDream` by Task 6. Each run performs its own commits, the last carrying the completion.
- `DreamAgentLoop`, `DreamToolset`, `DreamToolNames`, `PeerCardPolicy`, `DreamTelemetry`.

API seam (Author C): `INachosClient.ScheduleDreamAsync(workspaceId, DreamType, observer, observed?, rebuild, sessionId, ct)`, implemented in a new partial `NachosService.Dreams.cs`.

Reuse decisions, with reasons:

| Reuse | Decision | Reason |
| --- | --- | --- |
| M4 tool loop (`DialecticService.RunToolLoopAsync`) | **Do not reuse; write a smaller `DreamAgentLoop`** | The M4 loop is private, streaming- and evidence-oriented, and `DialecticToolset` rejects non-dialectic names. A shared extraction would reshape shipped M4 code for a different contract (staged mutations, a round cap, no streaming). Two small loops cost less than one generic one (the wrong abstraction costs more than duplication). |
| `BoundDialecticTool`, `SearchConclusionsTool`, `SearchMessagesTool` | Reuse read-only (with a throwaway `EvidenceCollector`) | They already enforce visibility, the 4000-token result cap and `InputBudget` charging. |
| `InputBudget`, `ModelInputRendering`, `ToolProjection` | Reuse | Same model-input bounds apply; `ToolProjection` authorizes projected fields. |
| `AgentCallTags`, `FallbackPin` | Reuse | Telemetry `nachos.agent` and `nachos.prompt`, and provider pinning (M4 D12), are agent-agnostic. |
| `ScriptedChatClient`, fake AI | Reuse; extend `FakeChatClient` (D13) | Deterministic tests, no live model. |
| Agent Framework | Not adopted (§11.1, M4 D1) | Plain `AIFunction`s keep adoption possible (Q1). |
| Work queue lease and fencing | Reuse unchanged | `IWorkHandler`, `LeaseLostException`, `WorkBatchPolicy.Immediate`. `IWorkQueue` keeps `CompleteAsync`, `ReleaseAsync`, `FailAsync`; `BeginAsync` and `CommitAsync` require one leased item and complete only that item's id inside their fenced transaction. |
| Evals usage recording | Reuse `UsageRecorder` | Dream agent calls are tagged with `nachos.prompt` so cost by prompt id and model (M4 D21) includes dreams. |

---

## Task 1: Dream contracts, store, enqueue and support cascade (Author A)

**Files:**
- Create (Abstractions): `src/Nachos.Abstractions/Domain/DreamType.cs`, `DreamTrigger.cs`, `DreamOutcome.cs`, `DreamRequest.cs`, `DreamCandidate.cs`, `DreamCandidatePage.cs`, `DreamScheduleResult.cs`, `DreamSnapshot.cs`, `DreamBegin.cs`, `DreamCommit.cs`, `DreamCompletion.cs`, `DreamCommitResult.cs`, `DreamOutcomes.cs`, `DreamDefaults.cs`; `src/Nachos.Abstractions/Stores/IDreamStore.cs`
- Modify (Abstractions): `src/Nachos.Abstractions/Stores/IMemoryStore.cs` (add `Dreams`), `src/Nachos.Abstractions/Work/WorkUnitKeys.cs` (add `Dream(type, ws, observer, observed)`)
- Create (InMemory): `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`, `Stores/ConclusionSupportCascade.cs`
- Modify (InMemory): `InMemoryMemoryStore.cs` (register `Dreams`), `InMemoryMemoryStore.Seeding.cs` (internal read of dream items for tests), `Storage/WorkQueueState.cs` (dream-item enqueue, promote and mark-started helpers)
- Create (SQL): `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`, `Stores/ConclusionSupportCascade.cs`, `Storage/DreamEnqueue.cs`
- Modify (SQL): `SqlMemoryStore.cs` (register `Dreams`), `src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/Collections.sql` (additive index, corrected comment)
- Create (tests): `test/Nachos.Testing/DreamStoreContractTests.cs` (abstract), `test/Nachos.Testing/DreamItemSnapshot.cs`, `test/Nachos.Testing/ConclusionCascadeContractTests.cs` (abstract); `test/Nachos.DataLayer.InMemory.Tests/InMemoryDreamStoreContractTests.cs`, `InMemoryConclusionCascadeContractTests.cs`; `test/Nachos.DataLayer.SqlServer.Tests/SqlDreamStoreContractTests.cs`, `SqlConclusionCascadeContractTests.cs`, `SqlDreamConcurrencyTests.cs`, `DreamSchemaDeployTests.cs`; `test/Nachos.Abstractions.Tests/DreamUnitKeyTests.cs`, `DreamOutcomesTests.cs`, `DreamRequestTests.cs`
- Modify (tests): `test/Nachos.DataLayer.SqlServer.Tests/SqlTestDatabase.cs` (a raw read of dream items for `ReadDreamItemsAsync`)
- Modify (the stated cross-ownership exception, one forwarding line each): `test/Nachos.Core.Tests/Worker/ObservedStore.cs`, `test/Nachos.Api.Tests/Auth/AdmissionReplayTests.cs`, `test/Nachos.Api.Tests/IdempotencyTests.cs`, `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs`, `test/evals/Nachos.Evals/FailedEmbeddingsStore.cs`

**Depends on:** the pinned base. **Docker:** yes (SQL contract, concurrency and deploy-report tests).

**Lease cardinality.** The shared enqueue helper writes `TokenCount = 1` for every trigger on both providers. With `WorkBatchPolicy.Immediate` (token target `0`), the first claimable item exceeds the target and no successor joins its lease; zero-token items would otherwise batch after a lease expires. Both `BeginAsync` and `CommitAsync` reject a lease unless it contains exactly one dream item. A terminal transition is fenced and targets that single item id, including cancellation and resource deletion; it never completes a successor. Normal queue failure/release therefore affects only the predecessor.

**Contracts.** Interfaces as in "Interfaces and seams". Behaviour:

- **Facts confirmed on the pinned base** (no deferral): `NewConclusion` carries `SourceIds` (public ids of premises); `PeerCardRecord` carries `UpdatedAt` and `UpdatedBy`; `Collections` has `NewExplicitCount`, nullable `LastActivityAt` and `LastDreamAt`; `TaskType` code 3 is reserved for dream; `Status` 0 pending, 1 failed (retryable), 2 succeeded, 3 dead-lettered, so an item is open when `Status IN (0, 1)`. `SqlConclusionStore` and `InMemoryConclusionStore` write `NewExplicitCount` and `LastActivityAt` only on a deriver commit.
- **`ScheduleAsync`** is one transaction (D26): admit the workspace (S), admit the named session (S) when `SessionName` is not null (`ConflictException` for a deleting resource, `NotFoundException` for a missing one), then serialize with the key-range read on the unit key, then apply the dedupe table of D5 (insert, promote or no-op) and return `Scheduled`, `Promoted` or `NoOp`. Insert writes `TaskType = Dream`, `WorkUnitKey`, the payload above with `enqueued_at = now`, `AvailableAt`, `SessionId` (null unless a session is named). Promotion is an `UPDATE` of the payload and `AvailableAt` of the unstarted open item under its row lock.
- **`ListCandidatesAsync`** returns collections with `NewExplicitCount >= minNewExplicit` and `Id > after`, ordered by `Id`, at most `limit`, with `NextAfter` null when the page is the last. Each candidate carries `HasPendingDerivation` (D21: SQL `EXISTS` over `dbo.WorkItems` joined to `dbo.Messages` and `dbo.Peers`, with `OPENJSON(Payload, '$.observers')`; InMemory equivalent). No gate maths here.
- **`BeginAsync`** is one fenced transaction: lease proven, `AdmitWorkerAsync` (a deleting resource completes the item `Succeeded` with `resource_deleted` and returns `Ended = Deleted`), then the item row is locked and its payload read. If not yet started: when `Trigger = Idle` and (`LastActivityAt > enqueued_at` or `HasPendingDerivation`) the item completes `Succeeded` with `cancelled_new_activity` and `Ended = Cancelled`; otherwise `started_at` and `snapshot_new_explicit` are set and the snapshot returned. If already started: the persisted values are returned and no recheck happens. `Request` is built from the (possibly promoted) payload. A null `LastActivityAt` with a positive count counts as idle.
- **`CommitAsync`** is one fenced transaction: lease proven; a `Deleting` workspace, session or child discards everything, completes the item `Succeeded` with `resource_deleted` and returns `Discarded`; inserts created conclusions with sources (idempotent: identical content, level and source set already live is skipped); tombstones the listed ids and applies `ConclusionSupportCascade` so a dependent left without a live source is tombstoned; replaces the card **only** when `ExpectedCardUpdatedAt` equals the stored `UpdatedAt` (else `CardConflict = true`, card untouched; success writes `UpdatedBy = dream`); appends `PhaseDone` to `phase_done`. With `Completion` set it completes the item `Succeeded` with `DreamOutcomes.PartialError(reasons + card_conflict if this commit conflicted)`; for `Omni` it also subtracts the persisted snapshot from `NewExplicitCount` (clamped at zero) and sets `LastDreamAt = now`. It never raises `NewExplicitCount` and never touches `LastActivityAt` (D20).
- **`ConclusionSupportCascade`** (both providers, one per provider, internal): given tombstoned ids, repeatedly tombstones every live conclusion that has sources, none of them live, until no row changes; a fixed iteration cap (64) throws `InvalidOperationException` rather than looping. Tasks 1 and 2 use it; Task 2 does not re-implement it.
- **`DreamEnqueue`** (SQL: requires an open transaction, throws `InvalidOperationException` otherwise; InMemory twin on `WorkQueueState`) is the one place that applies the dedupe table and inserts; `SqlDreamStore.ScheduleAsync` uses it and Task 2's deletion enqueue calls it.
- **Test inspection (D23).** `DreamStoreContractTests` declares `protected abstract Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store)`. `DreamItemSnapshot(WorkUnitKey, Trigger, Rebuild, Started, State (Open, Succeeded, DeadLettered), Error, AvailableAt, SessionName, PhasesDone)` lives in `Nachos.Testing`. The InMemory subclass reads through the internal accessor added to `InMemoryMemoryStore.Seeding.cs` (the same InternalsVisibleTo seam that file already provides); the SQL subclass uses the raw read added to `SqlTestDatabase.cs`.

- [ ] **Step 1:** Search the repository for every other `IMemoryStore` implementer or decorator (`: IMemoryStore`, `IPeerCardStore PeerCards =>`) and list any beyond the five named above in the PR. Write the tests.
  - `DreamUnitKeyTests.KeyFollowsSpecFormat`, `LongComponentsAreHashedAndKeyStaysUnder450Chars`.
  - `DreamRequestTests.OmniRejectsDeletionTrigger`, `CardRefreshRejectsIdleTrigger`, `RebuildOnOmniIsRejected`.
  - `DreamOutcomesTests.ClassifiesEveryCanonicalError`, `PartialErrorIsSortedAndStable`, `UnknownErrorIsNotSuccess`.
  - `DreamStoreContractTests` (both providers), grouped:
    - schedule and admission: `ScheduleInsertsOneDueItem`, `ScheduleForMissingWorkspaceThrowsNotFound`, `ScheduleForDeletingWorkspaceConflicts`, `ScheduleForDeletingSessionConflicts`, `ScheduleUnderSessionScopeSetsSessionId`, `ScheduleWithoutSessionLeavesSessionNull`, `ConcurrentIdenticalSchedulesInsertOneItem`;
    - dedupe and promotion (S2): `IdleIsNoOpWhenAnyOpenItemExists`, `ManualPromotesPendingIdleItem`, `ManualOntoLeasedUnstartedItemPromotes`, `ManualOntoStartedOmniIsNoOp`, `ManualRebuildOntoStartedCardRefreshInsertsSuccessor`, `ManualWithoutRebuildOntoStartedCardRefreshIsNoOp`, `SuccessorIsNeverIdleCancelled`, `SuccessorIsLeasedSeparatelyFromStartedItem` (expire a started card refresh's lease with a manual rebuild successor pending, reclaim only the predecessor, and assert completing it leaves the successor pending at zero attempts and independently claimable), `PromotedItemSurvivesIdleBegin`, `PromotionKeepsEarlierAvailableAt`, `DeletionIsNoOpWhenUnstartedItemExists`, `DeletionBehindStartedItemInsertsDelayedPending`;
    - candidates (S1): `ListCandidatesFiltersByCountAndPagesById`, `PendingDerivationIsScopedToObservedSenderAndObserverSnapshot` (sender B observers [A] blocks (A,B) only; leased, retrying and pending block; dead-lettered and succeeded do not), `UnderivedActivityDoesNotAdvanceLastActivityAt`, `NullTimestampsAreInsertOnly`;
    - begin: `BeginCancelsIdleItemWhenActivityAdvanced`, `BeginCancelsIdleItemWhileDerivationPending`, `BeginNeverCancelsManualOrDeletionItem`, `BeginOfStartedItemSkipsRecheck`, `BeginPersistsSnapshotOnFirstStartOnly`, `BeginWithLostLeaseThrows`, `BeginUnderDeletingResourceEndsDeleted`, `CancelledAndDeletedCompletionsConsumeNoCounts`;
    - commit: `CommitInsertsConclusionsWithSources`, `CommitIsIdempotentForIdenticalConclusions`, `CommitTombstonesWithSupportCascade`, `CardWriteWithStaleExpectedTimestampIsDropped`, `CardConflictIsAddedToPartialReasons`, `CommitSubtractsPersistedSnapshotClampedAtZero`, `CommitSetsLastDreamAtOnlyForCompletedOmni`, `CommitNeverTouchesLastActivityOrRaisesCount`, `CommitRecordsPhaseDoneInTheSameTransaction`, `CommitWithLostLeaseWritesNothing`, `CommitUnderDeletingResourceIsDiscarded`, `PartialOutcomeIsStoredAsSucceededWithCanonicalError`, `PendingDreamCountsAsDueWork`, `DreamItemsNeverAppearInJobsList`.
  - `ConclusionCascadeContractTests` (both providers; driven through `CommitAsync` tombstones): `CascadeTombstonesDependentWithoutLiveSource`, `CascadeStopsAtFixpoint`, `ConclusionSurvivesWhileAnySourceIsLive`, `CascadeIsBoundedAndFailsLoudly`, `ExplicitConclusionWithoutSourcesIsNeverCascaded`.
  - `SqlDreamConcurrencyTests.RacingScheduleAndBeginNeverLosesAManualRequest` (an idle item is leased; a manual request and `BeginAsync` run concurrently over many iterations: afterwards a manual item is either begun with `Trigger = Manual` or a pending manual item exists; never neither), `SqlDreamConcurrencyTests.ScheduleAndWorkspaceDeletionAcceptanceSerialize`.
  - `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe` (deploy report for the new index classifies `AutoSafe`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Abstractions.Tests --filter "FullyQualifiedName~Dream"`, `dotnet test test/Nachos.DataLayer.InMemory.Tests --filter "FullyQualifiedName~Dream|FullyQualifiedName~ConclusionCascade"`, `dotnet test test/Nachos.DataLayer.SqlServer.Tests --filter "FullyQualifiedName~Dream|FullyQualifiedName~ConclusionCascade"`. Expected: FAIL (types missing).
- [ ] **Step 3:** Implement the types, keys, both stores, the enqueue helper, both cascades, the index and the registrations, plus the five forwarding lines.
- [ ] **Step 4:** Re-run the three commands (expected: PASS), then `dotnet build Nachos.slnx -warnaserror` and `dotnet test test/Nachos.Architecture.Tests`. The task is merged only when all of this is green.
- [ ] **Step 5:** No spec edit (Δ text for D1, D2, D3, D5, D20, D21, D22, D23, D25, D26 goes in the PR). Commit: `feat(dream): add dream contracts, the dream store, enqueue and support cascade`.

---

## Task 2: Chain, corroboration and deletion stores (Author A)

**Files:**
- Modify (Abstractions): `src/Nachos.Abstractions/Stores/IConclusionStore.cs` (`ListDerivedFromAsync`; `TombstoneAsync` documents the cascade and enqueue), `src/Nachos.Abstractions/Domain/DerivationChanges.cs` (`CorroborationSources`; corrected comment, D3), `src/Nachos.Abstractions/Stores/IDeletionStore.cs` (documentation of the cascade and enqueue; no signature change)
- Modify (SQL): `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlConclusionStore.cs` (reverse query, corroboration merge, `TombstoneAsync` cascade and enqueue), `Stores/SqlDeletionStore.cs` (session purge steps use `ConclusionSupportCascade` and `DreamEnqueue`; workspace purge removes pending refresh items)
- Modify (InMemory): `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`, `Stores/InMemoryDeletionStore.cs`
- Create (tests): `test/Nachos.Testing/ConclusionChainContractTests.cs` (abstract); `test/Nachos.DataLayer.InMemory.Tests/InMemoryConclusionChainContractTests.cs`; `test/Nachos.DataLayer.SqlServer.Tests/SqlConclusionChainContractTests.cs`
- Modify (tests): `test/Nachos.Testing/DeletionContractTests.cs`, `test/Nachos.Testing/DeletionPurgeContractTests.cs`, `test/Nachos.Testing/M3StoreContractTests.cs` (the corroboration tests), `test/Nachos.DataLayer.InMemory.Tests/InMemoryDeletionContractTests.cs`, `InMemoryDeletionPurgeContractTests.cs`, `InMemoryM3StoreContractTests.cs`, `test/Nachos.DataLayer.SqlServer.Tests/SqlDeletionContractTests.cs`, `SqlDeletionPurgeContractTests.cs`, `SqlM3StoreContractTests.cs`, `SqlDreamConcurrencyTests.cs` (the purge and acceptance race)

**Depends on:** Task 1 (merged whole). **Docker:** yes.

**Contracts.**

- `ListDerivedFromAsync` returns live (non-tombstoned) conclusions in the collection whose `ConclusionSources` cite any of the given source public ids, ordered by id, at most `limit`. It does **not** apply visibility (stores never do); callers pass results through `VisibilityPolicy` (§11.8).
- **Deletion enqueue (S3, D26).** Inside each session-purge step that tombstones conclusions, after the fixpoint cascade (`ConclusionSupportCascade`, no private copy), the store collects the affected `(observer, observed)` collections and calls `DreamEnqueue` for each with `Type = CardRefresh`, `Trigger = Deletion`, `AvailableAt = now + DreamDefaults.DeletionRefreshDelay`, `SessionName = null`. The workspace row is read under the job's S admission; when it is `Deleting` nothing is enqueued. The workspace purge removes pending (unstarted) refresh items of the workspace. A purge may run many batches; the pending-only dedupe coalesces them to one item per pair, and a manual rebuild already pending is left untouched (`DreamEnqueue` no-op).
- **Direct deletion.** `IConclusionStore.TombstoneAsync(workspaceName, publicId, ct)` (what `ConclusionService.DeleteAsync` calls) runs in one transaction with the workspace S admission, tombstones, applies the cascade and enqueues the same delayed refresh for the pair. A missing or already tombstoned conclusion is still a no-op (nothing enqueued).
- **Corroboration.** For each corroborated id, the store merges `CorroborationSources[id]` into `InternalMetadata.source_message_ids` as an ordered, de-duplicated union (existing ids first), in the same fenced `CommitDerivationAsync` that bumps `TimesDerived`.

- [ ] **Step 1:** Write the tests.
  - `ConclusionChainContractTests.DerivedFromReturnsLiveDependentsOnly`, `DerivedFromIsCollectionScoped`, `DerivedFromRespectsLimitAndOrder`, `DerivedFromEmptySourcesReturnsEmpty`.
  - `DeletionContractTests.DerivedOfDerivedChainTombstonesToFixpoint`, `PurgeEnqueuesOneDelayedCardRefreshPerPair`, `PurgeEnqueuesNothingForAWorkspaceBeingDeleted`, `PurgeRefreshItemHasNullSessionId`, `RepeatedBatchesCoalesceOnePendingRefresh`, `SessionDeletionKeepsItsPairsRefreshItem`, `WorkspaceDeletionPurgesPendingRefresh`, `DirectTombstoneCascadesAndEnqueuesRefresh`, `DirectTombstoneOfMissingConclusionEnqueuesNothing`.
  - `DeletionPurgeContractTests.DeletionDedupePreservesManualRebuild` (a pending manual rebuild refresh is untouched by a later purge enqueue).
  - `M3StoreContractTests.CorroborationMergesSourceMessageIdsInOrder`, `CorroborationUnionIsDeduplicated`, `CorroborationWithoutSourcesKeepsTimesDerivedBehaviour`.
  - `SqlDreamConcurrencyTests.ConcurrentSessionPurgeAndWorkspaceAcceptanceRace` (a session purge step races workspace deletion acceptance over many iterations: either a refresh is enqueued and then purged by the workspace purge, or none is enqueued; never a pending refresh under a `Deleting` workspace after the workspace purge finishes).
- [ ] **Step 2:** Run `dotnet test test/Nachos.DataLayer.InMemory.Tests --filter "FullyQualifiedName~ConclusionChain|FullyQualifiedName~DeletionContract|FullyQualifiedName~DeletionPurge|FullyQualifiedName~M3StoreContract"` and the same filter on `test/Nachos.DataLayer.SqlServer.Tests` (plus `SqlDreamConcurrency`). Expected: FAIL.
- [ ] **Step 3:** Implement. Signatures first within the PR, then both providers.
- [ ] **Step 4:** Re-run both. Expected: PASS. Run `dotnet build Nachos.slnx -warnaserror`. The task is merged only when this is green.
- [ ] **Step 5:** No spec edit (D9, D10, D11, D26 Δ text goes in the PR). Commit: `feat(memory): reverse source query, corroboration union, deletion fixpoint and refresh`.

---

## Task 3: Dream options, gate and scheduler (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/DreamOptions.cs`, `DreamGate.cs`, `DreamGateResult.cs`, `DreamScheduler.cs`, `IDreamTrigger.cs`
- Modify: `src/Nachos.Core/Deriver/DeriverService.cs` (call `IDreamTrigger.Poke()` after a successful commit; the only change to this file in this task)
- Create: `src/Nachos.Hosting/NachosDreamerBuilderExtensions.cs` (`AddDreamer()`: options with `ValidateOnStart`, scheduler as a hosted service)
- Modify: `src/Nachos.Hosting/NachosWorkerServiceCollectionExtensions.cs` (call `AddDreamer()` after the reconciler registration so the scheduler is registered after the consumer and the reconciler)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/DreamGateTests.cs`, `DreamSchedulerTests.cs`, `DreamOptionsTests.cs`
- Modify (tests): `test/Nachos.Worker.Tests/HostedServiceOrderTests.cs` (registration order)

**Depends on:** Task 1 (merged whole). **Docker:** no.

**Contracts.**

- `DreamGate.Evaluate` returns `Due` only when **all** hold: `HasPendingDerivation` is false; `NewExplicitCount >= MinNewExplicit`; `LastActivityAt` is null or at least `IdleMinutes` before `now`; `LastDreamAt` is null or at least `MinIntervalHours` before `now`. The result names the first failing gate (for logs).
- `DreamScheduler` (`BackgroundService`): each tick (every `ScanIntervalSeconds`, or sooner when poked) pages `IDreamStore.ListCandidatesAsync(MinNewExplicit, after, CandidateBatchSize)` to the end, resolves `dream.enabled` and `reasoning.enabled` through `IConfigurationResolver.Resolve(workspace.Configuration)` (the existing Deriver additionally passes `session.Configuration` for its session-specific work), evaluates the gate, and calls `ScheduleAsync(... Type = Omni, Trigger = Idle ...)` for due candidates with `AvailableAt = now`. An exception in one candidate is logged and does not stop the loop; cancellation stops it cleanly. A poke coalesces: any number of pokes during a scan cause one extra scan. The scheduler creates a scope per scan (the store and resolver are scoped).
- `DreamOptions` validation (start-up, `ValidateOnStart`): every number positive, `CandidateBatchSize <= 1000`, `MaxToolRounds <= 50`. Every public member has an XML summary (DocsGen renders them).

- [ ] **Step 1:** Write the tests with `FakeTimeProvider` and a fake `IDreamStore`.
  - `DreamGateTests.AllThreeGatesMustHold` (each gate failing alone yields not-due), `PendingDerivationBlocksDue`, `BoundariesAreInclusive`, `NullLastDreamAtPassesIntervalGate`, `NullLastActivityAtWithPositiveCountIsIdle`, `FirstFailingGateIsNamed`.
  - `DreamGateTests.DreamGeneratedConclusionsNeverCount`: a Core-level test over the real InMemory store: a completed dream commit leaves `NewExplicitCount` and `LastActivityAt` unchanged, so the candidate is not due from dream output alone.
  - `DreamSchedulerTests.DueCandidateIsScheduledOnce`, `PendingDerivationBlocksDue` (a candidate with `HasPendingDerivation` is not scheduled), `DisabledWorkspaceIsSkipped`, `AllPagesAreScanned`, `PokeTriggersAnExtraScan`, `OneBadCandidateDoesNotStopTheScan`, `CancellationStopsCleanly`, `ManualDreamBypassesGates` (a manual request through the store is unaffected by the scheduler's gates; asserted on the fake store's call log).
  - `DreamOptionsTests.RejectsNonPositiveValues`, `DefaultsAre50Sixty8`.
  - `HostedServiceOrderTests.DreamSchedulerIsRegisteredAfterConsumerAndReconciler`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DreamGate|FullyQualifiedName~DreamScheduler|FullyQualifiedName~DreamOptions"` and `dotnet test test/Nachos.Worker.Tests --filter "FullyQualifiedName~HostedServiceOrder"`. Expected: FAIL.
- [ ] **Step 3:** Implement. Register with `TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DreamScheduler>())` in the style of `ReconcilerService`; options with `AddOptions<DreamOptions>().BindConfiguration("Dream").Validate(...).ValidateOnStart()`.
- [ ] **Step 4:** Re-run both, then `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D6, D7, D21, D25 Δ text in the PR). Commit: `feat(dream): add the worker-hosted dream scheduler`.

---

## Task 4: Dream agent framework (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/DreamAgentLoop.cs`, `DreamToolset.cs`, `DreamToolNames.cs`, `DreamStagedChanges.cs`, `DreamAgentContext.cs`, `PeerCardPolicy.cs`, `DreamTelemetry.cs`, `DreamSpecialistException.cs`
- Create: `src/Nachos.Core/Dreaming/Tools/GetRecentConclusionsTool.cs`, `DreamSearchConclusionsTool.cs`, `DreamSearchMessagesTool.cs`, `UpdatePeerCardTool.cs`
- Create: `src/Nachos.Core/Dreaming/Prompts/dream-deduction.v1.md`, `dream-induction.v1.md`, `dream-card-refresh.v1.md`
- Modify: `src/Nachos.Core/Llm/FakeChatClient.cs` (D13), `src/Nachos.Hosting/NachosDeriverBuilderExtensions.cs` (the `UseFakeAI` documentation names the dream agents), `src/Nachos.ServiceDefaults/Extensions.cs` (register the `Nachos.Dream` source and meter), `test/Nachos.Architecture.Tests/DependencyRuleTests.cs` (pin the `DreamSourceName` constant against `DreamTelemetry.SourceName`, next to the dialectic pin)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs`, `DreamToolsVisibilityTests.cs`, `DreamAgentContextTests.cs`, `PeerCardPolicyTests.cs`, `DreamTelemetryTests.cs`, `FakeDreamAiTests.cs`

**Depends on:** Task 1 (merged whole). **Docker:** no.

**Contracts.**

- `DreamAgentLoop.RunAsync(agent, systemPrompt, userContext, toolset, budget, ct)` calls the `IChatClient` with tool declarations, executes tool calls, feeds results back, and stops on a final text answer or after `MaxToolRounds`. Exceeding the cap throws a `DreamSpecialistException` carrying the reason `tool_round_cap` (a non-transient specialist failure; transient provider errors propagate unchanged so the queue releases without charging an attempt, §10.4). Calls are tagged with `AgentCallTags.CreateOptions(agentName, workspace, PromptTemplate)` and pinned with `FallbackPin`.
- `DreamToolset` holds the tool set per agent (D8) and rejects unknown names. Mutation tools write into `DreamStagedChanges`; read tools never mutate.
- `get_recent_conclusions` (`limit` default 20, max 50; optional `level`) lists newest first through the store, then `VisibilityPolicy`. Search tools wrap the M4 read tools unchanged.
- `PeerCardPolicy.Validate(entries)`: at most 40 entries; each non-empty, trimmed, starting with one of `IDENTITY:`, `ATTRIBUTE:`, `RELATIONSHIP:`, `INSTRUCTION:`; no duplicates. Used by `update_peer_card` only (D19). The tool returns `ErrorResult` with the reason on violation so the model can retry; nothing is staged.
- The prompts state: durable identity facts and stated instructions only, never inferred traits or transient events; each prompt has an authorship line in its front matter.

- [ ] **Step 1:** Write the tests.
  - `DreamAgentLoopTests.StopsOnFinalAnswer`, `ExecutesToolCallsAndFeedsResults`, `RoundCapThrowsSpecialistException`, `TransientProviderFailurePropagates`, `ChargesInputBudget`, `TagsAgentAndPromptOnEveryCall`.
  - `DreamToolsVisibilityTests.EveryReadToolFiltersThroughPolicy`; `DreamAgentContextTests.ContextNeverIncludesInvisibleMemory`, `RebuildOmitsTheExistingCard`.
  - `PeerCardPolicyTests.AgentCardCapsAtFortyEntries`, `EveryEntryNeedsACategoryPrefix`, `DuplicateEntriesRejected`, `EmptyCardIsValid`.
  - `DreamTelemetryTests.OutcomeCounterIsTaggedByTypeAndOutcome`.
  - `FakeDreamAiTests.FakeAnswersEachDreamAgentWithoutToolCalls`, `FakeStillRejectsUnknownAgents`.
  - `DependencyRuleTests.DreamSourceNameMatchesTelemetry`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DreamAgentLoop|FullyQualifiedName~DreamTools|FullyQualifiedName~DreamAgentContext|FullyQualifiedName~PeerCardPolicy|FullyQualifiedName~DreamTelemetry|FullyQualifiedName~FakeDreamAi"` and `dotnet test test/Nachos.Architecture.Tests --filter "FullyQualifiedName~DreamSourceName"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run. Expected: PASS. Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Dialectic"` to confirm M4 is unchanged, then `dotnet build Nachos.slnx -warnaserror`.
- [ ] **Step 5:** No spec edit (D8, D12, D13, D19 Δ text in the PR). Commit: `feat(dream): add the dream agent loop, read tools, and card policy`.

---

## Task 5: Dream handler and the omni dream (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/IDreamRun.cs`, `DreamRunContext.cs`, `DreamHandler.cs`, `OmniDream.cs`, `DeductionSpecialist.cs`, `InductionSpecialist.cs` (the `DreamSpecialistException` they throw is created by Task 4)
- Create: `src/Nachos.Core/Dreaming/Tools/CreateDeductiveConclusionsTool.cs`, `CreateInductiveConclusionsTool.cs`, `DeleteConclusionsTool.cs`
- Modify: `src/Nachos.Hosting/NachosDreamerBuilderExtensions.cs` (register `DreamHandler` as a scoped `IWorkHandler` and `OmniDream` as a keyed scoped `IDreamRun` for `DreamType.Omni`)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/DreamMutationToolTests.cs`, `OmniHandlerTests.cs`, `DreamHandlerTests.cs`

**Depends on:** Tasks 3 and 4 (merged whole). **Docker:** no.

**Contracts.**

- **Handler flow** (`DreamHandler`, task type `Dream`, `WorkBatchPolicy.Immediate`): call `IDreamStore.BeginAsync(lease)` first, before any other read or model call. `Ended` set (Cancelled or Deleted) → record the telemetry outcome and return; no model is called. Otherwise build `DreamRunContext(lease, begin.Request, begin.Snapshot)` and resolve `IDreamRun` by key `begin.Request.Type` (`GetRequiredKeyedService`; an unregistered key fails the item permanently). `LeaseLostException` ends the handler silently. The trigger and rebuild come from `begin.Request`, never from the leased payload, because a promotion may have changed them (D5).
- **`IDreamRun`** (`Task RunAsync(DreamRunContext, ct)`) is keyed by `DreamType`; each run performs its own fenced commits, the last carrying `Completion`.
- **`OmniDream`:** for each phase of `deduction` then `induction` that is not in `Snapshot.PhasesDone`, run the specialist, then `CommitAsync` with `PhaseDone = <phase>`. A phase already committed is skipped (D22), so a retry after a transient failure or lease loss never reruns it. Outcomes (D23): a specialist that throws `DreamSpecialistException` contributes its reason (`deduction_failed` or `induction_failed`, plus `tool_round_cap` when the cap caused it) and the other still runs; if one phase committed and the other failed, the run completes with those reasons as `Completion.PartialReasons`; if both failed, the run throws and the queue applies its normal retry and dead-letter policy. A `card_conflict` is added by the store. Transient provider errors propagate (release without charge).
- **Deduction tools:** `create_deductive_conclusions` takes `items[{content, source_ids (>= 1), kind: deductive | contradiction}]`; `delete_conclusions` takes `items[{id, reason: outdated | superseded}]` and is capped at `MaxDeletionsPerSpecialist`; `update_peer_card` as in Task 4. **Induction tools:** `create_inductive_conclusions` takes `items[{content, source_ids (>= 2, distinct), pattern_type: preference | behavior | personality | tendency | correlation, confidence: high | medium | low}]`; `update_peer_card`.
- **Server-side validation for every id:** it exists in the same collection, is live, and passes `VisibilityPolicy`; otherwise the tool returns `ErrorResult` naming the offending id, and nothing is staged. A fabricated or foreign-collection id never reaches a commit.

- [ ] **Step 1:** Write the tests with `ScriptedChatClient` (the real InMemory store behind them).
  - `DreamMutationToolTests.DeductiveRequiresExistingSource`, `DeductiveRequiresAtLeastOneSource`, `InductiveRequiresTwoDistinctSources`, `SourcesFromAnotherCollectionAreRejected`, `TombstonedSourcesAreRejected`, `InvalidPatternTypeOrConfidenceIsRejected`, `ContradictionKindStoresLevelThree`, `DeleteRequiresOutdatedOrSupersededReason`, `DeleteOverCapIsRejected`, `ConfidenceMapsToStoredValue`.
  - `OmniHandlerTests.RunsDeductionThenInductionInOrder` (request order, and induction sees deduction's committed conclusions), `OneSpecialistFailingIsPartiallySucceeded` (stored error is `partially_succeeded:deduction_failed`), `RoundCapReasonIsRecorded`, `BothSpecialistsFailingFailsTheItem`, `CardConflictIsPartiallySucceeded`, `OmniSetsLastDreamAtAndSubtractsSnapshot`, `TransientProviderFailureReleasesWithoutCharge`, `RetryAfterLeaseLossSkipsCommittedDeduction` (the deduction commit lands, the lease is lost before induction; the retried item calls only the induction agent, asserted on the scripted client's call log), `TransientFailureInInductionDoesNotRerunDeduction`.
  - `DreamHandlerTests.BeginIsTheFirstStoreCall` (a call-recording store), `CancelledIdleDreamCallsNoModel`, `PendingDerivationBlocksRecheck`, `ManualDreamIsNotCancelledByActivity`, `PromotedRebuildIsHonouredEvenIfLeasedPayloadWasStale`, `LeaseLostStopsSilently`, `DeletingResourceEndsWithResourceDeleted`, `UnregisteredDreamTypeFailsPermanently`, `CardRefreshDispatchesToTheKeyedRun` (a fake keyed `IDreamRun`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DreamMutationTool|FullyQualifiedName~OmniHandler|FullyQualifiedName~DreamHandler"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, then `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D2, D5, D7, D8, D22, D23 Δ text in the PR). Commit: `feat(dream): add the dream handler and the omni dream`.

---

## Task 6: `card_refresh` dream (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/CardRefreshDream.cs`, `CardRefreshSpecialist.cs`
- Modify: `src/Nachos.Hosting/NachosDreamerBuilderExtensions.cs` (register `CardRefreshDream` as a keyed scoped `IDreamRun` for `DreamType.CardRefresh`)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/CardRefreshHandlerTests.cs`

**Depends on:** Task 5 (merged whole, which defines `IDreamRun` and the handler). **Docker:** no.

**Contracts.** The specialist has only `search_conclusions`, `search_messages` and `update_peer_card` (D8); it cannot create or delete conclusions. It reads the card and its `UpdatedAt` from `DreamSnapshot` (the same value `BeginAsync` returned). `Request.Rebuild = true` presents an empty card to the model (the existing card is not injected), and the commit still carries the snapshot `UpdatedAt` for conflict detection. It commits once, completing, with no phase; `card_refresh` never moves the scheduler gates (D20). A specialist failure fails the item through the queue's normal policy (a single specialist cannot be partial); a `card_conflict` completes `PartiallySucceeded` (added by the store).

- [ ] **Step 1:** Write the tests. `CardRefreshHandlerTests.OnlyCardAndSearchToolsAreOffered`, `RebuildStartsFromAnEmptyCard`, `NonRebuildInjectsTheExistingCard`, `CommitsThroughPolicyValidatedCardOnly`, `StaleCardIsReportedAsCardConflict`, `DoesNotMoveSchedulerGates`, `DeletionTriggerIsNeverIdleCancelled`, `NoCardChangeStillCompletes`, `ManualRebuildPromotedOntoDeletionItemRunsAsRebuild`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~CardRefreshHandler"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Dream"` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D18, D19, D20 Δ text in the PR). Commit: `feat(dream): add the card_refresh dream`.

---

## Task 7: Deletion refresh behaviour, end to end (Author B)

**Files:**
- Modify: `src/Nachos.Core/Deletion/DeletionService.cs` (drop the M3 "no card_refresh" comment; document the store-level cascade and enqueue), `src/Nachos.Core/Memory/ConclusionService.cs` (the `DeleteAsync` summary describes the cascade and refresh; behaviour is the store's)
- Create (tests): `test/Nachos.Core.Tests/Deletion/DeletionRefreshTests.cs`
- Modify (tests): `test/Nachos.Core.Tests/Deletion/DeletionServiceTests.cs`

**Depends on:** Task 2 (merged whole). **Docker:** no.

**Contracts.** The behaviour lives in the stores (Task 2). This task pins it through the public Core entry points on the InMemory store and removes the stale comments, so a regression in the wiring (for example a handler that stops calling the store step) fails here: `DeletionService` over a session deletion enqueues one delayed refresh per affected pair; `ConclusionService.DeleteAsync` cascades and enqueues; a workspace being deleted gets nothing.

- [ ] **Step 1:** Read `ConclusionService.DeleteAsync` and the `DeletionService` tests, pin current behaviour, then write the tests. `DeletionServiceTests.NoRefreshForAWorkspaceBeingDeleted`, `DeletionRefreshTests.SessionDeletionEnqueuesRefreshForAffectedPairs`, `DirectConclusionDeletionCascadesAndEnqueuesRefresh`, `RefreshIsDelayedByTheFixedDefault`, `UnaffectedPairsGetNoRefresh`, `SessionDeletionLeavesTheRefreshItemPending`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DeletionRefresh|FullyQualifiedName~DeletionService"`. Expected: FAIL for the refresh tests.
- [ ] **Step 3:** Implement (comment and documentation changes; any wiring gap the tests expose).
- [ ] **Step 4:** Re-run, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Deletion"` to confirm M3 behaviour is intact, then `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D11 Δ text in the PR). Commit: `test(deletion): pin the cascade and card_refresh enqueue end to end`.

---

## Task 8: Derived reasoning chain and single-embedding prefetch (Author B)

**Files:**
- Modify: `src/Nachos.Core/Dialectic/Tools/GetReasoningChainTool.cs` (`direction`), `src/Nachos.Core/Dialectic/DialecticService.cs` (prefetch includes derived; embeds once), `src/Nachos.Core/Memory/RepresentationBuilder.cs` and `src/Nachos.Core/Memory/RepresentationQuery.cs` (optional pre-embedded vector), `src/Nachos.Core/Dialectic/Tools/DialecticToolNames.cs` only if the schema text changes
- Create (tests): `test/Nachos.Core.Tests/Dialectic/DerivedChainVisibilityTests.cs`, `DialecticPrefetchTests.cs`
- Modify (tests): `test/Nachos.Core.Tests/Dialectic/GetReasoningChainToolTests.cs`, `test/Nachos.Core.Tests/Memory/RepresentationBuilderTests.cs`

**Depends on:** Task 2 (merged whole). **Docker:** no.

**Contracts.** `direction = premises` (default, M4 behaviour byte-for-byte), `derived` (BFS over `ListDerivedFromAsync`), or `both`; depth and result bounds unchanged (M4 caps); every returned id passes `VisibilityPolicy` and `ToolProjection`. Prefetch adds the derived conclusions of the explicit conclusions it retrieved (bounded by the existing prefetch caps), after visibility. The query's first chunk is embedded once per prefetch and the vector reused for the explicit and higher-level ranks (D16).

- [ ] **Step 1:** Write the tests. `GetReasoningChainToolTests.DefaultDirectionIsPremisesAndUnchanged`, `DerivedDirectionWalksConclusionsFromPremise`, `BothDirectionsDeduplicate`, `DerivedWalkRespectsDepthBound`; `DerivedChainVisibilityTests.ReverseQueryHidesDisallowedSessions`; `DialecticPrefetchTests.PrefetchIncludesDerivedConclusions`, `PrefetchEmbedsTheQueryOnce`, `PrefetchWithoutHigherLevelsStillEmbedsOnce`; `RepresentationBuilderTests.PreEmbeddedQueryIsNotEmbeddedAgain`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DerivedChain|FullyQualifiedName~GetReasoningChainTool|FullyQualifiedName~DialecticPrefetch|FullyQualifiedName~RepresentationBuilder"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, plus `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Dialectic"` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D9, D16 Δ text in the PR). Commit: `feat(dialectic): traverse derived conclusions and embed the prefetch query once`.

---

## Task 9: Corroboration citation union, deriver side (Author B)

**Files:**
- Modify: `src/Nachos.Core/Deriver/ConclusionDeduplicator.cs`, `src/Nachos.Core/Deriver/DeduplicationResult.cs` (corroborations carry source message ids), `src/Nachos.Core/Deriver/DeriverService.cs` (`BuildChangesAsync` fills `CorroborationSources`; Task 3 also edited this file for the poke, so this task starts from Task 3's merged state)
- Create (tests): `test/Nachos.Core.Tests/Deriver/CorroborationCitationTests.cs`
- Modify (tests): `test/Nachos.Core.Tests/Deriver/ConclusionDeduplicatorTests.cs`, `test/Nachos.Core.Tests/Deriver/DeriverFixture.cs` (only if the fixture needs the new field)

**Depends on:** Tasks 2 and 3 (merged whole). **Docker:** no.

**Contracts.** `DeduplicationResult.Corroborations` becomes a list of `(ConclusionId, SourceMessageIds)`. `BuildChangesAsync` forwards the new fact's source message ids for each corroborated conclusion; the stores merge them (Task 2). No change to which facts are corroborated.

- [ ] **Step 1:** Write the tests. `CorroborationCitationTests.CorroboratedFactCitesAllItsSourceMessages`, `UnionKeepsExistingCitationsFirst`, `DuplicateCitationsAreNotRepeated`, `ExactAndSemanticCorroborationBothCarrySources`; `ConclusionDeduplicatorTests.CorroborationsCarrySourceMessageIds`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~CorroborationCitation|FullyQualifiedName~ConclusionDeduplicator|FullyQualifiedName~DeriverTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Deriver"` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D10 Δ text in the PR). Commit: `feat(deriver): cite every source message of a corroborated conclusion`.

---

## Task 10: Reconciler interval guard (Author B)

**Files:**
- Modify: `src/Nachos.Core/Worker/ReconcilerService.cs` (construction guard)
- Modify (tests): `test/Nachos.Core.Tests/Worker/ReconcilerTests.cs` (direct-construction and delay tests)
- Create (tests): `test/Nachos.Worker.Tests/ReconcilerOptionsValidationTests.cs` (the start-up validation pins, through the registration extension)

**Depends on:** the pinned base. **Docker:** no.

**Contracts.** Start-up validation already rejects `Interval <= 0` and `MaxInterval < Interval` (D15); the tests pin that. `ReconcilerService` additionally rejects a non-positive interval or `MaxInterval < Interval` at construction, so a directly built service never calls `Task.Delay` with a zero or negative delay (a hot loop).

- [ ] **Step 1:** Write the tests. `ReconcilerOptionsValidationTests.StartUpRejectsZeroAndNegativeIntervals`, `StartUpRejectsMaxIntervalBelowInterval`; `ReconcilerTests.DirectConstructionRejectsNonPositiveInterval`, `DirectConstructionRejectsMaxIntervalBelowInterval`, `BackoffDelayIsNeverNonPositive`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~ReconcilerTests"` and `dotnet test test/Nachos.Worker.Tests --filter "FullyQualifiedName~ReconcilerOptionsValidation"`. Expected: the direct-construction tests FAIL (the start-up tests may already pass; that is the point of pinning them).
- [ ] **Step 3:** Implement the guard.
- [ ] **Step 4:** Re-run, then `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D15 Δ text in the PR). Commit: `fix(worker): reject non-positive reconciler intervals at construction`.

---

## Task 11: `schedule_dream` API, service and client (Author C)

**Files:**
- Create (Api): `src/Nachos.Api/Endpoints/DreamEndpoints.cs`
- Modify (Api): `src/Nachos.Api/Program.cs` (add `routes.MapDreamEndpoints();` with the other `Map…Endpoints` calls, before `MapNotImplementedEndpoints`), `src/Nachos.Api/Endpoints/NotImplementedEndpoints.cs` (remove `("POST", W + "/schedule_dream")`; `dreams/list`, `dreams/{run_id}` and `W/chat` stay), `src/Nachos.Api/Json/Requests.cs` (a new `ScheduleDreamRequest` record next to the other request records), `src/Nachos.Api/Json/NachosJsonContext.cs` (`[JsonSerializable(typeof(ScheduleDreamRequest))]`), `src/Nachos.Api/Json/NachosOpenApi.cs` (the route with `204`, `404`, `422`), `src/Nachos.Api/Auth/RouteRequirements.cs` (an explicit `("POST", W + "/schedule_dream") => RouteAccess.Workspace` arm; today an unlisted POST falls through to `RouteAccess.Admin`)
- Modify (service and abstractions): `src/Nachos.Abstractions/INachosClient.cs` (`ScheduleDreamAsync`); create `src/Nachos.Core/NachosService.Dreams.cs` (partial; validate, resolve configuration, `store.Dreams.ScheduleAsync` with `Trigger = Manual`, `AvailableAt = now`)
- Modify (Client): `src/Nachos.Client/NachosHttpClient.cs`, `WireRequests.cs` (an internal `ScheduleDreamRequest`), `WireJson.cs`. `RetryClassifier.cs` already classifies `schedule_dream` as `RetryCategory.Never`: no change.
- Create (tests): `test/Nachos.Api.Tests/ScheduleDreamEndpointTests.cs`, `test/Nachos.Client.Tests/ScheduleDreamClientTests.cs`
- Modify (tests, each assigned here): `test/Nachos.Api.Tests/WireCoverageTests.cs` (add an M5 implemented-route set holding `POST W/schedule_dream`, and update the existing "exactly these left the 501 list" assertions), `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs` (add the route at the workspace level; remove it from the `501` list), `test/Nachos.Api.Tests/OpenApiContractTests.cs` (the route, its operation and responses), `test/Nachos.Api.Tests/OpenApiPathParameterTests.cs` (the `schedule_dream` expectation changes from `["501"]` to `204`, `404`, `422`), `test/Nachos.Client.Tests/RequestShapeTests.cs`, `RoundTripTests.cs`, `RetryClassifierTests.cs`, `ErrorMappingTests.cs` (one case each for the new call)

**Depends on:** Task 1 (merged whole). **Docker:** no (the API factory uses the InMemory provider).

**Contracts.** Wire shape per the manifest `ScheduleDreamRequest` (consulted, not edited): required `dream_type` (`omni` | `card_refresh`) and `observer`; optional `observed` (defaults to `observer`), `rebuild` (default `false`), `session_id` (nullable). Statuses (D24): `204` with no body on success **and** on a deduplicated no-op or promotion; `404` for an unknown peer or session; `422` for a missing or invalid field, `rebuild = true` with `omni`, and a resolved `dream.enabled = false` or `reasoning.enabled = false` (Q10, Q11). The route needs workspace-level access (the level of other workspace writes). The OpenAPI document gains the route and its three responses. `W/jobs` is unchanged and lists no dream items.

- [ ] **Step 1:** Write the tests.
  - `ScheduleDreamEndpointTests.OmniReturns204AndEnqueuesOneItem`, `CardRefreshWithRebuildReturns204`, `RebuildOnOmniIs422`, `MissingObserverIs422`, `UnknownDreamTypeIs422`, `UnknownPeerIs404`, `UnknownSessionIs404`, `ObservedDefaultsToObserver`, `RepeatedRequestIsADeduplicatedNoOp204`, `ManualRequestPromotesAnIdleItemAndReturns204`, `DisabledDreamConfigurationIs422`, `DisabledReasoningConfigurationIs422`, `RequiresWorkspaceWriteAccess`, `PutCardStaysUnchecked` (existing `PUT P/card` accepts 41 entries and unprefixed text), `DreamsListAndRunStay501` (`dreams/list`, `dreams/{run_id}` and `W/chat` still return `501`), `JobsEndpointListsNoDreamItems`.
  - `WireCoverageTests`: the M5 set test; `ScopeMatrixTests`: the workspace-level row; `OpenApiContractTests`: the operation exists with `204`, `404`, `422` and the request body; `OpenApiPathParameterTests`: the new status expectation.
  - `ScheduleDreamClientTests.SendsWireShape`, `Maps422ToValidationException`, `Maps404ToNotFound`, `IsNeverRetried`; the four existing client test files gain their case.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Api.Tests --filter "FullyQualifiedName~ScheduleDream|FullyQualifiedName~WireCoverage|FullyQualifiedName~ScopeMatrix|FullyQualifiedName~OpenApiContract|FullyQualifiedName~OpenApiPathParameter"` and `dotnet test test/Nachos.Client.Tests --filter "FullyQualifiedName~ScheduleDream|FullyQualifiedName~RequestShape|FullyQualifiedName~RoundTrip|FullyQualifiedName~RetryClassifier|FullyQualifiedName~ErrorMapping"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run both commands (targeted reruns of exactly the files above), then `dotnet test test/Nachos.Api.Tests`, `dotnet test test/Nachos.Client.Tests` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS (the wire-manifest conformance tests must stay green).
- [ ] **Step 5:** No spec edit (D4, D18, D24 Δ text in the PR). Commit: `feat(api): schedule dreams manually`.

---

## Task 12: Offline evaluative evidence (Author C)

**Files:**
- Modify: `test/evals/Nachos.Evals/EvalCorpus.cs` (an optional `dream` block in a question script and a `cross_session` question kind), `EvalJson.cs` (the serializer entries for the new corpus types), `EvalHost.cs` (an arm that runs `omni` through the handler with a `ScriptedChatClient`; `Create` already calls `AddNachosWorker()` and accepts the AI registration callback), `EvalRunner.cs` (with/without-dream arms in offline mode only), `test/evals/README.md`
- Create: `test/evals/Nachos.Evals/DreamComparison.cs`, `test/evals/corpora/cross-session-dreaming.json` (synthetic; authorship line like the existing corpora)
- Create (tests): `test/evals/Nachos.Evals.Tests/DreamComparisonTests.cs`, `CrossSessionCorpusTests.cs`
- Modify (tests): `test/evals/Nachos.Evals.Tests/CorpusTests.cs` (the corpus enumeration includes the new file)

**Depends on:** Tasks 5, 6 and 8 (merged whole). **Docker:** no.

**Contracts.** The corpus has at least two sessions of messages whose answer needs a pattern across sessions (not stated in any one message). The **without** arm answers from explicit memory only; the **with** arm first runs a scripted `omni` dream (scripted tool calls create one inductive conclusion citing two explicit ones), then asks the same scripted question. The comparison reports, per arm, which conclusions the dialectic prefetch and the answer's evidence contained and whether the scripted answer scores correct. It is a deterministic **wiring** check: the scripts decide the answers, so it demonstrates that dream output reaches the dialectic and is cited, not that real models improve (D14). Offline only; `LiveGuard`, the live path and `evals-live.yml` are untouched, and the new corpus is rejected by the live runner's approval gate exactly as the others are.

- [ ] **Step 1:** Write the tests. `CrossSessionCorpusTests.CorpusLoadsAndHasCrossSessionQuestions`, `CorpusIsSyntheticAndCarriesAuthorship`; `CorpusTests` enumeration case; `DreamComparisonTests.WithoutDreamArmHasNoDreamConclusions`, `WithDreamArmSurfacesDreamConclusions`, `WithDreamArmCitesPremisesInEvidence`, `ComparisonIsDeterministicAcrossRuns`, `ComparisonRefusesLiveMode`, `ReportLabelsResultsAsOfflineWiringEvidence`. Re-run the existing `OfflineScriptedRunTests` and `LiveGuardTests` unchanged.
- [ ] **Step 2:** Run `dotnet test test/evals/Nachos.Evals.Tests --filter "FullyQualifiedName~DreamComparison|FullyQualifiedName~CrossSessionCorpus|FullyQualifiedName~CorpusTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, plus `dotnet test test/evals/Nachos.Evals.Tests` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS, with no network access and no environment variable required.
- [ ] **Step 5:** No spec edit (D14 Δ text in the PR). Commit: `test(evals): add offline cross-session and dream scenarios`.

---

## Task 13: Docs, AppHost smoke and spec amendments (Author C)

**Files:**
- Create: `docs/site/src/content/docs/concepts/dreaming.mdx`
- Modify (docs): `docs/site/src/content/docs/architecture.mdx`, `index.mdx`, `getting-started/introduction.mdx`, `concepts/memory-formation.mdx`, `concepts/dialectic-chat.mdx`, `guides/delete-data.mdx`, `guides/run-the-worker.mdx`, `guides/run-evals.mdx`; regenerate `reference/options.mdx` and `reference/compatibility.mdx` with `dotnet run --project eng/DocsGen`
- Modify: `README.md`, `eng/DocsGen/OptionsReference.cs` (render `DreamOptions` as `Dream`), `docs/superpowers/plans/2026-10-07-nachos-roadmap.md`, `docs/superpowers/specs/2026-10-07-nachos-design.md` (the **only** task that edits the spec; sections per the amendments table)
- Create (tests): `test/Nachos.DocsGen.Tests/DreamOptionsReferenceTests.cs`, `test/Nachos.AppHost.Tests/AppHostDreamSmokeTests.cs`

**Depends on:** Tasks 1 to 12 (each merged whole). **Docker:** yes (AppHost smoke).

**Contracts.** Docs say, plainly: dreaming is experimental (matching the public docs), what the three gates are, their defaults and the derivation-pending block, that manual dreams bypass the gates and are deduplicated (and that a manual request upgrades a waiting automatic one), what each specialist may do, that dream-run history endpoints return `501`, that `W/jobs` does not list dreams, and that the live improvement over M4 is **not yet measured**. The spec edits are Δ notes in the existing style (each cites its D-row), the roadmap and §20 row are updated to "shipped (offline evidence); live comparison outstanding", and the §9.4 item 14 gap is marked closed.

- [ ] **Step 1:** Write the tests. `DreamOptionsReferenceTests.OptionsReferenceRendersEveryDreamKeyWithItsSummary` (every `Dream:*` key has a type and a non-empty summary, modelled on `DialecticOptionsReferenceTests`); `AppHostDreamSmokeTests.ManualDreamCompletesWithFakeAi` (create workspace, peers and messages, `POST schedule_dream` returns `204`, the dream completes under the fake AI, `GET W/queue/status` shows no pending dream).
- [ ] **Step 2:** Run `dotnet test test/Nachos.DocsGen.Tests --filter "FullyQualifiedName~DreamOptionsReference"` and `dotnet test test/Nachos.AppHost.Tests --filter "FullyQualifiedName~AppHostDreamSmoke"`. Expected: FAIL.
- [ ] **Step 3:** Write the docs and spec amendments; regenerate the references.
- [ ] **Step 4:** Re-run both, then `./eng/ci/Invoke-DocsSite.ps1`, `npm --prefix .github\scripts run validate` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** Spec edit: yes (this is the owner of every row in the amendments table). Commit: `docs(dream): document dreaming and amend the spec for M5`.

---

## Requirement-to-task mapping

| Requirement (m5-scope@1) | Task(s) | Pinned by |
| --- | --- | --- |
| §11.10 scheduler gates (50 explicit, 60 min idle, 8 h; all must hold) | 3 | `DreamGateTests.AllThreeGatesMustHold` |
| Underived activity: `LastActivityAt` records only successful derivation, so a pending derivation blocks due and recheck | 1, 3, 5 | `DreamStoreContractTests.UnderivedActivityDoesNotAdvanceLastActivityAt`, `PendingDerivationIsScopedToObservedSenderAndObserverSnapshot`, `DreamGateTests.PendingDerivationBlocksDue`, `DreamHandlerTests.PendingDerivationBlocksRecheck` |
| New activity cancels a pending automatic idle dream (before any model call or mutation) | 1, 5 | `DreamStoreContractTests.BeginCancelsIdleItemWhenActivityAdvanced`, `DreamHandlerTests.CancelledIdleDreamCallsNoModel` |
| A manual request deduped onto an idle item survives idle cancellation | 1 | `ManualPromotesPendingIdleItem`, `ManualOntoLeasedUnstartedItemPromotes`, `PromotedItemSurvivesIdleBegin`, `SqlDreamConcurrencyTests.RacingScheduleAndBeginNeverLosesAManualRequest` |
| Dream-generated conclusions never count; cancelled and deleted consume no counts | 1, 3 | `CommitNeverTouchesLastActivityOrRaisesCount`, `CancelledAndDeletedCompletionsConsumeNoCounts`, `DreamGateTests.DreamGeneratedConclusionsNeverCount` |
| Existing `Collections` seam (`NewExplicitCount`, `LastActivityAt`, `LastDreamAt`); null timestamps insert-only | 1, 3 | `ListCandidatesFiltersByCountAndPagesById`, `CommitSetsLastDreamAtOnlyForCompletedOmni`, `NullTimestampsAreInsertOnly` |
| `omni`: Deduction then Induction, exact tool names, validation, fencing, no rerun of a committed phase | 4, 5 | `OmniHandlerTests.RunsDeductionThenInductionInOrder`, `RetryAfterLeaseLossSkipsCommittedDeduction`, `DreamMutationToolTests.*`, `DreamStoreContractTests.CommitWithLostLeaseWritesNothing` |
| `card_refresh`: search and card update only; rebuild; 40 entries and four prefixes, agent-written only | 4, 6, 11 | `CardRefreshHandlerTests.*`, `PeerCardPolicyTests.*`, `ScheduleDreamEndpointTests.PutCardStaysUnchecked` |
| `POST W/schedule_dream` (`omni` or `card_refresh`, `204`; `404`, `422`; wire and OpenAPI) | 11 | `ScheduleDreamEndpointTests.*`, `WireCoverageTests`, `ScopeMatrixTests`, `OpenApiContractTests`, `OpenApiPathParameterTests` |
| Reasoning chain derived (reverse) query; M4 prefetch returns derived | 2, 8 | `ConclusionChainContractTests.*`, `GetReasoningChainToolTests.DerivedDirectionWalksConclusionsFromPremise`, `DialecticPrefetchTests.PrefetchIncludesDerivedConclusions` |
| §13 unsupported tombstones plus enqueued `card_refresh` (session deletion, direct deletion, support cascade; admitted and serialized, `SessionId` null) | 1, 2, 7 | `ConclusionCascadeContractTests.*`, `DeletionContractTests.DerivedOfDerivedChainTombstonesToFixpoint`, `PurgeEnqueuesOneDelayedCardRefreshPerPair`, `SqlDreamConcurrencyTests.ConcurrentSessionPurgeAndWorkspaceAcceptanceRace`, `DeletionRefreshTests.*` |
| §9.4 item 14 corroboration citation union | 2, 9 | `M3StoreContractTests.CorroborationMergesSourceMessageIdsInOrder`, `CorroborationCitationTests.CorroboratedFactCitesAllItsSourceMessages` |
| Outcomes `Succeeded` / `PartiallySucceeded` (§10.4), canonical reasons, test inspection, telemetry only | 1, 5 | `DreamOutcomesTests.*`, `OmniHandlerTests.OneSpecialistFailingIsPartiallySucceeded`, `DreamStoreContractTests.PartialOutcomeIsStoredAsSucceededWithCanonicalError`, `CardConflictIsAddedToPartialReasons`, `JobsEndpointListsNoDreamItems` |
| M4 follow-up: Reconciler timer with invalid intervals | 10 | `ReconcilerTests.DirectConstruction*`, `ReconcilerOptionsValidationTests.*` (D15) |
| M4 follow-up: duplicate first-chunk embedding | 8 | `DialecticPrefetchTests.PrefetchEmbedsTheQueryOnce` (D16) |
| M4 follow-up: derived chain (required in) | 2, 8 | D9 |
| M4 follow-up: `StrictJsonData.ToCanonical` per-scalar clone | none | D17: out of scope, decision recorded, no change |
| D-12: offline evals, deterministic with/without comparison; live outstanding | 12, 13 | `DreamComparisonTests.*`; Done checklist and Owner actions |
| Schema additive and AutoSafe; InMemory parity (§7.3) | 1, 2 | `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe`, both-provider contract classes |
| Every new read through `VisibilityPolicy` (§11.8) | 4, 5, 8 | `DreamToolsVisibilityTests.*`, `DerivedChainVisibilityTests.*` |
| Reuse M4 framework pieces; no Agent Framework (§11.1) | 4 | "Reuse decisions" table; Q1 |
| Telemetry `nachos.agent`, `nachos.prompt`; `nachos.dream.outcome` | 4 | `DreamAgentLoopTests.TagsAgentAndPromptOnEveryCall`, `DreamTelemetryTests.*` |
| Out of scope: M6, M7, `W/chat`, `dreams/list`, `dreams/{run_id}` | none | `DreamsListAndRunStay501` keeps them at `501` |

---

## M5 Done checklist

**Merge** (agents can complete and verify all of this offline):

- [ ] Tasks 1 to 13 merged into the integration branch, each only after its own build and named tests were green; CI green: `dotnet build Nachos.slnx -warnaserror`, `dotnet test Nachos.slnx` (Docker-backed tests included on the CI runner), `npm --prefix .github\scripts run validate`, `./eng/ci/Invoke-DocsSite.ps1`.
- [ ] Every Review Focus item has its named tests passing on **both** providers where it touches a store, including the two SQL race tests.
- [ ] `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe` passes; no non-additive schema change exists in the diff.
- [ ] A manual `omni` completes under the fake AI in the AppHost smoke; `dreams/list`, `dreams/{run_id}` and `W/chat` still return `501`; `W/jobs` lists no dream items.
- [ ] Offline cross-session and dream scenarios run with a deterministic with/without-dream comparison and are labelled offline wiring evidence in the report and docs.
- [ ] The four M4 follow-ups have a recorded decision (D9, D15, D16, D17) and, where code changed, their tests; `StrictJsonData` is untouched.
- [ ] The spec amendments table is fully applied by Task 13 and no other task touched the spec.
- [ ] No live LLM request, Azure call, `NACHOS_EVALS_LIVE_APPROVED`, or `evals-live.yml` dispatch happened in any task.

**Release tag** (owner-run; **OUTSTANDING**, never claimed by an agent):

- [ ] The §20 M5 exit criterion "Eval shows an improvement over M4 on cross-session questions" is measured by a **controlled live comparison**, run by the owner, on **identical scenarios** for M4 and M5 (same corpora, same models and settings, same question set), with results and cost recorded. Until then the milestone is documented as merged on offline evidence with this criterion outstanding. This is the explicit release prerequisite from the owner proxy decision of 2026-12-17.
- [ ] The owner has answered the questions marked "blocks release" below, or accepted their defaults.

---

## Owner actions requested (not performed by agents)

1. **Run the live cross-session comparison** (release prerequisite). From a machine with approved model credentials, run the owner-gated live evals for the M4 tag and the M5 branch on identical corpora (including `cross-session-dreaming.json`) and the same models, using the process in the "Run evals" guide, then record the scores and cost. Only the owner sets `NACHOS_EVALS_LIVE_APPROVED` or dispatches `evals-live.yml`.
2. Decide Q1 to Q11, or accept the defaults.
3. Open (or approve opening) a follow-up issue for `dreams/list` and `dreams/{run_id}` run history (Q2).
4. When #38 and #44 merge, retarget the M5 pull request to `main` and merge the updated base into it (the parent does this; agents do not rewrite history).

---

## Owner questions

| # | Question | Proposed default | Blocks |
| --- | --- | --- | --- |
| Q1 | Revisit the Agent Framework decision at M5 (M4 Q1 said "revisit at M5")? | No: keep the Nachos-owned loops. Plain `AIFunction`s keep a later move cheap (§11.1). | Nothing |
| Q2 | Should `dreams/list` and `dreams/{run_id}` ship with M5? | No: they stay `501` and documented; a run-history store is a follow-up issue. | Nothing (scope) |
| Q3 | Is `PartiallySucceeded` as "Succeeded + canonical reason text" acceptable, or should the status CHECK widen (a non-AutoSafe change needing a reviewed migration)? | Succeeded + canonical text (D2, D23). | Task 1 |
| Q4 | Keep the §11.10 defaults of 50 new explicit conclusions, 60 minutes idle, 8 hours between dreams, and count only deriver-inserted conclusions? | Yes; API-created conclusions do not count (D20). | Task 3 |
| Q5 | Agent names `dream-deduction`, `dream-induction`, `dream-card-refresh` and their model profile (the dialectic's `medium` profile)? | Yes; one profile per agent, pinned by `FallbackPin`. | Task 4 |
| Q6 | Which models and settings does the owner want for the live comparison? | The M4 live settings, unchanged, for both arms. | Release tag |
| Q7 | Open a follow-up for `StrictJsonData.ToCanonical` only if a future measurement shows cost? | Yes: out of scope for M5, no change now (D17). | Nothing |
| Q8 | Should direct conclusion deletion (not only session deletion) cascade and enqueue a `card_refresh`, and is a fixed 5-minute coalescing delay (not configurable) right? | Yes to both. | Task 2 |
| Q9 | On a stale card (the card changed while a dream ran), drop the dream's card write? | Yes: drop it and report `PartiallySucceeded` with `card_conflict`; the next refresh reconciles. | Task 1 |
| Q10 | Should manual dreams honour `dream.enabled = false` and `reasoning.enabled = false` (`422`)? Honcho's docs say only that manual dreams bypass the threshold and cooldown. | Yes, honour them: an operator who disabled dreaming does not expect dreams. | Task 11 |
| Q11 | Should `rebuild = true` on an `omni` dream be `422` or silently ignored? The docs describe `rebuild` as a `card_refresh` option only. | `422` (an explicit rejection beats a silent no-op). | Task 11 |
