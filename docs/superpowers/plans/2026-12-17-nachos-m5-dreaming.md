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
- **Visibility.** Every new memory read goes through `VisibilityPolicy` (§11.8): the dream tools, `get_recent_conclusions`, the reverse chain query and the prefetch. Dream agents read **as the observer** (M4 D8). A dream's own context never contains data the observer could not read through the API. A manual request's `session_id` only **narrows** two tools (`search_messages`, `get_recent_conclusions`) to that session; it never widens what the policy allows (D29).
- **Telemetry.** Exactly one new source and meter `Nachos.Dream`, carrying one span `nachos.dream` (one per handled dream) and one counter `nachos.dream.outcome` (tags `type`, `outcome`), plus the existing `nachos.agent` and `nachos.prompt` tags on every model call (D12). Nothing else is added.
- **Admission and fencing.** Every write is made under the §13.1 barrier. A producer (`ScheduleAsync`, the deletion enqueue) takes the workspace row (S), then a named session row (S) when it names one, then a transaction-scoped SQL application lock per dream unit (sorted by unit key when a write covers several pairs), then its item row locks (D26). A worker write (`BeginAsync`, `CommitAsync`, `CancelAsync`) first proves its lease, then takes `WriteAdmission.AdmitWorkerAsync`, and **never waits for the application lock** (only producers take it). Lock order is lease rows, workspace, sessions, application lock (producers only), child rows (items). A lost lease (`LeaseLostException`) stops the handler silently. A write under a `Deleting` resource is discarded and completes the item `Succeeded` with reason `resource_deleted`.
- **Test conventions (I9).** Every test list marks a **guard** test with `(guard)`: it pins behaviour that already holds on the pinned base, so it passes in the red step, and the PR records one mutation per guard (break the guarded behaviour, watch the test fail, restore) in its description. Every other test is **red-first**: before the implementation it must fail for the intended reason (a missing type, or an assertion about the new behaviour, never an unrelated setup failure); the red step records the failing message for the one test of each group named in the step. Concurrency tests assert intermediate state (what is visible after each racing step), not only the final state, and also have a deterministic sequential twin per ordering.
- **No stubs as features.** Anything `501` stays documented as `501`; no endpoint, tool or option ships that does nothing (a tool that exists is wired, validated and tested).
- **Interfaces flow forward.** Abstractions (A) → stores (A) → Core/Hosting (B) → Api/Client/evals/docs (C). No task adds a reference from a lower layer to a higher one (`Nachos.Architecture.Tests` guards this).
- **Docker.** Only tasks marked `Docker: yes` need it (SQL Server contract tests via Testcontainers, the AppHost smoke). Everything else runs without Docker. Local DB prefix, when a task needs a throwaway database: `salsa_<guid>`; this plan does not expect to need it.
- **Coding standards.** Sealed classes, one constructor, `CancellationToken ct` last, `IReadOnlyList<T>` on public signatures, nullable annotations on, one major type per file, comments explain why, no placeholder markers in code or docs, errors via the existing `NachosException` hierarchy.
- **Out of scope for M5 (stated, not deferred silently).** M6 and M7 work, `POST W/chat` (stays `501`), `dreams/list` and `dreams/{run_id}` (stay `501`), scope session removal, any change to `StrictJsonData` (D17) and any benchmark project work.

---

## Ownership and sequencing

Three authors work in parallel on **disjoint exact file lists**. A file appears under exactly one author. Cross-author needs are met by Task 1, which lands first and whole.

```
Task 1 (A: contracts, dream store, app-locked enqueue, support cascade) ──┬── Task 2 (A: chain, corroboration, deletion stores, deletion admission)
                                                                          ├── Task 3 (B: options, gate, scheduler, no-op trigger) ── Task 4 (B: agent framework)
                                                                          └── Task 11 (C: schedule_dream API/client; also needs Task 2)
Tasks 3, 4 ── Task 5 (B: handler + omni + dead-letter hook) ── Task 6 (B: card_refresh)
Task 2 ──┬── Task 7 (B: deletion behaviour, end to end) ──────┐
         ├── Task 8 (B: derived chain + prefetch) ───────────┤
         ├── Task 9 (B: corroboration union; also needs Task 3)
         └── Task 11 (C: schedule_dream API/client; also needs Task 1)
Task 10 (B: Reconciler guard)  (independent; starts at once)
Tasks 5, 6, 8 ── Task 12 (C: offline evals, drain fix) ── Task 13 (C: docs, AppHost smoke, spec amendments; needs 1 to 12)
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

**Stated cross-ownership and design exceptions.** Each is named in the task that makes it and recorded in D32. None can collide because the dependency lines serialize every file two tasks touch.

- **E1: `IMemoryStore.Dreams` forwarders (Task 1).** Adding `IDreamStore Dreams { get; }` breaks every wrapper that forwards the store's members. Task 1 edits exactly one line (`public IDreamStore Dreams => inner.Dreams;`, or `_inner.Dreams` where the field is `_inner`) in five files in other authors' directories: `test/Nachos.Core.Tests/Worker/ObservedStore.cs` (B), `test/Nachos.Api.Tests/Auth/AdmissionReplayTests.cs` (inner `CountingStore`, C), `test/Nachos.Api.Tests/IdempotencyTests.cs` (inner `CountingStore`, C), `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs` (C), `test/evals/Nachos.Evals/FailedEmbeddingsStore.cs` (C). Task 1 Step 1 searches for **every** implementer or decorator of **every** interface that any task of this plan changes (`IMemoryStore`, `IConclusionStore`, `IDeletionStore`, `IWorkQueue`, `IWorkHandler`) and lists any beyond those named here in its PR.
- **E2: `IConclusionStore.ListDerivedFromAsync` forwarder (Task 2).** `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs` contains a private nested `PausingConclusionStore : IConclusionStore` that forwards every method. Task 2 (A) adds the one forwarder there (C's directory). The other `IConclusionStore` implementers are `SqlConclusionStore` and `InMemoryConclusionStore` (A). `IDeletionStore` keeps its signature, so `ObservedStore` needs no change for it.
- **E3: `DeletionServiceTests.cs` pending count (Task 2).** `test/Nachos.Core.Tests/Deletion/DeletionServiceTests.cs` (B's directory, lines 89 to 92) asserts `Totals.Pending.ShouldBe(0)` with the comment "D7: M3 enqueues no dream". Task 2 changes the assertion to expect the one delayed refresh unit as `Pending` and reruns `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Deletion"`. Task 7 (B) starts after Task 2 and adds only net-new tests to that file.
- **E4: InMemory test access (Task 1).** `src/DataLayer/Nachos.DataLayer.InMemory/Nachos.DataLayer.InMemory.csproj` gains `<InternalsVisibleTo Include="Nachos.Core.Tests" />` (today only `Nachos.DataLayer.InMemory.Tests` has it), and `InMemoryMemoryStore.Seeding.cs` gains an internal `ReadDreamItems()`. This lets the Core deletion tests (which run on the InMemory store) inspect dream items. Exposing internals to a test project is a design warning; the alternative (a public read on the store interface) would put a test-only member in the product API, which is worse.
- **E5: `NachosApiFactory` (Task 3).** `test/Nachos.Testing/NachosApiFactory.cs` (A's directory) removes `QueueConsumerService` and `ReconcilerService` when `RunWorkerLoops` is false. Task 3 (B) adds `|| type == typeof(DreamScheduler)` so API tests never run the scheduler by default.
- **E6: shared files inside one author.** `NachosDeriverBuilderExtensions.cs` is edited by Task 3 (the no-op trigger registration) and Task 4 (`UseFakeAI` documentation), `NachosDreamerBuilderExtensions.cs` by Tasks 3, 5 and 6, `DeriverService.cs` by Tasks 3 and 9; the dependency lines serialize them (Task 4 starts after Task 3).

**Parallel-start rules**

1. Task 1 lands first and whole (build green and its named tests passing). Until it merges, only Task 10 (independent) may start. Author C may prepare the synthetic corpus JSON of Task 12 offline but opens no pull request until Tasks 5, 6 and 8 are merged.
2. After Task 1: Tasks 2 and 3 start in parallel. Task 4 starts when Task 3 is merged. Task 5 starts when Tasks 3 and 4 are merged. Task 6 starts when Task 5 is merged. Tasks 7 and 8 start when Task 2 is merged. Task 9 starts when Tasks 2 and 3 are merged. Task 11 starts when Tasks 1 and 2 are merged (the `409` on direct deletion needs Task 2's admission).
3. Task 12 (C) starts when Tasks 5, 6 and 8 are merged. Task 13 (C) is last and is the **only** task that edits the spec file.
4. A shared-file collision is a plan bug: if an author needs a file owned by another author that E1 to E5 do not name, they stop and ask the coordinator rather than editing it. Files edited by two tasks of the same author are listed in E6.

**Spec amendments: section → owning task.** Tasks 1 to 12 do **not** edit the spec; each records its Δ text in its PR description under the D-row it resolves. Task 13 is the one downstream documentation task that writes all of them into `docs/superpowers/specs/2026-10-07-nachos-design.md`.

| Spec § | Owner | Content (D-rows) |
| --- | --- | --- |
| §4.2 | Task 13 | Reasoning-chain row: M5 ships the derived direction and the prefetch includes it (D9); the spec's `DreamOrchestrator` is realised by `DreamHandler`, `OmniDream`, `CardRefreshDream` and `DreamScheduler` (D39) |
| §7.2 | Task 13 | One additive index on `Collections`; `LastDreamAt` now written by dreams; insert-only nulls (D1, D20) |
| §8 | Task 13 | `Dream` deployment section keys (D6) |
| §9.3 | Task 13 | `schedule_dream` implemented with `204`, `404`, `409`, `422`; `dreams/list` and `dreams/{run_id}` stay `501` (D4, D24, D37) |
| §9.4 items 13, 14 | Task 13 | Corroboration citation union shipped; known gap closed (D10) |
| §10.1 | Task 13 | Dream payload, started marker, per-trigger dedupe and promotion, session scope, per-phase progress (D3, D5, D22, D29) |
| §10.4 | Task 13 | `PartiallySucceeded` encoding, canonical reasons (incl. `disabled`), cancelled and deleted completions, telemetry-only `Failed` and `Unknown` outcomes (D2, D23, D30) |
| §10.5 | Task 13 | `DreamScheduler` shipped, what triggers it, tick backoff (D7, D36) |
| §11.7 | Task 13 | Dream agent names, tools and caps (D8) |
| §11.10 | Task 13 | Gate evaluation, derivation-pending block, cancel rule, counter semantics, dead-letter cooldown, enabled re-check (D5, D7, D20, D21, D25, D33, D34) |
| §13, §13.1 | Task 13 | Fixpoint tombstoning without an iteration cap, same-collection re-resolution at commit, the delayed `card_refresh`, its admission and application-lock serialization (D11, D26, D27, D28, D38) |
| §18, §19 | Task 13 | Dream work counted as due work; queue-status semantics for delayed items; `nachos.dream` span and `nachos.dream.outcome` counter only (D12, D35) |
| §20 | Task 13 | M5 row: shipped scope, exit criterion split into offline evidence (merged) and the owner-run live comparison (outstanding) (D14) |

---

## Review Focus

Reviewers check these first. Each item is pinned by named tests; a reviewer who finds a gap here asks for a new failing test, not a comment.

1. **Visibility on every dream read.** `DreamToolsVisibilityTests.EveryReadToolFiltersThroughPolicy`, `DerivedChainVisibilityTests.ReverseQueryHidesDisallowedSessions`, `DreamAgentContextTests.ContextNeverIncludesInvisibleMemory`.
2. **Fencing, admission and lease loss.** `DreamStoreContractTests.CommitWithLostLeaseWritesNothing`, `BeginWithLostLeaseThrows`, `CommitUnderDeletingResourceIsDiscarded`, `ScheduleForDeletingWorkspaceConflicts`, `BeginAndCommitDoNotWaitForTheProducerLock`, `DreamHandlerTests.LeaseLostStopsSilently`, `DeletionContractTests.PurgeDoesNotThrowConflictWhenWorkspaceDeleting`.
3. **Scheduler gates, derivation-pending block and the cancel rule.** `DreamGateTests.AllThreeGatesMustHold`, `DreamGateTests.PendingDerivationBlocksDue`, `DreamStoreContractTests.PendingDerivationIsScopedToObservedSenderAndObserverSnapshot`, `DreamStoreContractTests.BeginCancelsIdleItemWhenActivityAdvanced`, `DreamStoreContractTests.BeginCancelsIdleItemWhileDerivationPending`, `BeginRechecksEveryGateForAnUnstartedIdleItem`, `DreamHandlerTests.CancelledIdleDreamCallsNoModel`, `DreamGateTests.DreamGeneratedConclusionsNeverCount`.
4. **A promoted manual request survives idle cancellation; intentional no-ops do not become new runs.** D29 takes precedence over D5 promotion: a scoped request coalesced onto an unscoped idle item leaves it idle and it may still be cancelled. A started item is never joined. `DreamStoreContractTests.ManualPromotesPendingIdleItem`, `ManualOntoLeasedUnstartedItemPromotes`, `PromotedItemSurvivesIdleBegin`, `ManualOntoStartedItemIsNoOpForBothTypes`, `DreamLeaseClaimsExactlyOneItem`, `SqlDreamConcurrencyTests.RacingScheduleAndBeginNeverLosesAManualRequest` (unscoped manual request); session scope: `DreamStoreContractTests.SessionScopePromotionRules`, `DreamToolsScopeTests.SearchMessagesAndRecentConclusionsFilterBySession`.
5. **Deletion enqueue admission and race.** `DeletionContractTests.PurgeEnqueuesOneDelayedCardRefreshPerPair`, `PurgeEnqueuesNothingForAWorkspaceBeingDeleted`, `WorkspaceDeletionPurgesPendingRefresh`, `DeletionPurgeContractTests.DeletionDedupePreservesManualRebuild`, `SqlDreamConcurrencyTests.PurgeStepThenAcceptance`, `AcceptanceThenPurgeStep`, `ConcurrentSessionPurgeAndWorkspaceAcceptanceRace`, `ProducerDeadlockIsRetriedBoundedTimes`.
6. **Server-side validation of mutation tools.** `DreamMutationToolTests.DeductiveRequiresExistingSource`, `InductiveRequiresTwoDistinctSources`, `SourcesFromAnotherCollectionAreRejected`, `DeleteRequiresOutdatedOrSupersededReason`.
7. **Peer-card policy binds agents only.** `PeerCardPolicyTests.AgentCardCapsAtFortyEntries`, `EveryEntryNeedsACategoryPrefix`, `ScheduleDreamEndpointTests.PutCardStaysUnchecked`, `CardRefreshHandlerTests.RebuildStartsFromAnEmptyCard`.
8. **Outcomes, progress and durable reasons.** `DreamOutcomesTests.ClassifiesEveryCanonicalError`, `DeadLetteredIsFailed`, `UnrecognizedSucceededTextIsUnknown`, `OmniHandlerTests.OneSpecialistFailingIsPartiallySucceeded`, `OmniHandlerTests.BothSpecialistsFailingFailsTheItem`, `OmniHandlerTests.RetryAfterLeaseLossSkipsCommittedDeduction`, `OmniHandlerTests.BothPhasesUpdateCardWithoutConflict`, `DreamStoreContractTests.DeductionCardConflictPersistsAcrossLeaseLoss`, `SuccessfulCompletionClearsPriorError`.
9. **AutoSafe schema and provider parity.** `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe` plus every `DreamStoreContractTests`, `ConclusionCascadeContractTests` and `ConclusionChainContractTests` method running on both providers.
10. **Deletion fixpoint and commit-time source re-resolution.** `DeletionContractTests.DerivedOfDerivedChainTombstonesToFixpoint`, `ConclusionCascadeContractTests.CascadeTerminatesOnSourceCycles`, `CascadeHandlesDeepChains`, `DreamStoreContractTests.CommitDropsCreatedRowWhoseSourceWasPurged`, `SqlDreamConcurrencyTests.CommitRacingSourcePurgeNeverLeavesALiveRowOverTombstonedSources`.
11. **Corroboration union.** `M3StoreContractTests.CorroborationMergesSourceMessageIdsInOrder`, `CorroborationCitationTests.CorroboratedFactCitesAllItsSourceMessages`.
12. **Derived chain and prefetch.** `GetReasoningChainToolTests.DerivedDirectionWalksConclusionsFromPremise`, `DialecticPrefetchTests.PrefetchEmbedsTheQueryOnce`.
13. **Wire and route registration.** `WireCoverageTests`, `ScopeMatrixTests`, `OpenApiContractTests`, `OpenApiPathParameterTests` (Task 11 reruns each by name).
14. **Evidence honesty.** `DreamComparisonTests.WithDreamArmSurfacesDreamConclusions` proves *wiring* offline; the docs and the Done checklist never describe it as a quality result.

---

## Spec-vs-code divergences (resolved by this plan)

| # | Spec or Honcho docs say | Code on the pinned base | Plan |
| --- | --- | --- | --- |
| D1 | §7.2: `Collections` carries the dream counters; §11.10 scans them every cycle | Columns exist; the existing clustered key pages by `Id` | One additive covering nonclustered index `IX_Collections_DreamDue (Id) INCLUDE (WorkspaceId, ObserverPeerId, ObservedPeerId, NewExplicitCount, LastActivityAt, LastDreamAt)` filtered on `NewExplicitCount > 0`. Keyset pages seek by `Id`; count is a residual predicate and must include the positive-count bound explicitly (the option minimum is positive). A `Create` of an index is AutoSafe. No other schema change. |
| D2 | §10.4: `PartiallySucceeded` is a status | `WorkItems.Status` CHECK allows 0 to 3; widening it alters an existing constraint and is **not** AutoSafe | `PartiallySucceeded` is stored as Status `Succeeded` with the canonical `Error` text in D23. `DreamOutcome` is the domain enum and the `nachos.dream.outcome` tag value (Q3). |
| D3 | `DerivationChanges` comment: a lease without items names a dream | Dreams need a payload, `AvailableAt`, a pending dedupe and progress that survive restarts | Dreams are enqueued `WorkItems` with a JSON payload. The comment is corrected in Task 2. |
| D4 | Honcho exposes `dreams/list` and `dreams/{run_id}` with run records | Both are in `NotImplementedEndpoints`; spec §9.3 lists only `schedule_dream` for M5 | Stay `501` and documented as such. A run history needs its own store and schema (Q2). `W/jobs` is unchanged: it lists deletion jobs only, and dream items never appear in it (`JobsEndpointListsNoDreamItems`). Only `schedule_dream` leaves the `501` list. |
| D5 | Docs: manual dreams are deduplicated against pending **or in-progress**; automatic dreams cancel on new activity; "No concurrent dreams" | Nothing | Triggers by type: `omni` is `Manual` or `Idle`; `card_refresh` is `Manual` or `Deletion` (`DreamRequest` rejects other pairs, and `Rebuild` on `omni`). The payload carries a `started_at` marker, set by `BeginAsync` under a row lock. SQL does not record which item a lease claimed, so this marker is the durable "started" fact. Dedupe (all inside the serialized admission of D26): **Idle** is a no-op while **any** open (pending, leased or started) item of the unit exists. **Manual** (either type): an *unstarted* item (pending or leased, `started_at` unset) is **promoted** in place (`trigger = manual`, `AvailableAt = min(existing, now)`, `rebuild |= requested` for `card_refresh`, session scope per D29); a *started* item of **either type** makes the request a **no-op** (S7a: the docs say a request is a no-op when a dream is "already pending or in progress", and joining a started run would need a second lease on one unit). **Deletion** (`card_refresh`): a no-op while an unstarted item exists (so a manual rebuild is preserved untouched); behind a *started* `card_refresh` only, one delayed pending `Deletion` item is inserted and kept: the started run's snapshot predates the deletion, so it cannot satisfy it. That is the **only** successor; it is a plain item with the same unit key and `TokenCount = 1`, so the existing single-item claim (below) isolates it and no dedicated lease machinery exists. Because `BeginAsync` and promotion serialize on the item row and `BeginAsync` returns the authoritative post-promotion request, either order is consistent. Units are per type (`dream:omni:…` and `dream:card_refresh:…` are different keys), so an omni dream and a card refresh of one pair may overlap; card writes are compare-and-set (`ExpectedCardUpdatedAt`) and conclusion inserts are idempotent, which is why the overlap is safe. **Single-item claim:** `WorkBatchPolicy.Immediate` is `new(0, TimeSpan.Zero, 0)`, documented "always at least one", and every dream item has `TokenCount = 1`, so a lease holds exactly one dream item; `DreamStoreContractTests.DreamLeaseClaimsExactlyOneItem` pins this through the existing `IWorkQueue.AcquireAsync`. |
| D6 | §8 lists a `Dream` deployment section; §11.10 gives the defaults | `NachosOptions` has only the per-resource `dream` configuration | New `DreamOptions` bound from top-level `Dream` (like `Deletion`): `MinNewExplicit` (50), `IdleMinutes` (60), `MinIntervalHours` (8), `ScanIntervalSeconds` (60), `CandidateBatchSize` (200), `MaxToolRounds` (12), `MaxInputTokens` (32000), `MaxDeletionsPerSpecialist` (25). The deletion refresh delay is the fixed constant `DreamDefaults.DeletionRefreshDelay` (5 minutes), not an option (Q8), because direct conclusion deletion has no options access. Validated at start-up (Q4). |
| D7 | §10.5: scheduler "also triggered by deriver completions"; §11.10: new activity cancels a pending idle dream | No scheduler | `DreamScheduler` runs on a timer and is nudged (`IDreamTrigger.Poke()`) by the deriver handler after each commit. The scheduler enqueues an idle `omni` only when all gates hold. Cancellation is **inside `IDreamStore.BeginAsync`**, a fenced admission before the first model call or mutation: for a not-yet-started `Idle` item it **rechecks every gate** (count at least `MinNewExplicit`, `LastActivityAt` at least `IdleMinutes` before now, `LastDreamAt` at least `MinIntervalHours` before now, no derivation pending), reading the thresholds from a `DreamGateThresholds` value the handler passes in (D33), and when any gate fails or `LastActivityAt` is later than the item's `enqueued_at`, it completes the item `Succeeded` with `cancelled_new_activity`, writes nothing and consumes no counts. A started item (retry or resume) is never cancelled. The scheduler re-evaluates on later scans. |
| D8 | §11.7: specialists `DeductionSpecialist`, `InductionSpecialist`, `CardRefreshSpecialist` | None | Agent names `dream-deduction`, `dream-induction`, `dream-card-refresh` (the `nachos.agent` tag), prompt ids `dream-deduction.v1` and so on (Q5). Tools: discovery `get_recent_conclusions`, `search_conclusions`, `search_messages`; Deduction mutations `create_deductive_conclusions`, `delete_conclusions`, `update_peer_card`; Induction mutations `create_inductive_conclusions`, `update_peer_card`; `card_refresh` has `search_conclusions`, `search_messages`, `update_peer_card`. Contradictions are recorded through `create_deductive_conclusions` with `kind = "contradiction"` (level 3). `confidence` `high`/`medium`/`low` maps to stored `0.9`/`0.6`/`0.3`. |
| D9 | §4.2: the chain walks premises only until M5 | `get_reasoning_chain` returns premises (BFS); prefetch of higher levels is empty in practice | `IConclusionStore.ListDerivedFromAsync` (reverse `ConclusionSources` query; the existing `IX_ConclusionSources_Source` serves it). `get_reasoning_chain` gains `direction` (`premises` default, `derived`, `both`). Prefetch includes derived conclusions of the retrieved explicit ones. Required in M5. |
| D10 | §9.4 item 14: corroboration citation union is a known gap, to be fixed with the M5 deriver work | Corroboration only bumps `TimesDerived`; `DeduplicationResult.Corroborations` is ids only | `DerivationChanges.CorroborationSources` (optional, additive): the stores merge an ordered, de-duplicated union into `InternalMetadata.source_message_ids` in the same fenced commit. `NewConclusion.SourceIds` and `PeerCardRecord.UpdatedAt` already exist on the pinned base (confirmed; no extension needed). |
| D11 | §13: unsupported conclusions are tombstoned and a `card_refresh` is enqueued | M3 tombstones one level of dependents (`SqlDeletionStore.TombstoneDependents`, "tombstoning does not cascade") and enqueues nothing | The shared `ConclusionSupportCascade` (Task 1) repeats to a fixpoint. Session purge steps and direct `IConclusionStore.TombstoneAsync` use it (Task 2) and enqueue one delayed (`DreamDefaults.DeletionRefreshDelay`), pending-deduplicated `card_refresh` per affected `(observer, observed)` pair, inside the same transaction, through the shared `DreamEnqueue` (D26). Scope session removal stays M6. |
| D12 | §18 counts due work; §19 lists `nachos.dream.outcome` | Dream items are ordinary `WorkItems` | Pending dream items already count as due work (pinned by a test, not new code). Telemetry is deliberately **minimal**: one activity source and meter named `Nachos.Dream` that carry exactly one span `nachos.dream` (one per handled dream; tags `type` and `trigger`) and one counter `nachos.dream.outcome` (tags `type`, `outcome`, where `outcome` is a `DreamOutcome`: `succeeded`, `partially_succeeded`, `cancelled`, `deleted`, `failed`, `unknown`; D30). No `scheduled` counter and no tool-call histogram (the per-call `nachos.agent` and `nachos.prompt` tags already cover model calls). Emission: `DreamHandler` emits the first four (and `unknown` is never emitted by the handler, only returned by `DreamOutcomes.Classify` for reads); a dead-lettered dream is emitted as `failed` by `DreamHandler.OnDeadLettered`, called by `QueueConsumerService` through a new default interface method on `IWorkHandler` (D31). Registered in `Nachos.ServiceDefaults`; the Architecture test that pins the shared source names gains the dream name. |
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
| D23 | §10.4 outcomes | Only `Succeeded` and `resource_deleted` are encoded | The persisted item always ends `Status = Succeeded` and `Error` is canonical: `null` = Succeeded (a successful completion writes `Error = NULL` **explicitly**, so a retried item's earlier queue failure text is cleared; `SuccessfulCompletionClearsPriorError`); `partially_succeeded:<reasons>` with reasons a sorted, distinct comma list over the typed `DreamPartialReason` `{card_conflict, deduction_failed, induction_failed, tool_round_cap, invalid_reference}` = PartiallySucceeded; `cancelled_new_activity` and `cancelled_disabled` = Cancelled; `resource_deleted` and the existing `superseded_by_workspace_deletion` = Deleted. `DreamOutcomes.Classify(status, error)` (Abstractions) is the only reader (D30). Provider-side test inspection uses `DreamStoreContractTests.ReadDreamItemsAsync` (a test-side read per provider; see Task 1). Production visibility is telemetry and logs only (`nachos.dream.outcome`, Warning logs for partial and cancelled completions); `W/jobs` is unchanged. |
| D24 | Honcho docs list `204` and `422` for `schedule_dream` | Wire manifest agrees; Nachos peers and sessions are looked up by name | Documented choices, each with a default (Q10, Q11): `204` on success and on a deduplicated or promoted no-op; `404` for an unknown peer or session (as every other workspace route); `409` for a workspace or session being deleted (the §13.1 admission `ConflictException`, D37); `422` for a missing or invalid field, for `rebuild = true` with `omni` (docs say `rebuild` is a `card_refresh` option), and for a resolved `dream.enabled = false` or `reasoning.enabled = false`. The OpenAPI document lists `204`, `404`, `409` and `422` (plus the shared auth statuses) and the route is at the **workspace** access level. The public page lists only `204` and `422`; `404` and `409` are Nachos-wide conventions, recorded as divergences. |
| D25 | §11.10 scan | Nothing | Candidates are paged by collection id (`ListCandidatesAsync(minNewExplicit, after, limit)` returning `DreamCandidatePage`), so no due pair is starved when more than `CandidateBatchSize` collections qualify. |
| D26 | §13.1: every write is admitted by the parent barrier | Existing producers run under `WriteAdmission`; queue claim/fail already lock rows | `ScheduleAsync` and deletion enqueue use the same transaction-aware `DreamEnqueue` (SQL; InMemory uses `InMemoryState.Gate`). Admit workspace (S), then a named session (S), then take transaction-owned exclusive `sp_getapplock` per unit (`nachos:dream:` plus lowercase SHA-256 of the unit key, bounded timeout, sorted ordinal keys on multi-pair writes). Only producers take it. Select candidate ids without locking the status index; lock clustered rows by `Id` in ascending order, re-read eligibility and apply the dedupe rule. Worker transitions never wait on the application lock. Roll back on SQL 1205 or application-lock timeout (`-1`) or deadlock victim (`-3`); wrap the latter two in an internal `DreamEnqueueContentionException` that `SqlMemoryStore.IsTransientFailure` recognizes. Schedule retries at most three times in fresh transactions; an already-admitted deletion step lets the error reach the worker's existing transient release path. Propagate cancellation (`-2` if the token is cancelled) and surface other result codes as failures, not retries. Deletion refresh has `SessionId = null`; workspace purge removes pending refresh items. |
| D27 | §13: a conclusion without a live source is unsupported and tombstoned | A dream's staged conclusions were validated against sources **earlier**; a purge or tombstone may have removed a source before the commit | `CommitAsync` re-resolves at commit time, in this order, inside the one fenced transaction: (1) tombstone the listed ids that belong to **this collection** (an id from another collection is ignored with reason `invalid_reference`); (2) run the support cascade; (3) lock (`UPDLOCK`) and re-resolve every source of each created conclusion: it must exist in the **same collection**, be live and not purged, and meet the level minimum (deductive and contradiction at least 1 live source, inductive at least 2 distinct live sources); (4) insert the survivors; a dropped row adds `invalid_reference` and the other rows still commit; (5) run the cascade again so new rows are covered. Because the sources are locked until commit, a concurrent purge either finishes first (the row is dropped) or waits (the row is inserted and the purge's own cascade then sees it). A dream commit never enqueues a `card_refresh`. |
| D28 | §13.1 | The purge step (`SqlDeletionStore`) already holds the workspace S admission when it tombstones | `DreamEnqueue` has two entry points. `ScheduleAsync` admits the workspace and throws `ConflictException` when it is deleting. The purge and direct-tombstone path is **already admitted**: it reads the workspace lifecycle under the held S lock and silently skips the enqueue when the workspace is `Deleting` (a purge must never fail because its own workspace is being deleted). Pinned by `DeletionContractTests.PurgeDoesNotThrowConflictWhenWorkspaceDeleting`. |
| D29 | Honcho: `session_id` "Session ID to scope the dream to if specified" | The wire field exists; Nachos has no definition of a scoped dream | The manual request's `SessionName` scopes exactly two tools, `search_messages` and `get_recent_conclusions`, to that session; `search_conclusions` and every other read stay unscoped, and the whole `VisibilityPolicy` always applies. A `DreamRequest` allows a session only with the `Manual` trigger. Promotion of a pending item: an unscoped manual request clears the item's scope; a scoped request onto an unscoped item is a full no-op (no trigger, rebuild, or availability change); a different session onto a scoped item clears the scope; the same session leaves it. A session purge removes the pending scoped dream (`SessionId` is the item's session column). |
| D30 | §10.4: outcomes Succeeded, PartiallySucceeded, Cancelled, Deleted | A dead-lettered item and unrecognised text have no outcome | `DreamOutcome` is `{Succeeded, PartiallySucceeded, Cancelled, Deleted, Failed, Unknown}`. `Failed` (a dead-lettered item) and `Unknown` (a succeeded item whose text is not canonical) are classification and telemetry values only; the persisted encoding (D23) is unchanged. `DreamOutcomes.Classify(status, error)` maps a dead-lettered status to `Failed`, a succeeded item with null error to `Succeeded`, a canonical error to its outcome and any other text to `Unknown`. A `Cancelled` reason also covers a gate that stopped holding between enqueue and start (`cancelled_new_activity`). |
| D31 | §10.4 dead-letter; §19 | `QueueConsumerService.FailAsync` dead-letters and logs at Error; the handler never learns | `IWorkHandler` gains a default interface method `OnDeadLettered(WorkLease lease)` with an empty default. `QueueConsumerService.FailAsync` resolves the handler for the lease's task type in a scope and calls it only after the store successfully persists the terminal transition. `DreamHandler` overrides it to report `failed` (D12); cooldown reads the persisted row, so telemetry failure cannot bypass it (D34). Other handlers are unchanged. Tests: `DeadLetterHookTests.DeadLetteredItemCallsTheHandlerHookAndCountsFailed`, `HookIsNotCalledForTransientRelease` (Core.Tests, Task 5). |
| D32 | Ownership model: disjoint file lists | Some seams sit in another author's directory | The exceptions are explicit: E1 to E6 in "Ownership and sequencing" (the `IMemoryStore.Dreams` forwarders, the `PausingConclusionStore` forwarder, the `DeletionServiceTests` pending count, the InMemory `InternalsVisibleTo`, the `NachosApiFactory` clause, the same-author shared files). Anything else is a plan bug. |
| D33 | §11.10: all three gates | A queued idle item can start long after it was enqueued | `BeginAsync` takes `DreamGateThresholds(MinNewExplicit, Idle, MinInterval)` and rechecks **all** gates for an unstarted `Idle` item (D7). After a successful begin the handler re-resolves `dream.enabled` and `reasoning.enabled` for **every** trigger (manual, idle and deletion); when either is false it completes the item Cancelled with `cancelled_disabled`, calls no model and consumes no counts. |
| D34 | §11.10: an automatic dream is retried until dead-lettered | A dead-lettered idle dream leaves the count and `LastDreamAt` unchanged, so the next scan would enqueue it again at once | Candidate scans and fenced `BeginAsync` look up the latest non-null `WorkItems.CompletedAt` for a dead-lettered `omni` on that unit key, using the existing status/unit-key index (InMemory reads the equivalent state). The automatic interval gate uses the later of this time and `LastDreamAt`, including at Begin for stale candidates. No separate write or post-failure race, and no count consumed. `PruneSucceededAsync` removes only status 2; manual requests bypass the gate. |
| D35 | §18 queue status; §10.4 | Both providers count an open item as `Pending` (or `InProgress` while its lease is live) regardless of `AvailableAt`; observer, sender and session filters read payload, message and session columns | A delayed dream item **counts as Pending** in the unfiltered totals on both providers (`QueueStatusCountsDelayedDreamItemAsPendingOnBothProviders`). Dream items have no `observers` and no message, so they appear only in the unfiltered view and in the session-filtered view for a scoped item; the observer and sender filters never match them; deletion-refresh items have `SessionId = null` and appear only in the totals. Because the offline eval drain waits on `Pending = 0 and InProgress = 0`, a five-minute delayed refresh would hang it: Task 12 makes the drain wait on due work plus `InProgress` instead (`DrainIgnoresNotYetDueDreamItems`, `DrainWaitsForADueManualDream`). |
| D36 | §10.5 scheduler | `ReconcilerService` has its own backoff | `DreamScheduler`'s loop catches any exception thrown by a whole tick (not only a per-candidate one), logs it at Error, and waits an exponentially growing delay capped at `ScanIntervalSeconds` before the next tick; a successful tick resets the delay (`TickFailureIsLoggedAndBackedOff`, `BackoffResetsAfterSuccess`). |
| D37 | §13.1 admission | `ConclusionService.DeleteAsync` has no workspace admission | `POST W/schedule_dream` returns `409` for a deleting workspace or session; `DELETE .../conclusions/{id}` returns `409` when its workspace is deleting (Task 2 puts the admission in `TombstoneAsync`; Task 11 pins the HTTP behaviour and depends on Task 2). The OpenAPI document lists `409` on `schedule_dream`. |
| D38 | §13 | An iteration cap would make a long chain unprocessable | **No iteration cap.** Each cascade round tombstones only live rows whose sources are all non-live, so every round strictly reduces the set of live rows and the loop terminates without a counter; a visited set (the tombstoned ids) is the fixpoint guard against cycles. A mutually supporting cycle with **no** tombstoned root stays live; that limitation is stated, not hidden (`CascadeTerminatesOnSourceCycles`, `CascadeHandlesDeepChains`). |
| D39 | §4.2 and §10.5 | The spec names a `DreamOrchestrator`; `DeriverService` has no trigger seam | The orchestrator is realised by four classes: `DreamHandler` (leasing, begin, dispatch, telemetry), `OmniDream` and `CardRefreshDream` (the runs), `DreamScheduler` (the gates). `DeriverService` receives an `IDreamTrigger`; `AddDeriver` registers a no-op default (`TryAddSingleton`), and `AddDreamer` replaces it with the scheduler, so a host that only runs the deriver (as `DeriverFixture` does) keeps working. |

---

## Interfaces and seams (contract for all tasks)

Task 1 creates these; the shapes below are binding, details of parameter order follow the style of `IConclusionStore`.

```csharp
// src/Nachos.Abstractions/Domain
public enum DreamType { Omni = 0, CardRefresh = 1 }                // wire: "omni", "card_refresh"
public enum DreamTrigger { Manual, Idle, Deletion }               // priority Manual > Deletion > Idle
public enum DreamPhase { Deduction, Induction }                   // persisted as "deduction", "induction"
public enum DreamOutcome { Succeeded, PartiallySucceeded, Cancelled, Deleted, Failed, Unknown } // D30
public enum DreamPartialReason { CardConflict, DeductionFailed, InductionFailed, ToolRoundCap, InvalidReference }

// Construction owns the invariants: Omni allows Manual or Idle; CardRefresh allows Manual or Deletion;
// Rebuild is only valid for CardRefresh; a session is only valid with the Manual trigger (D29).
public sealed record DreamRequest(
    string WorkspaceName, DreamType Type, string ObserverName, string ObservedName,
    bool Rebuild, string? SessionName, DreamTrigger Trigger);

public sealed record DreamCandidate(
    string WorkspaceName, string ObserverName, string ObservedName,
    int NewExplicitCount, DateTimeOffset? LastActivityAt, DateTimeOffset? LastDreamAt, DateTimeOffset? LastFailedOmniAt,
    bool HasPendingDerivation);

public sealed record DreamCandidatePage(IReadOnlyList<DreamCandidate> Items, long? NextAfter);

public enum DreamScheduleResult { Scheduled, Promoted, NoOp }

// The three automatic gates, passed by the handler so the store can recheck them in BeginAsync (D33).
public sealed record DreamGateThresholds(int MinNewExplicit, TimeSpan Idle, TimeSpan MinInterval);

// Authoritative state read at the start of a run, after any promotion.
public sealed record DreamSnapshot(
    int NewExplicitCount,                         // persisted on first start, returned unchanged on retry
    DateTimeOffset? LastDreamAt,
    PeerCardRecord? Card,                         // the live card as of Begin (null = none); carries UpdatedAt
    IReadOnlyList<DreamPhase> PhasesDone,
    IReadOnlyList<DreamPartialReason> PartialReasons);   // durable across lease loss (D23)
// Exactly one of Snapshot and Ended is set: Ended means the store completed the item itself.
public sealed record DreamBegin(DreamRequest Request, DreamSnapshot? Snapshot, DreamOutcome? Ended);

// One fenced commit; Phase is persisted in the same transaction. The commit persists the sorted, distinct union of
// the snapshot's reasons, PartialReasons, and CardConflict when this commit's card write conflicted.
public sealed record DreamCommit(
    IReadOnlyList<NewConclusion> Created,                 // levels 1, 2, 3 with source public ids (NewConclusion.SourceIds)
    IReadOnlyList<string> TombstonedConclusionIds,        // support cascade applied by the store (D27)
    IReadOnlyList<string>? CardEntries,                   // null = leave the card alone
    DateTimeOffset? ExpectedCardUpdatedAt,                // stale card write is dropped and reported
    DreamPhase? Phase,
    IReadOnlyList<DreamPartialReason> PartialReasons,
    bool Complete);                                       // false = intermediate commit, item stays leased

// Card is the post-commit live card, so the next phase starts from what the previous one wrote.
public sealed record DreamCommitResult(
    bool CardConflict, int Created, int Tombstoned, int Dropped, bool Discarded, PeerCardRecord? Card);

public static class DreamOutcomes
{
    public static DreamOutcome Classify(WorkItemStatus status, string? error);   // D30; status type confirmed in Task 1 Step 1
    public static string? PartialError(IReadOnlyList<DreamPartialReason> reasons); // sorted, distinct, canonical; null when empty
}

public static class DreamDefaults { public static readonly TimeSpan DeletionRefreshDelay = TimeSpan.FromMinutes(5); }

// src/Nachos.Abstractions/Stores
public interface IDreamStore
{
    Task<DreamScheduleResult> ScheduleAsync(DreamRequest request, DateTimeOffset availableAt, CancellationToken ct);
    Task<DreamCandidatePage> ListCandidatesAsync(int minNewExplicit, long after, int limit, CancellationToken ct);
    Task<DreamBegin> BeginAsync(WorkLease lease, DreamGateThresholds thresholds, CancellationToken ct);
    Task<DreamCommitResult> CommitAsync(WorkLease lease, DreamRequest request, DreamCommit commit, CancellationToken ct);
    // Completes the item itself, fenced, for a run that must stop without a model call (D33 "cancelled_disabled").
    Task CancelAsync(WorkLease lease, DreamCancelReason reason, CancellationToken ct);
}
public enum DreamCancelReason { Disabled }                    // canonical text "cancelled_disabled"

// IMemoryStore gains:           IDreamStore Dreams { get; }
// IConclusionStore gains (Task 2):
Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
    string workspaceName, string observerName, string observedName,
    IReadOnlyList<string> sourcePublicIds, int limit, CancellationToken ct);
// DerivationChanges gains (Task 2, optional, default null):
IReadOnlyDictionary<string, IReadOnlyList<string>>? CorroborationSources
```

Payload of a dream item (JSON object, `WorkUnitKeys.Dream(type, ws, observer, observed)`): `dream_type`, `observer`, `observed`, `rebuild`, `session_id` (the optional manual scope, D29), `trigger`, `enqueued_at`, and, once begun, `started_at`, `snapshot_new_explicit`, `phase_done` (typed `DreamPhase` names), `partial_reasons` (typed canonical reasons, D23). `IDreamTrigger` is `void Poke()`; `NoOpDreamTrigger` is the default.

Core seams (Author B):

- `DreamGate`: pure, `Evaluate(DreamCandidate, DreamOptions, DateTimeOffset now) → DreamGateResult` (`Due`, or `NotDue(reason)` with reason one of `CountBelowThreshold`, `NotIdle`, `WithinInterval`, `PendingDerivation`). `DreamOptions.ToThresholds()` yields the `DreamGateThresholds` that `DreamHandler` passes to `BeginAsync`.
- `DreamScheduler : BackgroundService`, `IDreamTrigger` (`Poke()`).
- `DreamHandler : IWorkHandler` (task type `Dream`, `WorkBatchPolicy.Immediate`; overrides the default `OnDeadLettered`, D31): calls `BeginAsync`, re-resolves enabled (D33), then dispatches to a **keyed** `IDreamRun`. `IDreamRun` (`Task RunAsync(DreamRunContext, CancellationToken)`) and `DreamRunContext(WorkLease Lease, DreamRequest Request, DreamSnapshot Snapshot)` are defined in Task 5 and registered keyed by `DreamType`: `OmniDream` by Task 5, `CardRefreshDream` by Task 6. Each run performs its own commits, the last carrying the completion.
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
| Work queue lease and fencing | Reuse unchanged, plus one default hook | `IWorkHandler`, `LeaseLostException`, `WorkBatchPolicy.Immediate`. `IWorkQueue` keeps `CompleteAsync`, `ReleaseAsync`, `FailAsync`; `BeginAsync` and `CommitAsync` require one leased item and complete only that item's id inside their fenced transaction. The only addition is the default `IWorkHandler.OnDeadLettered` (D31). |
| Telemetry (`nachos.agent`, `nachos.prompt`) | Reuse `AgentCallTags`; add only `Nachos.Dream` (D12) | Every dream model call carries the existing tags; the new source holds one span and one counter. |
| Evals usage recording | Reuse `UsageRecorder` | Dream agent calls are tagged with `nachos.prompt` so cost by prompt id and model (M4 D21) includes dreams. |

---

## Task 1: Dream contracts, store, enqueue and support cascade (Author A)

**Files:**
- Create (Abstractions): `src/Nachos.Abstractions/Domain/DreamType.cs`, `DreamTrigger.cs`, `DreamPhase.cs`, `DreamPartialReason.cs`, `DreamOutcome.cs`, `DreamRequest.cs`, `DreamCandidate.cs`, `DreamCandidatePage.cs`, `DreamScheduleResult.cs`, `DreamGateThresholds.cs`, `DreamSnapshot.cs`, `DreamBegin.cs`, `DreamCommit.cs`, `DreamCommitResult.cs`, `DreamOutcomes.cs`, `DreamDefaults.cs`, `DreamCancelReason.cs`; `src/Nachos.Abstractions/Stores/IDreamStore.cs`
- Modify (Abstractions): `src/Nachos.Abstractions/Stores/IMemoryStore.cs` (add `Dreams`), `src/Nachos.Abstractions/Work/WorkUnitKeys.cs` (add `Dream(type, ws, observer, observed)`)
- Create (InMemory): `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`, `Stores/ConclusionSupportCascade.cs`
- Modify (InMemory): `InMemoryMemoryStore.cs` (register `Dreams`), `InMemoryMemoryStore.Seeding.cs` (internal `ReadDreamItems()` for tests, E4), `Storage/WorkQueueState.cs` (dream-item enqueue, promote and mark-started helpers), `Nachos.DataLayer.InMemory.csproj` (add `InternalsVisibleTo Nachos.Core.Tests`, E4)
- Create (SQL): `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`, `Stores/ConclusionSupportCascade.cs`, `Storage/DreamEnqueue.cs`, `Storage/DeadlockRetry.cs`
- Modify (SQL): `SqlMemoryStore.cs` (register `Dreams`, recognize the internal `DreamEnqueueContentionException` declared in `DreamEnqueue.cs` as transient), `src/DataLayer/Nachos.DataLayer.SqlServer.Database/Tables/Collections.sql` (additive index, corrected comment)
- Create (tests): `test/Nachos.Testing/DreamStoreContractTests.cs` (abstract), `test/Nachos.Testing/DreamItemSnapshot.cs`, `test/Nachos.Testing/ConclusionCascadeContractTests.cs` (abstract); `test/Nachos.DataLayer.InMemory.Tests/InMemoryDreamStoreContractTests.cs`, `InMemoryConclusionCascadeContractTests.cs`; `test/Nachos.DataLayer.SqlServer.Tests/SqlDreamStoreContractTests.cs`, `SqlConclusionCascadeContractTests.cs`, `SqlDreamConcurrencyTests.cs`, `DreamSchemaDeployTests.cs`, `DeadlockRetryTests.cs`; `test/Nachos.Abstractions.Tests/DreamUnitKeyTests.cs`, `DreamOutcomesTests.cs`, `DreamRequestTests.cs`
- Modify (tests): `test/Nachos.DataLayer.SqlServer.Tests/SqlTestDatabase.cs` (a raw read of dream items for `ReadDreamItemsAsync`)
- Modify (the stated cross-ownership exceptions E1, one forwarding line each, found by the Step 1 search below): `test/Nachos.Core.Tests/Worker/ObservedStore.cs`, `test/Nachos.Api.Tests/Auth/AdmissionReplayTests.cs`, `test/Nachos.Api.Tests/IdempotencyTests.cs`, `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs`, `test/evals/Nachos.Evals/FailedEmbeddingsStore.cs`

**Depends on:** the pinned base. **Docker:** yes (SQL contract, concurrency and deploy-report tests).

**Lease cardinality.** The shared enqueue helper writes `TokenCount = 1` for every trigger on both providers. With `WorkBatchPolicy.Immediate` (token target `0`), the first claimable item exceeds the target and no successor joins its lease. `BeginAsync`, `CommitAsync` and `CancelAsync` reject a lease unless it contains exactly one dream item. A terminal transition is fenced and targets that single item id. Normal queue failure/release therefore affects only that item.

**Contracts.** Interfaces as in "Interfaces and seams". Behaviour:

- **Facts confirmed on the pinned base** (no deferral): `NewConclusion` carries `SourceIds` (public ids of premises); `PeerCardRecord` carries `UpdatedAt` and `UpdatedBy`; `Collections` has `NewExplicitCount`, nullable `LastActivityAt` and `LastDreamAt`; `TaskType` code 3 is reserved for dream; `Status` 0 pending, 1 failed (retryable), 2 succeeded, 3 dead-lettered, so an item is open when `Status IN (0, 1)`. `SqlConclusionStore` and `InMemoryConclusionStore` write `NewExplicitCount` and `LastActivityAt` only on a deriver commit.
- **`ScheduleAsync`** is one transaction (D26): admit the workspace (S), admit the named session (S) when `SessionName` is not null (`ConflictException` for a deleting resource, `NotFoundException` for a missing one), then take the transaction-scoped application lock for the unit key, then apply the dedupe table of D5 and D29 (insert, promote or no-op) and return `Scheduled`, `Promoted` or `NoOp`. It is wrapped in `DeadlockRetry` (at most 3 attempts, a fresh transaction each, only for 1205 and application-lock timeout). Insert writes `TaskType = Dream`, `WorkUnitKey`, the payload above with `enqueued_at = now`, `AvailableAt`, `SessionId` (null unless a session is named). Promotion updates the payload, `AvailableAt` and `SessionId` together under the unstarted item's row lock; clearing scope clears both the payload field and the relational session key. A valid manual pair without a collection remains schedulable: Begin atomically ensures its collection using the existing unique pair key and starts with zero explicit count; this does not change automatic eligibility (D1).
- **`DreamEnqueue` entry points (D28).** The admitted entry (`ScheduleAsync`) admits the workspace itself. The already-admitted entry (used by Task 2's purge and direct tombstone) never admits, reads the workspace lifecycle under the S lock the caller holds, and returns without enqueueing when it is `Deleting`.
- **`ListCandidatesAsync`** returns collections with `NewExplicitCount >= minNewExplicit` and `Id > after`, ordered by `Id`, at most `limit`, with `NextAfter` null when the page is the last. Each candidate carries `HasPendingDerivation` (D21: SQL `EXISTS` over `dbo.WorkItems` joined to `dbo.Messages` and `dbo.Peers`, with `OPENJSON(Payload, '$.observers')`; InMemory equivalent). No gate maths here.
- **`BeginAsync(lease, thresholds)`** is one fenced transaction that never waits on the producer application lock: lease proven, `AdmitWorkerAsync` (a deleting resource completes the item `Succeeded` with `resource_deleted` and returns `Ended = Deleted`), then the item row is locked and its payload read. If not yet started: for `Trigger = Idle` it rechecks **every** gate against `thresholds` (D7, D33, D34) and the "activity after enqueue" rule; a failing gate completes the item `Succeeded` with `cancelled_new_activity` and `Ended = Cancelled`; otherwise set `started_at` and `snapshot_new_explicit`. If already started, reuse the persisted snapshot count, `PhasesDone`, and `PartialReasons` without rechecking the idle gates. Read the live `Card` for every Begin, including retry; never restore an old card from the payload. `Request` is built from the (possibly promoted) payload. A null `LastActivityAt` with a positive count counts as idle.
- **`CommitAsync`** is one fenced transaction that never waits on the producer application lock: lease proven; a `Deleting` workspace, session or child discards everything, completes the item `Succeeded` with `resource_deleted` and returns `Discarded`; otherwise, in this order (D27): tombstone the listed ids of this collection, run `ConclusionSupportCascade`, lock and re-resolve the sources of each created conclusion (same collection, live, level minima), insert the survivors (idempotent: identical content, level and source set already live is skipped), run the cascade again; replace the card **only** when `ExpectedCardUpdatedAt` equals the stored `UpdatedAt` (else `CardConflict = true`, card untouched; success writes `UpdatedBy = dream`) and return the post-commit `Card`; append `Phase` to `phase_done`; persist the sorted, distinct union of the snapshot's `partial_reasons`, the commit's `PartialReasons`, `InvalidReference` when a row or id was dropped, and `CardConflict` when this commit conflicted (so a deduction-phase conflict survives lease loss, C3). With `Complete` set it completes the item `Succeeded` with `DreamOutcomes.PartialError(union)` (an empty union writes `Error = NULL` explicitly, I3); for `Omni` it also subtracts the persisted snapshot from `NewExplicitCount` (clamped at zero) and sets `LastDreamAt = now`. It never raises `NewExplicitCount` and never touches `LastActivityAt` (D20).
- **`CancelAsync(lease, Disabled)`** is one fenced transaction: completes the single leased item `Succeeded` with `cancelled_disabled`, consumes no counts, leaves `LastDreamAt` unchanged. Candidate and Begin reads project the latest terminal failure via D34; neither the handler nor a failure hook writes counters.
- **`ConclusionSupportCascade`** (both providers, one per provider, internal): given tombstoned ids, repeatedly tombstones every live conclusion that has sources, none of them live, until a round changes nothing. **There is no iteration cap** (D38): each round strictly shrinks the live set, so the loop terminates; the cascade keeps no counter, only the set of ids already tombstoned. Tasks 1 and 2 use it; Task 2 does not re-implement it.
- **`DreamEnqueue`** (SQL: requires an open transaction, throws `InvalidOperationException` otherwise; InMemory twin on `WorkQueueState` under `InMemoryState.Gate`) is the one place that applies the dedupe table and inserts; `SqlDreamStore.ScheduleAsync` uses it and Task 2's deletion enqueue calls it.
- **`DeadlockRetry`** (SQL) runs a delegate in a fresh transaction up to a fixed 3 attempts when it throws a deadlock (1205) or the application-lock timeout, rethrowing the last failure; any other exception passes through. Producers acquire application locks for several unit keys in sorted ordinal order.
- **Test inspection (D23).** `DreamStoreContractTests` declares `protected abstract Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store)`. `DreamItemSnapshot(WorkUnitKey, Trigger, Rebuild, Started, State (Open, Succeeded, DeadLettered), Error, AvailableAt, SessionName, PhasesDone, PartialReasons)` lives in `Nachos.Testing`. The InMemory subclass reads through the internal accessor added to `InMemoryMemoryStore.Seeding.cs`; the SQL subclass uses the raw read added to `SqlTestDatabase.cs`.

- [ ] **Step 1:** Search the repository for **every** implementer and decorator of each interface this task changes (`: IMemoryStore`, `IPeerCardStore PeerCards =>`, `: IConclusionStore`, `: IDeletionStore`, `: IWorkQueue`, `: IWorkHandler`, including test-local nested classes) and list them in the PR; each needs a forwarder or a conscious no-op. Read the existing work-item status type and confirm its member names before writing `DreamOutcomes.Classify`. Write the tests (items marked *(guard)* pass before the implementation and each has a recorded mutation in the PR; every other test must fail first for the intended reason, not for a missing type alone).
  - `DreamUnitKeyTests.KeyFollowsSpecFormat`, `LongComponentsAreHashedAndKeyStaysUnder450Chars`.
  - `DreamRequestTests.OmniRejectsDeletionTrigger`, `CardRefreshRejectsIdleTrigger`, `RebuildOnOmniIsRejected`, `SessionRequiresManualTrigger`.
  - `DreamOutcomesTests.ClassifiesEveryCanonicalError`, `PartialErrorIsSortedAndStable`, `PartialErrorIsDistinct`, `UnrecognizedSucceededTextIsUnknown`, `DeadLetteredIsFailed`, `NullErrorOnSucceededIsSucceeded`.
  - `DeadlockRetryTests.RetriesAtMostThreeAttempts`, `RethrowsTheLastDeadlock`, `OtherExceptionsPassThrough`, `RetriesApplicationLockTimeout` (constructed `SqlException` 1205, in the style of `SqlWorkQueueTests`).
  - `DreamStoreContractTests` (both providers), grouped:
    - schedule and admission: `ScheduleInsertsOneDueItem`, `ScheduleForMissingWorkspaceThrowsNotFound`, `ScheduleForDeletingWorkspaceConflicts`, `ScheduleForDeletingSessionConflicts`, `ScheduleUnderSessionScopeSetsSessionId`, `ScheduleWithoutSessionLeavesSessionNull`, `ConcurrentIdenticalSchedulesInsertOneItem`;
    - dedupe and promotion (S2, S7a, D29): `IdleIsNoOpWhenAnyOpenItemExists`, `ManualPromotesPendingIdleItem`, `ManualOntoLeasedUnstartedItemPromotes`, `ManualOntoStartedItemIsNoOpForBothTypes`, `PromotedItemSurvivesIdleBegin`, `PromotionKeepsEarlierAvailableAt`, `DeletionIsNoOpWhenUnstartedItemExists`, `DeletionBehindStartedItemInsertsDelayedPending`, `DeletionSuccessorIsNeverIdleCancelled`, `SessionScopePromotionRules` (unscoped clears scope; scoped onto unscoped changes none of scope, trigger, rebuild or availability; a different session clears; the same session keeps), `DreamLeaseClaimsExactlyOneItem` (new enqueue-path test using the existing `TryAcquireAsync`);
    - candidates (S1): `ListCandidatesFiltersByCountAndPagesById`, `PendingDerivationIsScopedToObservedSenderAndObserverSnapshot` (sender B observers [A] blocks (A,B) only; leased, retrying and pending block; dead-lettered and succeeded do not), `UnderivedActivityDoesNotAdvanceLastActivityAt`, `NullTimestampsAreInsertOnly`;
    - queue status (D35): `QueueStatusCountsDelayedDreamItemAsPendingOnBothProviders`, `DreamItemsAppearOnlyInUnfilteredAndSessionFilteredStatus`;
    - begin: `BeginCancelsIdleItemWhenActivityAdvanced`, `BeginCancelsIdleItemWhileDerivationPending`, `BeginRechecksEveryGateForAnUnstartedIdleItem`, `BeginNeverCancelsManualOrDeletionItem`, `BeginOfStartedItemSkipsRecheck`, `BeginPersistsSnapshotOnFirstStartOnly`, `BeginSnapshotCarriesLiveCard`, `BeginWithLostLeaseThrows`, `BeginUnderDeletingResourceEndsDeleted`, `CancelledAndDeletedCompletionsConsumeNoCounts`, `CancelAsyncCompletesDisabledWithoutConsumingCounts`, `DeadLetteredOmniBlocksIdleUntilIntervalWithoutConsumingCount` (candidate and fenced Begin, just below and exactly at the boundary; manual still begins);
    - commit: `CommitInsertsConclusionsWithSources`, `CommitIsIdempotentForIdenticalConclusions`, `CommitTombstonesWithSupportCascade`, `CardWriteWithStaleExpectedTimestampIsDropped`, `CommitReturnsPostCommitCardForInduction`, `CardConflictIsAddedToPartialReasons`, `DeductionCardConflictPersistsAcrossLeaseLoss` and `InductionCardConflictPersistsInTheFinalError`, `CommitSubtractsPersistedSnapshotClampedAtZero`, `CommitSetsLastDreamAtOnlyForCompletedOmni`, `CommitNeverTouchesLastActivityOrRaisesCount`, `CommitRecordsPhaseDoneInTheSameTransaction`, `CommitWithLostLeaseWritesNothing`, `CommitUnderDeletingResourceIsDiscarded`, `PartialOutcomeIsStoredAsSucceededWithCanonicalError`, `SuccessfulCompletionClearsPriorError`, `PendingDreamCountsAsDueWork` *(guard)*, `DreamItemsNeverAppearInJobsList` *(guard)*;
    - commit re-resolution (D27): `CommitDropsCreatedRowWhoseSourceWasPurged`, `CommitDropsCreatedRowWhoseSourceWasStagedThenTombstoned`, `CommitDropsCreatedRowWhoseSourceIsTombstonedInTheSameCommit`, `CommitDropsCreatedRowWithSourceFromAnotherCollection`, `CommitIgnoresTombstoneIdFromAnotherCollection`, `InductiveWithOneLiveSourceLeftIsDropped`, `DroppedRowAddsInvalidReferenceReason`, `SurvivingRowsStillCommit`, `DreamCommitEnqueuesNoCardRefresh`.
  - `ConclusionCascadeContractTests` (both providers; driven through `CommitAsync` tombstones): `CascadeTombstonesDependentWithoutLiveSource`, `CascadeStopsAtFixpoint`, `ConclusionSurvivesWhileAnySourceIsLive`, `CascadeTerminatesOnSourceCycles`, `CascadeHandlesDeepChains` (about 300 levels), `ExplicitConclusionWithoutSourcesIsNeverCascaded`.
  - `SqlDreamConcurrencyTests` (each concurrent test has a deterministic sequential twin): `RacingScheduleAndBeginNeverLosesAManualRequest` (an idle item is leased; a manual request and `BeginAsync` run concurrently over many iterations: afterwards a manual item is either begun with `Trigger = Manual` or a pending manual item exists; never neither), `ScheduleAndWorkspaceDeletionAcceptanceSerialize`, `ProducerDeadlockIsRetriedBoundedTimes` (a test transaction holds the unit's application lock and then requests the workspace X lock while the producer holds workspace S and waits for the application lock: one is chosen as the 1205 victim, the producer retries at most 3 times and then surfaces the error), `BeginAndCommitDoNotWaitForTheProducerLock` (a test transaction holds the application lock; `BeginAsync` and `CommitAsync` still complete), `MultiPairWritesLockInSortedKeyOrder`, `CommitRacingSourcePurgeNeverLeavesALiveRowOverTombstonedSources`.
  - `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe` (deploy report for the new index classifies `AutoSafe`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Abstractions.Tests --filter "FullyQualifiedName~Dream"`, `dotnet test test/Nachos.DataLayer.InMemory.Tests --filter "FullyQualifiedName~Dream|FullyQualifiedName~ConclusionCascade"`, `dotnet test test/Nachos.DataLayer.SqlServer.Tests --filter "FullyQualifiedName~Dream|FullyQualifiedName~ConclusionCascade|FullyQualifiedName~DeadlockRetry"`. Expected: FAIL (types missing), and after stubs compile each non-guard test fails on its assertion.
- [ ] **Step 3:** Implement the types, keys, both stores, the enqueue helper, `DeadlockRetry`, both cascades, the index and the registrations, plus the forwarding lines found by Step 1.
- [ ] **Step 4:** Re-run the three commands (expected: PASS), then `dotnet build Nachos.slnx -warnaserror` and `dotnet test test/Nachos.Architecture.Tests`. The task is merged only when all of this is green.
- [ ] **Step 5:** No spec edit (Δ text for D1, D2, D3, D5, D20, D21, D22, D23, D25, D26, D27, D28, D29, D30, D33, D34, D35, D38 goes in the PR). Commit: `feat(dream): add dream contracts, the dream store, enqueue and support cascade`.

---

## Task 2: Chain, corroboration and deletion stores (Author A)

**Files:**
- Modify (Abstractions): `src/Nachos.Abstractions/Stores/IConclusionStore.cs` (`ListDerivedFromAsync`; `TombstoneAsync` documents the cascade and enqueue), `src/Nachos.Abstractions/Domain/DerivationChanges.cs` (`CorroborationSources`; corrected comment, D3), `src/Nachos.Abstractions/Stores/IDeletionStore.cs` (documentation of the cascade and enqueue; no signature change)
- Modify (SQL): `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlConclusionStore.cs` (reverse query, corroboration merge, `TombstoneAsync` admission, cascade and enqueue), `Stores/SqlDeletionStore.cs` (session purge steps use `ConclusionSupportCascade` and the already-admitted `DreamEnqueue`; workspace purge removes pending refresh items)
- Modify (InMemory): `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`, `Stores/InMemoryDeletionStore.cs`
- Create (tests): `test/Nachos.Testing/ConclusionChainContractTests.cs` (abstract); `test/Nachos.DataLayer.InMemory.Tests/InMemoryConclusionChainContractTests.cs`; `test/Nachos.DataLayer.SqlServer.Tests/SqlConclusionChainContractTests.cs`
- Modify (tests): `test/Nachos.Testing/DeletionContractTests.cs`, `test/Nachos.Testing/DeletionPurgeContractTests.cs`, `test/Nachos.Testing/M3StoreContractTests.cs` (the corroboration tests), `test/Nachos.DataLayer.InMemory.Tests/InMemoryDeletionContractTests.cs`, `InMemoryDeletionPurgeContractTests.cs`, `InMemoryM3StoreContractTests.cs`, `test/Nachos.DataLayer.SqlServer.Tests/SqlDeletionContractTests.cs`, `SqlDeletionPurgeContractTests.cs`, `SqlM3StoreContractTests.cs`, `SqlDreamConcurrencyTests.cs` (the purge and acceptance race)
- Modify (exceptions E2 and E3): `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs` (the nested `PausingConclusionStore` forwards `ListDerivedFromAsync`), `test/Nachos.Core.Tests/Deletion/DeletionServiceTests.cs` (lines 89 to 92: `UnsupportedConclusion_Tombstoned` now expects exactly one pending delayed refresh instead of zero; rerun `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Deletion"` in Step 4)

**Depends on:** Task 1 (merged whole). **Docker:** yes.

**Contracts.**

- `ListDerivedFromAsync` returns live (non-tombstoned) conclusions in the collection whose `ConclusionSources` cite any of the given source public ids, ordered by id, at most `limit`. It does **not** apply visibility (stores never do); callers pass results through `VisibilityPolicy` (§11.8).
- **Deletion enqueue (S3, D26, D28).** Inside each session-purge step that tombstones conclusions, after the fixpoint cascade (`ConclusionSupportCascade`, no private copy), the store collects the affected `(observer, observed)` collections and calls the **already-admitted** `DreamEnqueue` entry for each, in sorted unit-key order, with `Type = CardRefresh`, `Trigger = Deletion`, `AvailableAt = now + DreamDefaults.DeletionRefreshDelay`, `SessionName = null`. The workspace lifecycle is read under the job's held S lock; when it is `Deleting` nothing is enqueued and no exception is raised (the purge never fails because its workspace is being deleted). The workspace purge removes pending (unstarted) refresh items of the workspace. A purge may run many batches; the dedupe coalesces them to one item per pair, a pending manual rebuild is left untouched, and a started refresh gets one delayed successor (D5). A transient application-lock failure propagates and the step's existing transient policy retries it (D26).
- **Direct deletion (D37).** `IConclusionStore.TombstoneAsync(workspaceName, publicId, ct)` (what `ConclusionService.DeleteAsync` calls) runs in one transaction that first takes the workspace S admission (`ConflictException` when the workspace is deleting, which the API maps to `409`), tombstones, applies the cascade and enqueues the same delayed refresh for the pair. A missing or already tombstoned conclusion is still a no-op (nothing enqueued). Step 1 reads the real `TombstoneAsync` before the change.
- **Corroboration.** For each corroborated id, the store merges `CorroborationSources[id]` into `InternalMetadata.source_message_ids` as an ordered, de-duplicated union (existing ids first), in the same fenced `CommitDerivationAsync` that bumps `TimesDerived`.

- [ ] **Step 1:** Read the real `SqlConclusionStore.TombstoneAsync` and `SqlDeletionStore` purge steps (and their InMemory twins) and confirm how they take admission. Write the tests (red-first tests must fail on their assertion; guards are marked and have a recorded mutation).
  - `ConclusionChainContractTests.DerivedFromReturnsLiveDependentsOnly`, `DerivedFromIsCollectionScoped`, `DerivedFromRespectsLimitAndOrder`, `DerivedFromEmptySourcesReturnsEmpty`.
  - `DeletionContractTests.DerivedOfDerivedChainTombstonesToFixpoint`, `PurgeEnqueuesOneDelayedCardRefreshPerPair`, `PurgeEnqueuesNothingForAWorkspaceBeingDeleted`, `PurgeDoesNotThrowConflictWhenWorkspaceDeleting`, `PurgeRefreshItemHasNullSessionId`, `RepeatedBatchesCoalesceOnePendingRefresh`, `SessionDeletionKeepsItsPairsRefreshItem`, `WorkspaceDeletionPurgesPendingRefresh`, `DirectTombstoneCascadesAndEnqueuesRefresh`, `DirectTombstoneOfMissingConclusionEnqueuesNothing`, `DirectTombstoneConflictsWhenWorkspaceDeleting`, `SessionPurgeRemovesPendingScopedDream` (a pending manual dream scoped to the session is removed with the session; an unscoped one stays). All inspect through the provider `ReadDreamItems` accessor (E4) or `SqlTestDatabase`, not the queue status.
  - `DeletionPurgeContractTests.DeletionDedupePreservesManualRebuild` (a pending manual rebuild refresh is untouched by a later purge enqueue).
  - `M3StoreContractTests.CorroborationMergesSourceMessageIdsInOrder`, `CorroborationUnionIsDeduplicated`, `CorroborationWithoutSourcesKeepsTimesDerivedBehaviour`.
  - `SqlDreamConcurrencyTests.PurgeStepThenAcceptance` and `AcceptanceThenPurgeStep` (deterministic twins: in the first a pending refresh exists after the step and is gone after the workspace purge; in the second no refresh is enqueued) and `ConcurrentSessionPurgeAndWorkspaceAcceptanceRace` (the same race over many iterations; between the step and the workspace purge a pending refresh exists only if the step won; after the workspace purge there are zero pending refresh items; never a pending refresh under a `Deleting` workspace after the workspace purge finishes), `PurgeStepAndProducerLockNeverDeadlockUnretried` (a manual schedule for the same pair races the purge step; neither surfaces an unhandled 1205).
- [ ] **Step 2:** Run `dotnet test test/Nachos.DataLayer.InMemory.Tests --filter "FullyQualifiedName~ConclusionChain|FullyQualifiedName~DeletionContract|FullyQualifiedName~DeletionPurge|FullyQualifiedName~M3StoreContract"` and the same filter on `test/Nachos.DataLayer.SqlServer.Tests` (plus `SqlDreamConcurrency`). Expected: FAIL.
- [ ] **Step 3:** Implement. Signatures first within the PR, then both providers, then the two test-side exceptions.
- [ ] **Step 4:** Re-run both, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Deletion"`. Run `dotnet build Nachos.slnx -warnaserror` (this compiles the `PausingConclusionStore` forwarder). Expected: PASS. The task is merged only when this is green.
- [ ] **Step 5:** No spec edit (D9, D10, D11, D26, D27, D28, D37, D38 Δ text goes in the PR). Commit: `feat(memory): reverse source query, corroboration union, deletion fixpoint and refresh`.

---

## Task 3: Dream options, gate and scheduler (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/DreamOptions.cs`, `DreamGate.cs`, `DreamGateResult.cs`, `DreamScheduler.cs`, `IDreamTrigger.cs`, `NoOpDreamTrigger.cs`
- Modify: `src/Nachos.Core/Deriver/DeriverService.cs` (a new `IDreamTrigger` constructor parameter; call `Poke()` after a successful commit; the only change to this file in this task; nothing constructs `DeriverService` directly, so DI absorbs the parameter)
- Modify: `src/Nachos.Hosting/NachosDeriverBuilderExtensions.cs` (`AddDeriver` registers `NoOpDreamTrigger` with `TryAddSingleton<IDreamTrigger>`, so a host that adds only the deriver, as `DeriverFixture` does with `builder.AddDeriver()`, still resolves it; Task 4 edits this file later)
- Create: `src/Nachos.Hosting/NachosDreamerBuilderExtensions.cs` (`AddDreamer()`: options with `ValidateOnStart`, the scheduler registered as the `IDreamTrigger` (replacing the no-op) and as a hosted service; Tasks 5 and 6 add keyed registrations to this file later)
- Modify: `src/Nachos.Hosting/NachosWorkerServiceCollectionExtensions.cs` (call `AddDreamer()` after the reconciler registration so the scheduler is registered after the consumer and the reconciler)
- Modify (E5): `test/Nachos.Testing/NachosApiFactory.cs` (where the factory removes the consumer and reconciler hosted services when `!RunWorkerLoops`, add `|| type == typeof(DreamScheduler)`)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/DreamGateTests.cs`, `DreamSchedulerTests.cs`, `DreamOptionsTests.cs`, `DeriverOnlyHostTests.cs`; `test/Nachos.Api.Tests/DreamSchedulerHostingTests.cs`
- Modify (tests): `test/Nachos.Worker.Tests/HostedServiceOrderTests.cs` (registration order); the existing `test/Nachos.Api.Tests` `HostedServiceOrderTests` (it runs with `RunWorkerLoops = true`) is rerun, not edited

**Depends on:** Task 1 (merged whole). **Docker:** no.

**Contracts.**

- `DreamGate.Evaluate` returns `Due` only when **all** hold: `HasPendingDerivation` is false; `NewExplicitCount >= MinNewExplicit`; `LastActivityAt` is null or at least `IdleMinutes` before `now`; the later of `LastDreamAt` and `LastFailedOmniAt` (ignoring nulls) is absent or at least `MinIntervalHours` before `now`. The result names the first failing gate (for logs). `DreamOptions.ToThresholds()` yields the `DreamGateThresholds` the handler passes to `BeginAsync` (D33); both paths use these interval semantics.
- `DreamScheduler` (`BackgroundService`): each tick (every `ScanIntervalSeconds`, or sooner when poked) pages `IDreamStore.ListCandidatesAsync(MinNewExplicit, after, CandidateBatchSize)` to the end, resolves `dream.enabled` and `reasoning.enabled` through `IConfigurationResolver.Resolve(workspace.Configuration)` (Step 1 reads the real call and its arguments first; the existing Deriver additionally passes `session.Configuration` for its session-specific work), evaluates the gate, and calls `ScheduleAsync(... Type = Omni, Trigger = Idle ...)` for due candidates with `AvailableAt = now`. An exception in one candidate is logged and does not stop the scan; cancellation stops it cleanly. A poke coalesces: any number of pokes during a scan cause one extra scan. The scheduler creates a scope per scan (the store and resolver are scoped). **Tick-level failure (D36):** an exception escaping a whole tick (for example the candidate query) is caught, logged at Error, and the next tick waits an exponentially growing delay capped at `ScanIntervalSeconds`; a successful tick resets it.
- `DreamOptions` validation (start-up, `ValidateOnStart`): every number positive, `CandidateBatchSize <= 1000`, `MaxToolRounds <= 50`. Every public member has an XML summary (DocsGen renders them).

- [ ] **Step 1:** Read the real `IConfigurationResolver.Resolve` signature and the Deriver's use of it, then write the tests with `FakeTimeProvider` and a fake `IDreamStore`.
  - `DreamGateTests.AllThreeGatesMustHold` (each gate failing alone yields not-due), `PendingDerivationBlocksDue`, `BoundariesAreInclusive`, `NullLastDreamAtPassesIntervalGate`, `NullLastActivityAtWithPositiveCountIsIdle`, `FirstFailingGateIsNamed`, `ThresholdsMatchTheOptions`.
  - `DreamGateTests.DreamGeneratedConclusionsNeverCount`: a Core-level test over the real InMemory store: a completed dream commit leaves `NewExplicitCount` and `LastActivityAt` unchanged, so the candidate is not due from dream output alone.
  - `DreamSchedulerTests.DueCandidateIsScheduledOnce`, `PendingDerivationBlocksDue` (a candidate with `HasPendingDerivation` is not scheduled), `DisabledWorkspaceIsSkipped`, `AllPagesAreScanned`, `PokeTriggersAnExtraScan`, `OneBadCandidateDoesNotStopTheScan`, `TickFailureIsLoggedAndBackedOff` (the candidate query throws: an Error log, then a longer wait, capped), `BackoffResetsAfterSuccess`, `CancellationStopsCleanly`, `ManualDreamBypassesGates` *(guard: a manual request through the store is unaffected by the scheduler's gates, asserted on the fake store's call log; mutation: make `ScheduleAsync` apply the gate)*.
  - `DreamOptionsTests.RejectsNonPositiveValues`, `DefaultsAre50Sixty8`.
  - `HostedServiceOrderTests.DreamSchedulerIsRegisteredAfterConsumerAndReconciler` (Worker.Tests), `DeriverOnlyHostResolvesTheNoOpTrigger` (`DeriverOnlyHostTests`, builds `AddDeriver()` alone), `ApiFactoryDoesNotRunTheSchedulerByDefault` (`DreamSchedulerHostingTests`: with `RunWorkerLoops = false` no `DreamScheduler` hosted service remains).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DreamGate|FullyQualifiedName~DreamScheduler|FullyQualifiedName~DreamOptions|FullyQualifiedName~DeriverOnlyHost"`, `dotnet test test/Nachos.Worker.Tests --filter "FullyQualifiedName~HostedServiceOrder"` and `dotnet test test/Nachos.Api.Tests --filter "FullyQualifiedName~ApiFactoryDoesNotRunTheScheduler|FullyQualifiedName~HostedServiceOrder"`. Expected: FAIL.
- [ ] **Step 3:** Implement. Register with `TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DreamScheduler>())` in the style of `ReconcilerService`; options with `AddOptions<DreamOptions>().BindConfiguration("Dream").Validate(...).ValidateOnStart()`.
- [ ] **Step 4:** Re-run the three commands, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Deriver"` (the deriver tests, to prove the new parameter is DI-safe) and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D6, D7, D21, D25, D33, D36, D39 Δ text in the PR). Commit: `feat(dream): add the worker-hosted dream scheduler`.

---

## Task 4: Dream agent framework (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/DreamAgentLoop.cs`, `DreamToolset.cs`, `DreamToolNames.cs`, `DreamStagedChanges.cs`, `DreamAgentContext.cs`, `PeerCardPolicy.cs`, `DreamTelemetry.cs`, `DreamSpecialistException.cs`
- Create: `src/Nachos.Core/Dreaming/Tools/GetRecentConclusionsTool.cs`, `DreamSearchConclusionsTool.cs`, `DreamSearchMessagesTool.cs`, `UpdatePeerCardTool.cs`
- Create: `src/Nachos.Core/Dreaming/Prompts/dream-deduction.v1.md`, `dream-induction.v1.md`, `dream-card-refresh.v1.md`
- Modify: `src/Nachos.Core/Llm/FakeChatClient.cs` (D13), `src/Nachos.Hosting/NachosDeriverBuilderExtensions.cs` (the `UseFakeAI` documentation names the dream agents), `src/Nachos.ServiceDefaults/Extensions.cs` (register the `Nachos.Dream` source and meter), `test/Nachos.Architecture.Tests/DependencyRuleTests.cs` (pin the `DreamSourceName` constant against `DreamTelemetry.SourceName`, next to the dialectic pin)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs`, `DreamToolsVisibilityTests.cs`, `DreamAgentContextTests.cs`, `PeerCardPolicyTests.cs`, `DreamTelemetryTests.cs`, `FakeDreamAiTests.cs`

**Depends on:** Tasks 1 and 3 (merged whole; Task 3 also edits `NachosDeriverBuilderExtensions.cs`, so the two never run in parallel, E6). **Docker:** no.

**Contracts.**

- `DreamAgentLoop.RunAsync(agent, systemPrompt, userContext, toolset, budget, ct)` calls the `IChatClient` with tool declarations, executes tool calls, feeds results back, and stops on a final text answer or after `MaxToolRounds`. Exceeding the cap throws a `DreamSpecialistException` carrying the reason `tool_round_cap` (a non-transient specialist failure; transient provider errors propagate unchanged so the queue releases without charging an attempt, §10.4). Calls are tagged with `AgentCallTags.CreateOptions(agentName, workspace, PromptTemplate)` and pinned with `FallbackPin`.
- `DreamToolset` holds the tool set per agent (D8) and rejects unknown names. Mutation tools write into `DreamStagedChanges`; read tools never mutate.
- **Session scope (D29).** `DreamAgentContext` carries the request's optional session name. When set, `search_messages` and `get_recent_conclusions` are restricted to that session; `search_conclusions` and every other tool are unscoped. The whole `VisibilityPolicy` always applies on top.
- `get_recent_conclusions` (`limit` default 20, max 50; optional `level`) lists newest first through the store, then `VisibilityPolicy`. Search tools wrap the M4 read tools unchanged.
- `PeerCardPolicy.Validate(entries)`: at most 40 entries; each non-empty, trimmed, starting with one of `IDENTITY:`, `ATTRIBUTE:`, `RELATIONSHIP:`, `INSTRUCTION:`; no duplicates. Used by `update_peer_card` only (D19). The tool returns `ErrorResult` with the reason on violation so the model can retry; nothing is staged.
- **Telemetry (D12).** `DreamTelemetry` defines the source and meter `Nachos.Dream`, the span `nachos.dream` and the counter `nachos.dream.outcome` (tags `type`, `outcome`), and nothing else. Task 5 emits them.
- The prompts state: durable identity facts and stated instructions only, never inferred traits or transient events; each prompt has an authorship line in its front matter.

- [ ] **Step 1:** Write the tests (red-first tests fail on their assertion; guards are marked and have a recorded mutation).
  - `DreamAgentLoopTests.StopsOnFinalAnswer`, `ExecutesToolCallsAndFeedsResults`, `RoundCapThrowsSpecialistException`, `TransientProviderFailurePropagates`, `ChargesInputBudget`, `TagsAgentAndPromptOnEveryCall`.
  - `DreamToolsVisibilityTests.EveryReadToolFiltersThroughPolicy`; `DreamAgentContextTests.ContextNeverIncludesInvisibleMemory`, `RebuildOmitsTheExistingCard`.
  - `DreamToolsScopeTests.SearchMessagesAndRecentConclusionsFilterBySession`, `UnscopedRunSeesAllVisibleSessions`, `OtherToolsStayUnscoped`, `ScopedRunStillAppliesVisibilityPolicy`.
  - `PeerCardPolicyTests.AgentCardCapsAtFortyEntries`, `EveryEntryNeedsACategoryPrefix`, `DuplicateEntriesRejected`, `EmptyCardIsValid`.
  - `DreamTelemetryTests.SourceExposesOnlyTheDreamSpanAndOutcomeCounter` (an `ActivityListener` and a `MeterListener` on `Nachos.Dream`: only those two instruments exist), `OutcomeCounterIsTaggedByTypeAndOutcome`.
  - `FakeDreamAiTests.FakeAnswersEachDreamAgentWithoutToolCalls`, `FakeStillRejectsUnknownAgents` *(guard; mutation: make the fake answer any name)*.
  - `DependencyRuleTests.DreamSourceNameMatchesTelemetry`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DreamAgentLoop|FullyQualifiedName~DreamTools|FullyQualifiedName~DreamAgentContext|FullyQualifiedName~PeerCardPolicy|FullyQualifiedName~DreamTelemetry|FullyQualifiedName~FakeDreamAi"` and `dotnet test test/Nachos.Architecture.Tests --filter "FullyQualifiedName~DreamSourceName"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run. Expected: PASS. Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Dialectic"` to confirm M4 is unchanged, then `dotnet build Nachos.slnx -warnaserror`.
- [ ] **Step 5:** No spec edit (D8, D12, D13, D19, D29 Δ text in the PR). Commit: `feat(dream): add the dream agent loop, read tools, and card policy`.

---

## Task 5: Dream handler and the omni dream (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/IDreamRun.cs`, `DreamRunContext.cs`, `DreamHandler.cs`, `OmniDream.cs`, `DeductionSpecialist.cs`, `InductionSpecialist.cs` (the `DreamSpecialistException` they throw is created by Task 4)
- Create: `src/Nachos.Core/Dreaming/Tools/CreateDeductiveConclusionsTool.cs`, `CreateInductiveConclusionsTool.cs`, `DeleteConclusionsTool.cs`
- Modify: `src/Nachos.Core/Worker/IWorkHandler.cs` (add the default interface method `OnDeadLettered(WorkLease lease)` with an empty body, D31), `src/Nachos.Core/Worker/QueueConsumerService.cs` (`FailAsync` calls it after the store's fail when the item reached its attempt limit; the handler's exceptions are caught and logged so the hook can never mask the original failure)
- Modify: `src/Nachos.Hosting/NachosDreamerBuilderExtensions.cs` (register `DreamHandler` as a scoped `IWorkHandler` and `OmniDream` as a keyed scoped `IDreamRun` for `DreamType.Omni`; Task 3 created the file, E6)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/DreamMutationToolTests.cs`, `OmniHandlerTests.cs`, `DreamHandlerTests.cs`; `test/Nachos.Core.Tests/Worker/DeadLetterHookTests.cs` (built on the existing `WorkerFixture`, in the style of `WorkerHostingTests`)

**Depends on:** Tasks 3 and 4 (merged whole). **Docker:** no.

**Contracts.**

- **Handler flow** (`DreamHandler`, task type `Dream`, `WorkBatchPolicy.Immediate`), all through the existing queue failure policy (S4: nothing new decides retry or dead-letter):
  1. `IDreamStore.BeginAsync(lease, options.ToThresholds())` is the first store call, before any other read or model call. `Ended` set (Cancelled or Deleted) → emit telemetry (`cancelled` or `deleted`), log Warning for Cancelled, and return; no model is called.
  2. Re-resolve `dream.enabled` and `reasoning.enabled` for **every** trigger (D33). Either false → `CancelAsync(lease, Disabled)`, telemetry `cancelled`, Warning log, no model call, no count consumed.
  3. Build `DreamRunContext(lease, begin.Request, begin.Snapshot)` and resolve `IDreamRun` by key `begin.Request.Type` (`GetRequiredKeyedService`; an unregistered key is an explicit non-transient failure subject to the existing retry and dead-letter policy). `LeaseLostException` ends the handler silently. The trigger, rebuild and session come from `begin.Request`, never from the leased payload, because a promotion may have changed them (D5, D29).
  4. After the run, classify the item with `DreamOutcomes.Classify` and emit `nachos.dream.outcome` once; log Warning for `PartiallySucceeded` and `Cancelled`. A run that throws other than a lease loss is rethrown to the queue unchanged.
  5. `OnDeadLettered` emits `failed` without changing persisted state; a telemetry failure inside the hook is logged and swallowed. If Begin returns an active snapshot with all phases marked done, finalize with an empty fenced completion using the persisted reasons and snapshot instead of returning with an open item.
- **Telemetry emission (D12).** Exactly one `nachos.dream` span per handled lease (tags `type`, `trigger`), and one outcome count per terminal outcome: `succeeded`, `partially_succeeded`, `cancelled`, `deleted` in the handler, `failed` in the hook, `unknown` when `Classify` cannot name the stored text. A lease-lost handler emits nothing (the new owner will).
- **`IDreamRun`** (`Task RunAsync(DreamRunContext, ct)`) is keyed by `DreamType`; each run performs its own fenced commits, the last carrying `Complete = true`.
- **`OmniDream`:** for each phase of `Deduction` then `Induction` that is not in `Snapshot.PhasesDone`, run the specialist, then `CommitAsync` with `Phase = <phase>`. The induction specialist receives the **post-commit card** returned by the deduction commit (`DreamCommitResult.Card`, C3), not the begin-time card, and its commit carries that card's `UpdatedAt`. A phase already committed is skipped (D22), so a retry after a transient failure or lease loss never reruns it. Outcomes (D23): a specialist that throws `DreamSpecialistException` contributes its reason (`DeductionFailed` or `InductionFailed`, plus `ToolRoundCap` when the cap caused it) and the other still runs; the store persists the union of reasons on every commit (so a deduction `CardConflict` survives lease loss), and the final commit completes with the union. Specialist failures are not persisted: a failed phase reruns on retry, bounded by the queue's attempt limit. If both phases failed, the run throws and the queue applies its normal retry and dead-letter policy. Transient provider errors propagate (release without charge).
- **Deduction tools:** `create_deductive_conclusions` takes `items[{content, source_ids (>= 1), kind: deductive | contradiction}]`; `delete_conclusions` takes `items[{id, reason: outdated | superseded}]` and is capped at `MaxDeletionsPerSpecialist`; `update_peer_card` as in Task 4. **Induction tools:** `create_inductive_conclusions` takes `items[{content, source_ids (>= 2, distinct), pattern_type: preference | behavior | personality | tendency | correlation, confidence: high | medium | low}]`; `update_peer_card`. The kind, pattern and confidence are parsed into typed values once, at the tool boundary.
- **Server-side validation for every id:** it exists in the same collection, is live, and passes `VisibilityPolicy`; otherwise the tool returns `ErrorResult` naming the offending id, and nothing is staged. A fabricated or foreign-collection id never reaches a commit, and the commit re-resolves anyway (D27).

- [ ] **Step 1:** Write the tests with `ScriptedChatClient` (the real InMemory store behind them). Red-first tests fail on their assertion.
  - `DreamMutationToolTests.DeductiveRequiresExistingSource`, `DeductiveRequiresAtLeastOneSource`, `InductiveRequiresTwoDistinctSources`, `SourcesFromAnotherCollectionAreRejected`, `TombstonedSourcesAreRejected`, `InvalidPatternTypeOrConfidenceIsRejected`, `ContradictionKindStoresLevelThree`, `DeleteRequiresOutdatedOrSupersededReason`, `DeleteOverCapIsRejected`, `ConfidenceMapsToStoredValue`.
  - `OmniHandlerTests.RunsDeductionThenInductionInOrder` (request order, and induction sees deduction's committed conclusions), `BothPhasesUpdateCardWithoutConflict` (both phases write, induction reads deduction's card, the terminal result succeeds without `card_conflict`), `OneSpecialistFailingIsPartiallySucceeded` (stored error is `partially_succeeded:deduction_failed`), `RoundCapReasonIsRecorded`, `BothSpecialistsFailingFailsTheItem`, `CardConflictIsPartiallySucceeded`, `OmniSetsLastDreamAtAndSubtractsSnapshot`, `TransientProviderFailureReleasesWithoutCharge`, `RetryAfterLeaseLossSkipsCommittedDeduction` (the deduction commit lands, the lease is lost before induction; the retried item calls only the induction agent, asserted on the scripted client's call log), `TransientFailureInInductionDoesNotRerunDeduction`, `DeductionConflictSurvivesRetryIntoTheFinalError`, `AlreadyCompletedPhasesFinalizeWithoutCallingModel`.
  - `DreamHandlerTests.BeginIsTheFirstStoreCall` (a call-recording store), `CancelledIdleDreamCallsNoModel`, `PendingDerivationBlocksRecheck`, `ManualDreamIsNotCancelledByActivity`, `PromotedRebuildIsHonouredEvenIfLeasedPayloadWasStale`, `LeaseLostStopsSilently`, `DeletingResourceEndsWithResourceDeleted`, `UnregisteredDreamTypeUsesNormalFailurePolicy`, `CardRefreshDispatchesToTheKeyedRun` (a fake keyed `IDreamRun`), `DisabledConfigCancelsWithoutModelForEveryTrigger`, `DisabledConfigConsumesNoCounts`, `SessionScopeComesFromTheBegunRequest`.
  - Telemetry (`ActivityListener`, `MeterListener`, in `DreamHandlerTests`): `EverySucceededPartialCancelledAndDeletedOutcomeIsCountedOnce`, `OneSpanPerHandledLeaseWithTypeAndTriggerTags`, `UnknownTextIsCountedAsUnknown`, `LeaseLostEmitsNothing`; warnings: `PartialAndCancelledCompletionsLogWarnings`.
  - `DeadLetterHookTests.DeadLetteredItemCallsTheHandlerHookAndCountsFailed`, `HookIsNotCalledForTransientRelease`, `HookFailureDoesNotMaskTheOriginalFailure`, `ExistingHandlersKeepWorkingWithTheDefaultHook`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DreamMutationTool|FullyQualifiedName~OmniHandler|FullyQualifiedName~DreamHandler|FullyQualifiedName~DeadLetterHook"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~WorkerHosting|FullyQualifiedName~QueueConsumer"` (the existing consumer tests, S7e), then `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D2, D5, D7, D8, D12, D22, D23, D30, D31, D33, D34 Δ text in the PR). Commit: `feat(dream): add the dream handler and the omni dream`.

---

## Task 6: `card_refresh` dream (Author B)

**Files:**
- Create: `src/Nachos.Core/Dreaming/CardRefreshDream.cs`, `CardRefreshSpecialist.cs`
- Modify: `src/Nachos.Hosting/NachosDreamerBuilderExtensions.cs` (register `CardRefreshDream` as a keyed scoped `IDreamRun` for `DreamType.CardRefresh`)
- Create (tests): `test/Nachos.Core.Tests/Dreaming/CardRefreshHandlerTests.cs`

**Depends on:** Task 5 (merged whole, which defines `IDreamRun` and the handler). **Docker:** no.

**Contracts.** The specialist has only `search_conclusions`, `search_messages` and `update_peer_card` (D8); it cannot create or delete conclusions. It reads the card and its `UpdatedAt` from `DreamSnapshot.Card` (the live card `BeginAsync` returned). `Request.Rebuild = true` presents an empty card to the model (the existing card is not injected), and the commit still carries the snapshot card's `UpdatedAt` for conflict detection. It commits once, with `Complete = true` and no phase; `card_refresh` never moves the scheduler gates (D20). A specialist failure fails the item through the queue's normal policy (a single specialist cannot be partial); a `CardConflict` completes `PartiallySucceeded` (added by the store, D23). The keyed registration for `DreamType.CardRefresh` is added here to the file Task 5 already extended (E6), so Task 5 has no forward dependency on this task. A manual rebuild requested while a refresh is already started is a no-op (D5, S7a); the rebuild is not queued behind it.

- [ ] **Step 1:** Write the tests. `CardRefreshHandlerTests.OnlyCardAndSearchToolsAreOffered`, `RebuildStartsFromAnEmptyCard`, `NonRebuildInjectsTheExistingCard`, `CommitsThroughPolicyValidatedCardOnly`, `StaleCardIsReportedAsCardConflict`, `DoesNotMoveSchedulerGates`, `DeletionTriggerIsNeverIdleCancelled`, `NoCardChangeStillCompletes`, `ManualRebuildPromotedOntoDeletionItemRunsAsRebuild`, `CardRefreshIsResolvedByTheKeyedRegistration` (the handler resolves `CardRefreshDream` for `DreamType.CardRefresh` from the real `AddDreamer()` registration).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~CardRefreshHandler"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run, then `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~Dream"` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS.
- [ ] **Step 5:** No spec edit (D18, D19, D20 Δ text in the PR). Commit: `feat(dream): add the card_refresh dream`.

---

## Task 7: Deletion refresh behaviour, end to end (Author B)

**Files:**
- Modify: `src/Nachos.Core/Deletion/DeletionService.cs` (drop the M3 "no card_refresh" comment; document the store-level cascade and enqueue), `src/Nachos.Core/Memory/ConclusionService.cs` (the `DeleteAsync` summary describes the cascade and refresh; behaviour is the store's)
- Create (tests): `test/Nachos.Core.Tests/Deletion/DeletionRefreshTests.cs`

**Depends on:** Tasks 1 and 2 (merged whole; Task 2 owns the `DeletionServiceTests.cs` edit). **Docker:** no.

**Contracts.** The behaviour lives in the stores (Tasks 1 and 2, which own the pending-count change in `DeletionServiceTests`, E3). This task pins it through the public Core entry points on the InMemory store and removes the stale comments, so a regression in the wiring (for example a handler that stops calling the store step) fails here. It adds only net-new tests: `DeletionService` over a session deletion enqueues one delayed refresh per affected pair; `ConclusionService.DeleteAsync` cascades and enqueues; the refresh item stays pending. The "workspace being deleted gets nothing" case is owned by Task 2's `PurgeEnqueuesNothingForAWorkspaceBeingDeleted` and is not duplicated.

- [ ] **Step 1:** Read `ConclusionService.DeleteAsync` and the `DeletionService` tests, pin current behaviour, then write the tests. `DeletionRefreshTests.SessionDeletionEnqueuesRefreshForAffectedPairs`, `DirectConclusionDeletionCascadesAndEnqueuesRefresh`, `RefreshIsDelayedByTheFixedDefault`, `UnaffectedPairsGetNoRefresh`, `SessionDeletionLeavesTheRefreshItemPending`. Inspect through the InMemory `ReadDreamItems` accessor (E4).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~DeletionRefresh"`. Expected: FAIL for the refresh tests.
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

- [ ] **Step 1:** Write the tests. `GetReasoningChainToolTests.DefaultDirectionIsPremisesAndUnchanged` *(guard; mutation: change the default to `both`)*, `DerivedDirectionWalksConclusionsFromPremise`, `BothDirectionsDeduplicate`, `DerivedWalkRespectsDepthBound`; `DerivedChainVisibilityTests.ReverseQueryHidesDisallowedSessions`; `DialecticPrefetchTests.PrefetchIncludesDerivedConclusions`, `PrefetchEmbedsTheQueryOnce`, `PrefetchWithoutHigherLevelsStillEmbedsOnce`; `RepresentationBuilderTests.PreEmbeddedQueryIsNotEmbeddedAgain`.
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

- [ ] **Step 1:** Write the tests. `ReconcilerOptionsValidationTests.StartUpRejectsZeroAndNegativeIntervals` *(guard; mutation: remove the existing `Validate` predicate)*, `StartUpRejectsMaxIntervalBelowInterval` *(guard, same mutation)*; `ReconcilerTests.DirectConstructionRejectsNonPositiveInterval`, `DirectConstructionRejectsMaxIntervalBelowInterval`, `BackoffDelayIsNeverNonPositive`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FullyQualifiedName~ReconcilerTests"` and `dotnet test test/Nachos.Worker.Tests --filter "FullyQualifiedName~ReconcilerOptionsValidation"`. Expected: the direct-construction tests FAIL on their assertion; the start-up tests are guards and pass before the change.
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

**Depends on:** Tasks 1 and 2 (merged whole; Task 1 defines `IDreamStore.ScheduleAsync` and the admission, Task 2 defines the deletion admission that `DELETE C` and the session purge rely on for the 409s). **Docker:** no (the API factory uses the InMemory provider).

**Contracts.** Wire shape per the manifest `ScheduleDreamRequest` (consulted, not edited): required `dream_type` (`omni` | `card_refresh`) and `observer`; optional `observed` (defaults to `observer`), `rebuild` (default `false`), `session_id` (nullable). Statuses (D24, D37): `204` with no body on success **and** on a deduplicated no-op or promotion (including a manual request onto an already-started item, D5); `404` for an unknown peer or session; `409` when the workspace, or the named session, is being deleted; `422` for a missing or invalid field, `rebuild = true` with `omni`, and a resolved `dream.enabled = false` or `reasoning.enabled = false` (Q10, Q11). `DELETE C` (direct conclusion delete) also answers `409` while its workspace is being deleted (D37, Task 2 admission), and the OpenAPI entry for it gains `409`. The route needs workspace-level access (the level of other workspace writes). The OpenAPI document gains the route and its four responses. `W/jobs` is unchanged and lists no dream items.

- [ ] **Step 1:** Write the tests.
  - `ScheduleDreamEndpointTests.OmniReturns204AndEnqueuesOneItem`, `CardRefreshWithRebuildReturns204`, `RebuildOnOmniIs422`, `MissingObserverIs422`, `UnknownDreamTypeIs422`, `UnknownPeerIs404`, `UnknownSessionIs404`, `ObservedDefaultsToObserver`, `RepeatedRequestIsADeduplicatedNoOp204`, `ManualRequestPromotesAnIdleItemAndReturns204`, `ManualRequestOntoAStartedItemIs204NoOp`, `DisabledDreamConfigurationIs422`, `DisabledReasoningConfigurationIs422`, `ScheduleDreamForDeletingWorkspaceIs409`, `ScheduleDreamForDeletingSessionIs409`, `DeleteConclusionInDeletingWorkspaceIs409`, `RequiresWorkspaceWriteAccess`, `PutCardStaysUnchecked` *(guard; mutation: route `PUT P/card` through the card policy)* (existing `PUT P/card` accepts 41 entries and unprefixed text), `DreamsListAndRunStay501` *(guard)* (`dreams/list`, `dreams/{run_id}` and `W/chat` still return `501`), `JobsEndpointListsNoDreamItems` *(guard; mutation: include dream items in `ListJobsAsync`)*.
  - `WireCoverageTests`: the M5 set test; `ScopeMatrixTests`: the workspace-level row; `OpenApiContractTests`: the operation exists with `204`, `404`, `409`, `422`, the request body, and `DELETE C` lists `409`; `OpenApiPathParameterTests`: the new status expectation.
  - `ScheduleDreamClientTests.SendsWireShape`, `Maps422ToValidationException`, `Maps404ToNotFound`, `Maps409ToConflict`, `IsNeverRetried`; the four existing client test files gain their case.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Api.Tests --filter "FullyQualifiedName~ScheduleDream|FullyQualifiedName~WireCoverage|FullyQualifiedName~ScopeMatrix|FullyQualifiedName~OpenApiContract|FullyQualifiedName~OpenApiPathParameter"` and `dotnet test test/Nachos.Client.Tests --filter "FullyQualifiedName~ScheduleDream|FullyQualifiedName~RequestShape|FullyQualifiedName~RoundTrip|FullyQualifiedName~RetryClassifier|FullyQualifiedName~ErrorMapping"`. Expected: the new tests FAIL on their assertion; the marked guards pass.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Re-run both commands (targeted reruns of exactly the files above), then `dotnet test test/Nachos.Api.Tests`, `dotnet test test/Nachos.Client.Tests` and `dotnet build Nachos.slnx -warnaserror`. Expected: PASS (the wire-manifest conformance tests must stay green).
- [ ] **Step 5:** No spec edit (D4, D18, D24 Δ text in the PR). Commit: `feat(api): schedule dreams manually`.

---

## Task 12: Offline evaluative evidence (Author C)

**Files:**
- Modify: `test/evals/Nachos.Evals/EvalCorpus.cs` (an optional `dream` block in a question script and a `cross_session` question kind), `EvalJson.cs` (the serializer entries for the new corpus types), `EvalHost.cs` (an arm that runs `omni` through the handler with a `ScriptedChatClient`; `Create` already calls `AddNachosWorker()` and accepts the AI registration callback; the drain fix below), `EvalRunner.cs` (with/without-dream arms in offline mode only), `test/evals/README.md`
- Modify: `test/evals/Nachos.Evals.Tests/CommitPausingStore.cs` (its queue-status gate reads `Totals is { Pending: 0, InProgress: 0 }`; it must ignore not-yet-due dream items the same way as the drain)
- Create: `test/evals/Nachos.Evals/DreamComparison.cs`, `test/evals/corpora/cross-session-dreaming.json` (synthetic; authorship line like the existing corpora)
- Create (tests): `test/evals/Nachos.Evals.Tests/DreamComparisonTests.cs`, `CrossSessionCorpusTests.cs`, `DreamDrainTests.cs`
- Modify (tests): `test/evals/Nachos.Evals.Tests/CorpusTests.cs` (the corpus enumeration includes the new file)

**Depends on:** Tasks 5, 6 and 8 (merged whole). **Docker:** no.

**Contracts.** The corpus has at least two sessions of messages whose answer needs a pattern across sessions (not stated in any one message). The **without** arm answers from explicit memory only; the **with** arm first runs a scripted `omni` dream (scripted tool calls create one inductive conclusion citing two explicit ones), then asks the same scripted question. The comparison reports, per arm, which conclusions the dialectic prefetch and the answer's evidence contained and whether the scripted answer scores correct. It is a deterministic **wiring** check: the scripts decide the answers, so it demonstrates that dream output reaches the dialectic and is cited, not that real models improve (D14). Offline only; `LiveGuard`, the live path and `evals-live.yml` are untouched, and the new corpus is rejected by the live runner's approval gate exactly as the others are.

**Drain (D35).** `EvalHost.WaitUntilCompleteAsync` and `BacklogAsync` wait for `Pending == 0 and InProgress == 0`. A deletion-triggered refresh is a delayed Pending item (5 minutes, D11), so an unchanged drain would hang. Both drains, and the `CommitPausingStore` gate, instead count only work that is due (`AvailableAt <= now`) or leased; not-yet-due dream items are reported by the queue status as Pending (D35) but never awaited. A scripted dream the host itself scheduled with `Trigger = Manual` is due immediately and **is** awaited.

- [ ] **Step 1:** Read the real `EvalHost` drain and the `CommitPausingStore` gate, then write the tests. `CrossSessionCorpusTests.CorpusLoadsAndHasCrossSessionQuestions`, `CorpusIsSyntheticAndCarriesAuthorship`; `CorpusTests` enumeration case; `DreamComparisonTests.WithoutDreamArmHasNoDreamConclusions`, `WithDreamArmSurfacesDreamConclusions`, `WithDreamArmCitesPremisesInEvidence`, `ComparisonIsDeterministicAcrossRuns`, `ComparisonRefusesLiveMode`, `ReportLabelsResultsAsOfflineWiringEvidence`; `DreamDrainTests.DrainIgnoresNotYetDueDreamItems` (a delayed deletion refresh does not hang `WaitUntilCompleteAsync`; bounded by a short timeout so a regression fails instead of hanging), `DrainWaitsForADueManualDream`, `CommitPausingStoreIgnoresNotYetDueDreamItems`. Re-run the existing `OfflineScriptedRunTests` and `LiveGuardTests` unchanged.
- [ ] **Step 2:** Run `dotnet test test/evals/Nachos.Evals.Tests --filter "FullyQualifiedName~DreamComparison|FullyQualifiedName~CrossSessionCorpus|FullyQualifiedName~CorpusTests|FullyQualifiedName~DreamDrain"`. Expected: FAIL on the assertions (the drain tests time out inside their own bounded timeout, not the test host's).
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

**Contracts.** Docs say, plainly: dreaming is experimental (matching the public docs), what the three gates are, their defaults and the derivation-pending block, that manual dreams bypass the gates and are deduplicated (a manual request upgrades a waiting automatic one, and is a no-op when a dream of that pair is already started, D5), what each specialist may do, that dream-run history endpoints return `501`, that `W/jobs` does not list dreams, that `schedule_dream` and `DELETE` of a conclusion answer `409` while the workspace is being deleted (D37), that the queue status counts a delayed refresh as pending (D35), and that the live improvement over M4 is **not yet measured**. The spec edits are Δ notes in the existing style (each cites its D-row; the D-rows are D1 to D39), the roadmap and §20 row are updated to "shipped (offline evidence); live comparison outstanding", and the §9.4 item 14 gap is marked closed.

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
| Outcomes `Succeeded` / `PartiallySucceeded` (§10.4), canonical reasons, test inspection, telemetry only; `Failed` and `Unknown` outcomes | 1, 5 | `DreamOutcomesTests.*`, `OmniHandlerTests.OneSpecialistFailingIsPartiallySucceeded`, `DreamStoreContractTests.PartialOutcomeIsStoredAsSucceededWithCanonicalError`, `SuccessfulCompletionClearsPriorError`, `CardConflictIsAddedToPartialReasons`, `DreamHandlerTests.UnknownTextIsCountedAsUnknown`, `JobsEndpointListsNoDreamItems` |
| Manual request onto any started item is a no-op; no lease-isolation machinery (S7a); one delayed Deletion successor only | 1, 6, 11 | `DreamStoreContractTests.ManualOntoStartedItemIsNoOpForBothTypes`, `DreamLeaseClaimsExactlyOneItem`, `ScheduleDreamEndpointTests.ManualRequestOntoAStartedItemIs204NoOp` |
| Session scope on `search_messages` and `get_recent_conclusions` only; promotion clears or keeps scope; session purge removes a pending scoped dream (D29) | 1, 2, 4 | `DreamToolsScopeTests.*`, `SessionPurgeRemovesPendingScopedDream`, `DreamHandlerTests.SessionScopeComesFromTheBegunRequest` |
| Telemetry: only the `nachos.dream` span and `nachos.dream.outcome` counter; every terminal outcome incl. the dead-letter hook (D12, D31) | 4, 5 | `DreamTelemetryTests.*`, `DreamHandlerTests.EverySucceededPartialCancelledAndDeletedOutcomeIsCountedOnce`, `DeadLetterHookTests.*` |
| Support cascade has no iteration cap; visited-set fixpoint terminates on cycles (D38) | 1, 2 | `ConclusionCascadeContractTests.CascadeTerminatesOnSourceCycles`, `CascadeHandlesDeepChains` |
| Producer serialization by a transaction-scoped application lock; bounded deadlock retry; workers never wait on it (D26) | 1, 2 | `SqlDreamConcurrencyTests.ProducerDeadlockIsRetriedBoundedTimes`, `BeginAndCommitDoNotWaitForTheProducerLock`, `MultiPairWritesLockInSortedKeyOrder`, `PurgeStepAndProducerLockNeverDeadlockUnretried` |
| `409` for scheduling or direct conclusion delete while the workspace (or named session) is being deleted (D37) | 2, 11 | `DirectTombstoneConflictsWhenWorkspaceDeleting`, `ScheduleDreamEndpointTests.ScheduleDreamForDeletingWorkspaceIs409`, `DeleteConclusionInDeletingWorkspaceIs409` |
| Queue-status semantics for delayed dream items; the offline drain must not hang (D35) | 1, 12 | `DreamStoreContractTests.PendingDreamCountsAsDueWork`, `DreamDrainTests.*` |
| Automatic cooldown after dead-letter, no count consumed (D34); enabled recheck after Begin (D33) | 1, 5 | `DreamStoreContractTests.DeadLetteredOmniBlocksIdleUntilIntervalWithoutConsumingCount`, `DreamHandlerTests.DisabledConfigCancelsWithoutModelForEveryTrigger` |
| Scheduler tick-level failure is logged and backed off (D36) | 3 | `DreamSchedulerTests.TickFailureIsLoggedAndBackedOff`, `BackoffResetsAfterSuccess` |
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
- [ ] Every Review Focus item has its named tests passing on **both** providers where it touches a store, including the SQL race, deadlock-retry and lock-order tests. Tests marked *(guard)* pass before the change and each was shown to fail under its named mutation; every other new test was observed to fail on its assertion before the implementation.
- [ ] `DreamSchemaDeployTests.AdditiveIndexIsAutoSafe` passes; no non-additive schema change exists in the diff.
- [ ] A manual `omni` completes under the fake AI in the AppHost smoke; `dreams/list`, `dreams/{run_id}` and `W/chat` still return `501`; `W/jobs` lists no dream items; `schedule_dream` and direct conclusion delete answer `409` for a deleting workspace.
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
2. Decide Q1 to Q15, or accept the defaults.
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
| Q13 | Should the session scope of a manual dream narrow only `search_messages` and `get_recent_conclusions`, leaving every other read workspace-wide (still under `VisibilityPolicy`)? | Yes (D29): the two tools that read session content; conclusion search and the reasoning chain are not session-scoped in Honcho's documented tools. | Task 4 |
| Q14 | `409` (not `404`) for `schedule_dream` and direct conclusion delete against a workspace or session that is being deleted? | Yes, matching the other write endpoints' behaviour during deletion (D37). | Task 11 |
| Q15 | After a dream dead-letters, should the automatic scheduler wait for the configured minimum interval before trying again, without consuming the explicit count? | Yes (D34): avoids a retry storm against a failing model; the count stays so the next due dream still sees the activity. | Task 5 |
