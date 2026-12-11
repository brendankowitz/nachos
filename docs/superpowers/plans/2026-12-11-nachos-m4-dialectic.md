# Nachos M4 — Dialectic Implementation Plan

> **For agentic workers:** execute each task with the `implement-task-next` skill (task slug `issue-2-m4-<name>`). Steps use checkbox (`- [ ]`) syntax for tracking. Do not start a task until every task on its **Depends on** line is merged on the milestone branch (`nachos-m4`). "Parent Task 2" means the membership-windows@1 change (half-open `Seq` membership windows) from the parent coordination table; a task that depends on it waits until it is integrated on `nachos-m4`. Open questions are in [Owner questions](#owner-questions); each has a proposed default that applies unless the owner answers otherwise.

**Goal:** A peer can ask what it knows, and gets an answer built only from memory it may read.
- `POST P/chat` answers as JSON or as Server-Sent Events, at five reasoning levels (`minimal`, `low`, `medium`, `high`, `max`).
- The answer comes from a Nachos-owned tool loop over seven read-only tools, after a prefetch of explicit and higher-level conclusions and an optional observer-perspective session history.
- `response_format` returns a JSON string that matches the caller's schema, or a `422`.
- `include_evidence` returns what was read: conclusions, message identities and the successful tool calls.
- Every chat input goes through the existing `VisibilityPolicy`. There is no parallel check.
- An evaluation harness (`test/evals`) runs offline in CI and is wired for the owner-gated live baseline.
- `W/chat` stays `501` (M6). No dream logic (M5).

**Architecture:**
- `Nachos.Abstractions` gains:
  - the wire contracts `DialecticOptions`, `DialecticResponse`, `DialecticStreamFrame`, `DialecticDelta`, `Evidence`, `EvidenceObservation`, `EvidenceMessageRef`, `EvidenceToolCall`;
  - one store member, `IMessageSearch.ListAsync(MessageSearchRequest, MessageWindow, int take, CancellationToken)`, for message reads by time window or `Seq` range under the request's scope (D18).
- `Nachos.Core` gains, under `Dialectic/`:
  - request validation (`DialecticRequestReader`, `SessionAllowlist`);
  - the structured-output subset (`StructuredOutput/ResponseFormatSchema`);
  - the tools (`IDialecticTool`, seven implementations, `DialecticToolset`, `BoundDialecticTool`, the `ToolProjection` of rows the model sees) and the request-scoped `EvidenceCollector`;
  - `DialecticService`: prefetch, the tool loop, synthesis, the structured retry and evidence (Task 6), and session history (Task 7);
  - two prompts (`dialectic.v1.md`, `dialectic-synthesis.v1.md`).
- The LLM layer gains a request-scoped provider pin (`FallbackPin`) in `NachosFallbackChatClient`, `NachosChatClients.ForProfile`, and prompt and profile tags on spans (Task 4). The fake AI answers the `dialectic` agent (Task 6, D14).
- Both providers implement the new `IMessageSearch` member. No schema change.
- `Nachos.Api` maps `POST P/chat` (JSON and SSE). `Nachos.Client` gains `ChatAsync` and `StreamChatAsync`.

**Tech Stack:** M3's stack. The tools are `Microsoft.Extensions.AI` 10.10.0 `AIFunction`s, already pinned; the loop that calls them is Nachos's own, not `FunctionInvokingChatClient` (D1). **No new NuGet packages are expected.** `Microsoft.Agents.AI` is not added in M4 (Q1). The JSON Schema subset is validated by Nachos's own code over `System.Text.Json.Nodes`, not a schema library: the subset is small and its rejection rules are Nachos's (Task 2).

**Spec:** [`docs/superpowers/specs/2026-10-07-nachos-design.md`](../specs/2026-10-07-nachos-design.md): §3, §4.2, §7.1, §8, §9.1 (SSE), §9.2, §9.3, §9.4, §11.1, §11.4–§11.8, §11.11, §16, §17 (items 1, 3, 4), §18.3, §19, §20 (M4), §21 (R3), §22. Roadmap: [`2026-10-07-nachos-roadmap.md`](2026-10-07-nachos-roadmap.md). Previous milestone: [`2026-11-08-nachos-m3-recall.md`](2026-11-08-nachos-m3-recall.md). Wire manifest: `test/contracts/honcho-v3-wire.json` (Honcho 3.6.0). Tracking issue: #2.

## Global Constraints

These carry over from M1–M3 and the roadmap:

- **Clean-room (spec §3):** never read Honcho `src/`, `sdks/` or `mcp/`, or Honcho's prompt text. The dialectic prompts, the synthesis prompt and the eval judge prompt are **written from this plan and spec §11.7 alone**, and each carries an authorship line in its front matter, as `deriver.v1.md` does. Behavioural evidence about Honcho is limited to the public docs quoted in this plan and the wire manifest. Where Nachos chooses, the plan says so.
- **Evidence quoted from Honcho's public docs** (the only Honcho evidence this plan uses):
  - [Platform reference](https://honcho.dev/docs/v3/documentation/reference/platform): "A peer-scoped key acts on its own peer, plus read-only access to the sessions its peer is an active member of … It cannot write to those sessions or act on other peers." "A session-scoped key is confined to its own session and cannot reach peer routes." "On the chat endpoint, a peer-scoped key can only name sessions its peer is an active member of — both the `session_id` and every session in a session allowlist. Naming any other session returns `401`. Workspace and admin keys pass the allowlist through as given."
  - [Chat](https://honcho.dev/docs/v3/documentation/features/chat): `reasoning_level` "is optional and defaults to `low`". "The response body is `{"content": "..."}`, or `{"content": null}` when nothing relevant was found." Streaming: "The agent gathers context before it answers, so the answer usually arrives as a single chunk once it finishes; only an answer synthesized at the tool-call limit streams as it is generated." `session_id` restricts to one session; a set of sessions uses the session allowlist (`filters`). Workspace chat "requires a workspace- or admin-level key" (M6).
  - [Using filters, "Scoping Recall to Sessions"](https://honcho.dev/docs/v3/documentation/features/advanced/using-filters): chat `filters` is a session allowlist with the single key `session_id`, whose value is a string, a list of strings, or `{"in": [...]}`. It fails closed: any other key, any other shape and a malformed id are `422`; more than 1,000 sessions is `422`; a `session_id` sent alongside `filters` must appear in the allowlist, else `422`; `[]` is valid and recalls nothing; a peer key naming a non-member session is `401` on chat. Under an allowlist only `explicit` conclusions are used, reasoning-chain traversal is unavailable, and message recall is restricted to the allowlisted sessions on every path (semantic, keyword, date range).
  - [Structured outputs](https://honcho.dev/docs/v3/documentation/features/advanced/structured-outputs): the supported and rejected schema constructs listed in Task 2; "At the API level, `content` in the response is always a string. When `response_format` is set, it is a JSON-encoded object conforming to your schema." With streaming, the chunks (usually one) concatenate to valid JSON. The page documents "Model fails to produce valid structured output after retries → 500" (Nachos: `422`, D3).
  - [Evidence](https://honcho.dev/docs/v3/documentation/features/advanced/evidence): evidence is collated from what was read, not reported by the model, so it over-reports (every prefetched conclusion is listed); it is collected only when `include_evidence` is true; `tool_calls` records successful invocations only, without their results; messages carry identity only (`id`, `session_id`, `peer_id`, `created_at`); absent or null means not asked, present with empty lists means asked and nothing read; streaming sends evidence on the final event; evidence never widens a scoped or allowlisted query; `reasoning_trace_id` is "currently always null" (Nachos fills it, D4).
  - [Streaming](https://honcho.dev/docs/v3/documentation/features/advanced/streaming-response): `text/event-stream` when `stream` is true; each event is `{"delta": {"content": "..."}, "done": false}`, then a final `{"done": true}`.
- **No live LLM or Azure calls by any agent or by CI on PRs (spec §18.3).** Every test uses the fake AI or `ScriptedChatClient`. The live eval baseline is an [owner action](#owner-actions-requested-not-performed-by-agents).
- **Schema:** no DDL change in M4. The schema version stays `1`.
- **No stubs as features (roadmap rule 3):** `W/chat` and every other M5+ route stay `501`.
- **Interfaces flow forward (roadmap rule 2):** `IMessageSearch` gains one member; no existing signature changes. `NachosOptions.Dialectic` changes type but keeps its configuration path (`Nachos:Dialectic:CustomInstructions`), so no deployment setting breaks (D19).
- **Membership (membership-windows@1):** every chat read that depends on membership (the four message tools, the message part of `get_conclusion_context`, the session history) goes through `MessageSearchScope.PeerPerspective` inside `IMessageSearch`, which parent Task 2 updates. No M4 code reads `SessionPeers.JoinedAt`/`LeftAt` directly; `ArchitectureTests` keeps it that way (Task 7).
- **Docker:** local Docker on the agents' hosts is unstable. Docker-heavy tasks are marked; their full SQL and AppHost validation runs on GitHub CI, and the PR records the CI run.
- **Coding standards:** the owner's .NET standards (`~/.claude/CLAUDE.md`) apply. Seal classes, use one constructor and constructor injection, pass `CancellationToken` all the way down, return `IReadOnlyList<T>`, and add no speculative abstraction. Comments only for a non-obvious *why*.
- **SDK/CPM/Nullable/TreatWarningsAsErrors:** unchanged.

## Ownership and sequencing

The tasks are agent-neutral. Two or three authors can work in parallel on disjoint files. **Docker-heavy:** Task 3 (its SQL half) and Task 10 (the AppHost smoke).

```
1 Contracts + validation ──> 5 Tool framework + conclusion tools ──┐
2 Structured-output subset ────────────────────────────────────────┼──> 6 DialecticService ──┐
4 Provider pin + scripted client ──────────────────────────────────┘                         ├──> 7 Message tools + session history ──┬──> 8 API, auth, client, conformance ──┬──> 10 Docs, AppHost smoke
parent Task 2 ──> 3 Message range reads ─────────────────────────────────────────────────────┘                                        └──> 9 Eval harness ──────────────────────┘
```

- Tasks 1, 2 and 4 start immediately and in parallel. Task 3 starts when parent Task 2 (membership-windows@1) is integrated, and runs in parallel with 1, 2, 4, 5 and 6 (its files are the store interface and the two providers only). Task 4 makes a one-line edit to `DeriverService.cs` and `SummarizerService.cs`; if parent Task 2 is still editing `DeriverService.cs`, coordinate in the PR's coordination table.
- Task 5 needs 1. Task 6 needs 1, 2, 4 and 5.
- Task 7 needs 3 and 6 (and so 5 and parent Task 2). It is **strictly after 6**: besides its own tool files it adds session history to `DialecticService.cs` and registers its tools in `NachosDialecticToolsExtensions.cs` (created by Task 5), both already merged, so no two concurrent tasks touch the same file.
- Tasks 8 and 9 need 7 and run in parallel on disjoint files. Task 10 needs 8, and 9 for the eval guide.

**Spec amendments: section → owning task.** Each § edited in M4 has exactly one owning task; no two concurrently runnable tasks own the same §. A task whose work a § describes cites the D-row in its PR and leaves the edit to the owner, which writes it as built.

| Spec § | Owner | Content (D-rows) |
|---|---|---|
| §4.2 | Task 6 | Agent Framework not adopted in M4 (D1); `get_reasoning_chain` walks premises only until M5 (D15). |
| §7.1 | Task 3 | `IMessageSearch.ListAsync` and `MessageWindow` (D18). |
| §8 | Task 6 | The `Nachos:Dialectic` keys (D11, D19). |
| §9.1 | Task 8 | SSE headers, first-frame rule, truncation (D6). |
| §9.2 | Task 8 | The M4 routes auth table from Task 8 Step 0. |
| §9.3 | Task 8 | The `P/chat` body as built: allowlist rules, `{}`, `[]` (D2). |
| §9.4 | Task 8 | New entries for D2 (100-session cap; chat `filters` is not the conclusion filter), D3 (`422`), D4 (`reasoning_trace_id`). |
| §11.1 | Task 6 | Own tool loop (D1), levels and `ForProfile` (D11), provider pin (D12). |
| §11.7, except the subsection below | Task 6 | The flow as built: prefetch (D10), tool framework, result projection and conclusion tools, evidence (D13), when synthesis runs and streams (D5), `content: null` (D7), JSON-mode structured output and the subset (D20), levels, prompts. |
| §11.7 subsection "Message tools and session history" | Task 7 | Observer-perspective message tools (D8), session history (D9). |
| §11.8 | Task 7 | M4 as a consumer: prefetch, every tool, card, session history; no parallel check. |
| §16 | Task 8 | Chat never retried (D16). |
| §17 (items 1 and 4) | Task 9 | Fake AI and scripted tool calls (D14); the eval harness, metrics and cost (D17, D21). |
| §18.3 | Task 9 | `evals-live.yml` is the eval path through `azure-live` (D17). |
| §19 | Task 6 | Prompt and profile tags on LLM spans (Task 4), the dialectic spans and instruments. |

Task 10 checks that every row has landed and lists any gap in its PR.

## Review Focus

These are the high-risk behaviours. Each is pinned by a named test in its owning task.

1. **Visibility on every chat input.** Under an allowlist there is no higher-level prefetch, no card and no `get_reasoning_chain` tool, and every message tool and the session history stay inside the allowlisted sessions. An empty allowlist reads nothing, makes no model call and returns `content: null`. A message tool or the session history never returns a message outside the observer's perspective, and no premise id outside the authorized collection reaches the model or the evidence. Pinned by `DialecticVisibilityNegativeTests` (Task 6), `ToolProjectionTests.ExcludedPremise_IdOmittedEverywhere` and `GetReasoningChainToolTests.CrossCollectionPremise_RowIdAndDescendantsOmitted` (Task 5), `MessageToolVisibilityNegativeTests.MessageTools_NeverReturnOutsideObserverPerspective`, `.MessageTools_ConfinedToAllowlist` and `SessionHistoryTests.History_NeverOutsideObserverPerspective` (Task 7), and `ChatEndpointTests.History_ExcludesPreJoinMessages`, `.History_ExcludesMessagesAfterLeave` (Task 8).
2. **Evidence equals what was read, and never widens.** Pinned by `EvidenceCollectorTests.RecordsOnlyReturnedRows` and `.FailedToolCall_NotRecorded` (Task 5), and `DialecticEvidenceTests.Allowlisted_EvidenceConfined` (Task 6).
3. **SSE framing and cancellation.** The frames are byte-exact, the terminal frame carries evidence, a client disconnect cancels the model call, and an error before the first frame is a normal JSON `422`. Pinned by `ChatSseTests.FramesExact`, `.TerminalFrameCarriesEvidence`, `.ClientDisconnect_CancelsModelCall`, `.ErrorBeforeFirstFrame_IsJson422`, `.ArbitraryWireFragmentation_RawHttp` and `ChatStreamTests.ArbitraryChunkBoundaries_ParseIdentically` (Task 8), and, in both smokes, the pinned SDK streaming calls plus the terminal frame (`done: true`, evidence present or absent) asserted on raw HTTP. Byte fragmentation and terminal frames are wire-only coverage (raw HTTP and `Nachos.Client`); the SDK calls are SDK conformance.
4. **Structured output.** Every rejected construct is a `422`, including a recursive `$ref` (the error names the cycle), depth 21 and 501 nodes counted on the expanded tree, and no model is called for it. An answer that fails validation twice is a `422`; once, it is retried and succeeds; a streamed structured answer is validated before its first frame. The synthesis asks for JSON-object mode, never a provider-transformed schema. Pinned by `ResponseFormatSchemaTests.Unsupported_Rejected` (Task 2), and `DialecticStructuredOutputTests.SchemaRejected_NoModelCall`, `.InvalidTwice_Returns422`, `.InvalidOnce_RetriesAndSucceeds`, `.StreamedStructured_ValidatedBeforeFirstFrame` and `OpenAiStructuredRequestTests.Synthesis_SendsJsonObjectNotJsonSchema` (Task 6).
5. **Provider pinning.** Once a request has a provider, it never falls back to another one. Pinned by `FallbackChatClientTests.Pinned_NeverFallsBack`, `.FirstSuccess_SetsPin` and `.Pin_SurvivesOptionsClone` (Task 4), and, through the real `NachosChatClients` pipeline, `DialecticPinTests.FallbackWinsTurn1_EveryLaterCallOnThatLink`, `.StructuredCorrection_SameLink` and `.StreamedStructured_NoFrameBeforeValidation` (Task 6).
6. **Level caps and tool sets.** Pinned by `DialecticToolLoopTests.ToolLoop_StopsAtLevelCap` (theory over the five levels, against a provider double that honours the tools offered and never returns a call when `Tools` is null) and `.Minimal_OffersOnlyTwoTools` (Task 6, with test tool doubles), and `MessageToolTests.Minimal_RegisteredToolsAreTheTwo` (Task 7, real DI).
7. **Auth and its precedence.** Pinned by the `ScopeMatrixTests` rows and `Chat_PeerKey_OtherPeer_401`, `Chat_PeerKey_NonMemberSessionId_401`, `Chat_PeerKey_MissingSession_401`, `Chat_PeerKey_NonMemberAllowlist_401`, `Chat_WrongWorkspaceKey_401`, `Chat_WrongWorkspaceKey_MalformedBody_401`, `Chat_PeerKey_MalformedBody_422`, `Chat_SessionKey_401` (Task 8).

---

## Spec-vs-code divergences (resolved by this plan)

| # | Spec or Honcho docs say | Code on `main` | Plan |
|---|---|---|---|
| D1 | §11.1 and §4.2: Microsoft Agent Framework (`ChatClientAgent`, `AIFunction` tool loops) is adopted in M4 for the dialectic agent. | `Microsoft.Extensions.AI` 10.10.0 is pinned; `Microsoft.Agents.AI` is not referenced. | **(Q1 default)** No `Microsoft.Agents.AI` and **no `FunctionInvokingChatClient`** in M4: Nachos owns the loop (Task 6) over the dialectic pipeline, with `AIFunction` tools. Checked in the M.E.AI 10.10.0 assembly: once its iteration count reaches `MaximumIterationsPerRequest`, `FunctionInvokingChatClient.GetResponseAsync` clones the options without the function tools and makes one more inner call inside the same non-streaming call; it returns every turn's messages in one `ChatResponse.Messages`; and it catches a function's exception while the request token is not cancelled and hands it to the model as a result, rethrowing only once consecutive failing rounds exceed `MaximumConsecutiveErrorsPerRequest` (default 3). The first conflicts with a streamed synthesis, the last with the rule that an unexpected tool exception is a `500`. A level's `MaxToolIterations` is the number of tool rounds before synthesis. `ChatClientAgent` wraps the same function-invocation client, and the dialectic is stateless per request (no threads, no memory providers). Agent Framework 1.4.0 also brings transitive packages unused here (`Microsoft.Agents.AI.Abstractions`, `Microsoft.Extensions.AI.Evaluation` 10.4.0, `Microsoft.Extensions.Compliance.Abstractions`, `Microsoft.Extensions.VectorData.Abstractions` 9.7.0), each needing licence review and widening the vulnerability surface. Tools are plain `AIFunction`s, so adopting an agent framework later (for example for M5's dream specialists) does not change them. Task 6 amends §11.1 and §4.2. |
| D2 | Honcho docs: chat `filters` is a session allowlist, capped at 1,000 sessions. | `P/representation` parses `filters` as a conclusion filter (`FilterParser.Parse(…, ResourceKind.Conclusion)` in `NachosService.Memory.cs`). | Chat `filters` is the fail-closed session allowlist of the using-filters doc, capped at **100 submitted entries** (counted before duplicates collapse; `422` at `["body","filters","session_id"]` above it), matching §9.4 entry 17's bound on membership checks per request (Q3). `session_id` with `filters` must be in the allowlist, else `422` at `["body","session_id"]`. The effective allowlist is `session_id` ∩ `filters`, passed to `VisibilityPolicy.Create`. `{}` is the same as no `filters` (Nachos choice). The `P/representation` `filters` parity gap is a follow-up issue, not M4 (Q7). Task 8 amends §9.3 and adds the §9.4 entry. |
| D3 | Honcho docs: structured output that fails after retries is `500`. | — | Spec §11.7 and the manifest (statuses 200 and 422 only): retry once, then **`422`** with `detail`. Task 8 adds the §9.4 entry (Q9). |
| D4 | Honcho docs: `reasoning_trace_id` is "currently always null". | — | Nachos sends the request's W3C trace id (lower-case hex, from the dialectic activity, else `Activity.Current`), or null when no trace is active. The field is a nullable string, so this is additive. Task 8 adds the §9.4 entry. |
| D5 | §11.7: "the tool loop runs non-streaming, then the final synthesis streams". | — | The loop runs non-streaming, one round per model call. If the model answers (no tool call) within its rounds and no `response_format` is set, that text is the answer, sent as one delta, with no second model call (the chat doc's "usually … a single chunk"). A **separate synthesis call, with no tools** (`Tools = null`), runs when the last permitted round still called tools, or when `response_format` is set (even after an early answer, so the output is always validated). It streams token deltas when `stream` is true and there is no `response_format`. With `response_format` and `stream`, the synthesis output is buffered, validated (and retried once) and then sent as one delta, so a `422` is still a normal JSON error before any SSE byte. Task 6 amends §11.7 "Streaming". |
| D6 | §9.1 defines the frames; no error frame is specified. | — | Request validation, auth, `scope` and schema-subset failures are normal JSON errors before any SSE byte. Response headers are not sent until the first frame is ready. A failure after the first frame aborts the response without a terminal `done` frame (a client sees a truncated stream) and is logged; no error frame is invented (Honcho documents none). A client disconnect cancels the model call through `RequestAborted`. Task 8 amends §9.1. |
| D7 | Honcho docs: `{"content": null}` "when nothing relevant was found". | — | **(Q4 default)** "Nothing relevant" means **nothing read**: after the loop the `EvidenceCollector` (always active; serialized only when `include_evidence`) holds zero conclusions and zero messages; session-history messages count as read. Then no synthesis call is made; JSON returns `{"content": null}` and SSE sends only the terminal frame. This **takes precedence over `response_format`** (the structured-outputs doc: "or None if no relevant information"): no schema-valid object is invented. An empty allowlist short-circuits before any model call. Task 6 amends §11.7. |
| D8 | §11.7: tools are "all workspace-scoped and filtered by visibility". | `MessageSearchScope.PeerPerspective` exists (M3). | **(Q2 default)** Message tools read `MessageSearchScope.PeerPerspective(observer)`, where the observer is the route's `peer_id`, further narrowed by the policy (allowlist or `session_id`). They never read workspace-wide, so a message tool never returns a message its observer did not see. Conclusion tools read the observer→observed collection. §11.7 is clarified to "workspace-bounded, observer-perspective" (Task 7). |
| D9 | §11.7 step 4: "Optionally add session history". | `SessionContextService.GetContextAsync` assembles a session's summary and messages, but as the session sees them, not as one peer did. | **(Q5 default for the budget)** Only when `session_id` is set: the newest messages of that session visible under `MessageSearchScope.PeerPerspective(observer)` and the request policy, read through `HybridSearchService.ListAsync` (Task 3's `IMessageSearch.ListAsync`, a `SeqRange` window in that session, newest first), whole messages within `Nachos:Dialectic:SessionHistoryTokens` (default 4,000), restored to chronological order. **No summary:** a summary cannot be attributed to the observer's windows. History messages are recorded as evidence. A missing session is a `404`. Name-based session checks share §9.4 entry 21's known gap (a later session created with the same name), which M4 does not change. Task 7 builds it and amends its §11.7 subsection. |
| D10 | §11.7 step 3: prefetch explicit and higher-level conclusions separately (10 each at `minimal`, 25 otherwise). | `RepresentationBuilder.RankAsync` ranks semantic matches then newest, but `RankedRepresentation` exposes only `Count` and `Format`, not its conclusions. | Two `RankAsync` reads of the observer→observed collection under the policy's `Restrict`: explicit (`Level eq explicit`) and higher-level (`Level in deductive, inductive, contradiction`), each with `MaxConclusions` = `SearchTopK` = k. The query is the search text only when an embedding generator is registered (its first chunk, as `SessionContextService` embeds), else the reads are newest-first. `RankedRepresentation` gains `Conclusions` (best-ranked first) so the rows can be recorded as evidence. Under an allowlist the higher-level read is skipped. The card (observer→observed) is read when `policy.IncludesPeerCard`. Task 6 amends §11.7. |
| D11 | §11.1: `ModelProfile` has a reasoning effort and a tool-iteration cap; "each dialectic level names a profile". | `ModelProfile` has `Model`, `MaxOutputTokens`, `Temperature`, `Fallback`. `NachosChatClients` resolves pipelines only by agent (`ForAgent`). | Levels live in `Nachos:Dialectic:Levels:{Minimal,Low,Medium,High,Max}` = `{ Profile, MaxToolIterations, MaxOutputTokens, Tools }`. `Profile` null (the default) uses `ForAgent("dialectic")` (`Llm:Agents:dialectic`, else the `default` profile); a name uses the new `NachosChatClients.ForProfile`. Iterations default 1, 5, 2, 4, 10 (tool rounds before synthesis, D1); `MaxOutputTokens` null (the profile's); `Tools` null means all seven, except `minimal` (two). A configured `Minimal.Tools` may name only `search_conclusions` and/or `search_messages`; any other name fails options validation at startup. `reasoning_level` absent is `low` (chat doc). `ModelProfile` gains **no** reasoning-effort field in M4 (Q8). Task 6 amends §11.1 and §8. |
| D12 | §11.1: "Once a tool loop has settled on a provider, the final streaming attempt is pinned to that provider." | `NachosFallbackChatClient` falls back per call; streaming falls back only before the first update. | A request-scoped `FallbackPin` object travels in `ChatOptions.AdditionalProperties` under `FallbackPin.PropertyKey`. The first successful call of a request records which chain link answered; every later call of that request (the remaining rounds, the synthesis, the structured retry) goes only to that link, with no fallback. `ChatOptions.Clone()` in M.E.AI 10.10.0 creates a new `AdditionalProperties` dictionary holding the same value references (checked), so a reference-type pin survives cloning. Without a pin the behaviour is unchanged (Deriver, Summarizer). Task 4 builds it; Task 6 amends §11.1. |
| D13 | §11.7: the `EvidenceCollector` records conclusions, messages, ordered tool calls and the trace id. | — | Shape per the Evidence doc and the manifest: conclusions as `EvidenceObservation` (the manifest requires `id`, `content`, `level`, `observer_id`, `observed_id` and `created_at`; `session_id` and `source_ids` are optional, and Nachos always emits `source_ids`, filtered as in Task 5's projection), messages as `EvidenceMessageRef` (identity only), tool calls in call order with their JSON arguments (successful only). Rows are de-duplicated by id in first-read order. Prefetched rows and session-history messages count as read. Only rows a tool actually returned count (a row cut by the tool-result budget was not read). Task 5 builds it; Task 6 amends §11.7. |
| D14 | §17 item 1: unit tests use `FakeChatClient`, "which returns scripted responses and tool calls". | `FakeChatClient` (fake-AI mode) answers only `deriver` and `summarizer`; `ScriptedChatClient` (`test/Nachos.Testing`) scripts text and failures. | The fake AI answers `dialectic` deterministically: no tool calls; an answer built from the prefetched conclusions in its input; for a structured synthesis, a minimal instance of the schema it finds under `DialecticService.ResponseSchemaKey` (D20). That lets the AppHost smoke and SDK conformance run without a model. Scripted tool calls, streams and blocking calls are added to `ScriptedChatClient` (Task 4); the fake AI's dialectic answer is Task 6's (it needs Task 2's schema model and Task 6's input document). Task 9 amends §17 item 1. |
| D15 | §4.2: `get_reasoning_chain` walks premises ↔ conclusions (M5); §11.7 prefetches higher-level conclusions. | Every stored conclusion is explicit (Deriver output or `POST C`); `ConclusionRecord.SourceIds` is empty for all of them. | `get_reasoning_chain` walks `SourceIds` (premises) only, breadth-first. **Until M5 derives conclusions, the chain is the conclusion itself with no premises**, and the higher-level prefetch is empty. The tool and the read are built now so M5 adds data, not code paths. The reverse direction (conclusions derived from this one) needs a `ConclusionSources` query and is M5's. Task 5 builds it; Task 6 amends §4.2. |
| D16 | §16: "`IAsyncEnumerable<string>` chat streaming"; "all chat calls are never auto-retried". | `RetryClassifier.Classify` already returns `Never` for any template ending in `chat`. | **Coordinator ruling, replacing the brief's proposal to retry JSON chat before any response: chat is never retried** by `NachosHttpClient`, JSON or SSE, as §16 and the current `RetryClassifier` say (an LLM call is not free to repeat). Pinned by `RetryBoundaryTests.Chat_Json_OneAttempt` and `.Chat_Stream_OneAttempt` (Task 8). `StreamChatAsync` yields `DialecticStreamFrame`, not `string`, because the evidence rides on the terminal frame; the content deltas are `frame.Delta?.Content`. Task 8 amends §16. |
| D17 | §17 item 4: corpora are "LongMemEval-style subsets plus synthetic multi-peer cases"; "Compare against a pinned Honcho baseline run". | No `test/evals`. `eng/ci/Test-WorkflowPolicy.ps1` requires every workflow to run on exactly `pull_request`, `push` and `workflow_dispatch` and forbids `id-token: write` outside the Pages deploy job. | **(Q6, Q10 defaults)** M4's corpora are synthetic, written fresh. A LongMemEval-style public subset is a follow-up after a licence check. The Honcho baseline comparison is deferred (it needs an owner account on Honcho's hosted service). The live run is a new `workflow_dispatch`-only workflow, `evals-live.yml`, in the `azure-live` environment. Its first step refuses any ref but `refs/heads/main` before the OIDC login; it has no `if:` or `continue-on-error`, and no later step has `continue-on-error` or a status function (`always()`, `failure()`, `cancelled()`, `success()`) in its `if:`; Task 9 adds a reviewed profile for it to `Test-WorkflowPolicy.ps1`, with mutation tests before and after the login. That check lives in the workflow revision being dispatched, so the binding control is the environment's: required reviewers and a deployment-branch rule restricting `azure-live` to `main` are owner actions. Task 9 amends §17 and §18.3. |
| D18 | §7.1 lists the store interfaces. | `IMessageSearch` has `VectorAsync` and `LexicalAsync` only. `IMessageStore.ListAsync`/`ListRangeAsync` read one session with no peer perspective. | `IMessageSearch.ListAsync(MessageSearchRequest request, MessageWindow window, int take, CancellationToken ct)`, where `MessageWindow` is `Time(DateTimeOffset? From, DateTimeOffset? Before, bool NewestFirst)` or `SeqRange(string SessionName, long FromSeq, long ToSeq, bool NewestFirst)`. The scope (including the peer perspective, with the store's own membership predicate) and the filter apply as in the other two members. No new index (Task 3 records the plan of a peer-perspective time window). Task 3 amends §7.1. |
| D19 | §8: a `Dialectic` options section holds the levels. | `NachosOptions.Dialectic` is the wire record `DialecticConfiguration` (custom instructions only). `eng/DocsGen` `OptionsReference.AppendObject` throws on any property type it does not know, including dictionaries and arrays, and on a member without an XML `summary`. | `NachosOptions.Dialectic` becomes `DialecticSettings` (`CustomInstructions`, `Levels`, `SessionHistoryTokens`), mapped back to `DialecticConfiguration` by `ToResourceConfiguration`. It is not named `DialecticOptions` because that is the wire request record. `Levels` is a class with five named properties, not a dictionary. Every new options type and property carries an XML `summary`. `OptionsReference` learns `string[]`. `Tools` defaults to null because the configuration binder appends to a non-null default array. Task 6 amends §8. |
| D20 | Honcho docs (structured outputs): "native structured output". | Checked in M.E.AI.OpenAI 10.10.0: for a `ChatResponseFormatJson` with a schema, `OpenAIChatClient` rewrites the schema with its strict transform (every property required, `additionalProperties: false`, `default` moved into the description) and sends `json_schema`; without a schema it sends `json_object`. | The synthesis uses **JSON-object mode** (`ChatResponseFormat.Json`, no schema) with the normalized schema rendered into the synthesis prompt; Nachos validates the output and retries once with the validation error (D3). The accepted subset (optional properties, defaults) is never transformed by a provider. The fake AI reads the normalized schema from `ChatOptions.AdditionalProperties[DialecticService.ResponseSchemaKey]` (D14). Task 6 amends §11.7. |
| D21 | §17 item 4: the evals report cost. | — | Every run, offline included, records tokens per prompt id and version and per model or deployment actually used: the fallback link that answered, with the synthesis and each structured retry counted. Loop calls carry `nachos.prompt` = `dialectic@1`; the synthesis and its structured retry carry `dialectic-synthesis@1` (Task 6), so the two totals are separate. The model is the response's `ModelId`, else the answering profile's configured `Model` (`Llm:Profiles:{profile}:Model`), never the profile name alone (a profile name is not a model). Offline runs get deterministic `Usage` and `ModelId` from `ScriptedChatClient` (Task 4) and the fake AI (Task 6), so their totals are exact. Cost = tokens × a pricing file the owner supplies at live-run time (`--pricing <path>`); none is committed. Without one, or for a model the file does not list, the report says "not priced". Task 9 amends §17 item 4. |

---

## Tasks

### Task 1: Wire contracts and request validation

**Files:**
- Create in `src/Nachos.Abstractions/Contracts/`: `DialecticOptions.cs`, `DialecticResponse.cs`, `DialecticStreamFrame.cs`, `DialecticDelta.cs`, `Evidence.cs`, `EvidenceObservation.cs`, `EvidenceMessageRef.cs`, `EvidenceToolCall.cs`.
- Create in `src/Nachos.Core/Dialectic/`: `ReasoningLevel.cs` (the enum and `ReasoningLevels.Parse`/`Name`), `SessionAllowlist.cs`, `DialecticRequest.cs`, `DialecticRequestReader.cs`.
- Modify `src/Nachos.Api/Json/NachosJsonContext.cs` and `src/Nachos.Client/WireJson.cs`: register the eight contracts. No route yet.
- Tests: `test/Nachos.Abstractions.Tests/DialecticContractTests.cs`; `test/Nachos.Core.Tests/Dialectic/{SessionAllowlistTests,DialecticRequestReaderTests}.cs`.

**Depends on:** none. **Docker:** no.

**Contracts** (manifest names and fields exactly; `JsonPropertyName` on every property, as the existing contracts do):
- `DialecticOptions(string Query, string ReasoningLevel = "low", bool Stream = false, JsonObject? ResponseFormat = null, bool IncludeEvidence = false, string? SessionId = null, string? Target = null, JsonObject? Filters = null, JsonNode? Scope = null)`. `reasoning_level`, `stream` and `include_evidence` are not nullable in the manifest, so they follow the existing optional non-nullable pattern (`MessageSearchOptions.Limit`): an explicit `null` is a `422` at the field. `scope` is `JsonNode?` like `PeerRepresentationGet.Scope` (the manifest's array-or-string union).
- `DialecticResponse(string? Content, Evidence? Evidence)`. `content` is always written, including `null` (the JSON context's `DefaultIgnoreCondition` is `Never`); `evidence` carries `JsonIgnore(Condition = WhenWritingNull)`, so it is absent when not requested.
- `DialecticStreamFrame(DialecticDelta? Delta, bool Done, Evidence? Evidence)` and `DialecticDelta(string Content)`, with `Delta` and `Evidence` ignored when null, declared in that order so the frames serialize as `{"delta":{"content":"…"},"done":false}` and `{"done":true}` or `{"done":true,"evidence":{…}}`.
- `Evidence(IReadOnlyList<EvidenceObservation> Conclusions, IReadOnlyList<EvidenceMessageRef> Messages, IReadOnlyList<EvidenceToolCall> ToolCalls, string? ReasoningTraceId)`.
- `EvidenceObservation(string Id, string Content, string ObserverId, string ObservedId, string? SessionId, string Level, IReadOnlyList<string> SourceIds, DateTimeOffset CreatedAt)`; `EvidenceMessageRef(string Id, string SessionId, string PeerId, DateTimeOffset CreatedAt)`; `EvidenceToolCall(string ToolName, JsonObject ToolInput)`.

**Validation (`DialecticRequestReader.Read(string workspaceId, string peerId, DialecticOptions options) → DialecticRequest`):**
- Ids as `NachosService.Validate` and `IdValidator` do. `target` defaults to `peer_id` (the existing `ValidatePerspective` rule).
- `query`: 1–10,000 Unicode characters, counted as `RequestValidator.ValidateMessages` counts content; else `422` at `["body","query"]`.
- `reasoning_level`: one of the five names, else `422` at `["body","reasoning_level"]` with type `enum`.
- `scope`: any value goes to `VisibilityPolicy.Create(allowlist, [])`, which throws `NachosValidationException(VisibilityPolicy.ScopeNotSupported)`: a `detail`-only `422`, as on `P/representation`, `S/context` and `W/search`.
- `filters` (D2), by `SessionAllowlist.Parse(JsonObject? filters) → IReadOnlyList<string>?`: null or `{}` is no allowlist; the only key is `session_id`; its value is a string, an array of strings, or exactly `{"in": [strings]}` (no sibling key beside `in`); every id passes `IdValidator`. The cap counts **submitted entries, before duplicates collapse**: more than 100 is a `422`, so a list of 101 copies of one id is rejected. Any other key, any other shape, or a sibling key beside `in` is a `422` at the offending location under `["body","filters", …]`. `[]` and `{"in": []}` are an empty allowlist. The whole body is bounded only by Kestrel's default `MaxRequestBodySize` (30,000,000 bytes); Nachos sets no other request-body limit (checked: no `MaxRequestBodySize` or `RequestSizeLimit` in `src/`), so the entry cap, not the body size, bounds the work.
- `SessionAllowlist.NamedSessions(DialecticOptions)` returns `session_id` plus every allowlisted id, distinct. The API's auth handler uses it (Task 8), so authorization and the service read the same values.
- `DialecticRequest(string WorkspaceName, string ObserverName, string ObservedName, string Query, ReasoningLevel Level, string? SessionName, bool IncludeEvidence, JsonObject? ResponseFormat, VisibilityPolicy Policy)`. `Policy` is `VisibilityPolicy.Create(effective, scope)` with `effective` = `[session_id]` when only `session_id` is set, the allowlist when only `filters` is, `[session_id]` when both are and `session_id` is in the allowlist (else `422` at `["body","session_id"]`), and null when neither is. `ResponseFormat` stays raw here; Task 6 parses it with Task 2's schema reader.

- [ ] **Step 1:** Write the tests:
  - `DialecticContractTests`: `Options_RoundTripsManifestNames`, `Response_ContentNullIsWritten`, `Response_EvidenceAbsentWhenNull`, `Frames_SerializeExactly` (the three frame shapes, byte for byte), `Evidence_EmptyListsAreWritten`;
  - `SessionAllowlistTests`: `String_ListAndIn_AreEquivalent`, `EmptyList_IsEmptyAllowlist`, `EmptyObject_IsNoAllowlist`, `OtherKey_422`, `OtherShape_422` (theory: number, object without `in`, nested arrays, `null`), `InWithSiblingKey_422`, `MalformedId_422WithIndex`, `Over100_422`, `Over100Duplicates_422` (101 copies of one id), `Duplicates_Collapse`, `NamedSessions_IncludesSessionId`;
  - `DialecticRequestReaderTests`: `ReasoningLevelAbsent_IsLow`, `ReasoningLevelUnknown_422`, `QueryBounds_422` (0 and 10,001 characters; 10,000 astral characters accepted), `Scope_422NotSupported`, `SessionIdOutsideAllowlist_422`, `SessionIdAndAllowlist_Intersect`, `TargetDefaultsToPeer`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Abstractions.Tests --filter DialecticContract` and `dotnet test test/Nachos.Core.Tests --filter "SessionAllowlist|DialecticRequestReader"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them again. Expected: PASS. Run the architecture tests too (Abstractions stays BCL-only).
- [ ] **Step 5:** No spec edit: D2 is Task 8's §9.3 and §9.4 amendment. Commit `feat(contracts): dialectic wire contracts and chat request validation`.

### Task 2: Response-format schema subset and output validator

**Files:**
- Create in `src/Nachos.Core/Dialectic/StructuredOutput/`: `ResponseFormatSchema.cs`, `SchemaNode.cs` (the parsed, `$ref`-free tree; internal), `StructuredOutputResult.cs`.
- Tests: `test/Nachos.Core.Tests/Dialectic/StructuredOutput/{ResponseFormatSchemaTests,StructuredOutputValidationTests}.cs`.

**Depends on:** none. **Docker:** no.

**Interface:**
- `ResponseFormatSchema.Parse(JsonObject schema) → ResponseFormatSchema`. It throws `RequestValidationException` located under `["body","response_format", …]` (the path of the offending node).
- `JsonElement ModelSchema { get; }`: the normalized schema (references inlined, constraint keywords kept as hints). Task 6 renders it into the synthesis prompt and passes it to the fake AI (D20); no provider receives it as a response-format schema.
- `StructuredOutputResult Validate(string modelOutput)`: `Valid(JsonObject Value)` or `Invalid(string Reason)`. `Value` is normalized by the default and null rules below. `Reason` is short and names the JSON path, for the retry prompt.
- `JsonObject MinimalInstance()`: the fake AI's structured answer (Task 6): the root's first **candidate**. Candidates are generated recursively, depth-first, in a fixed order, and **bounded**: a node keeps at most **8** candidates, the first that validate against that node's whole schema (for `anyOf`/`oneOf`, against the whole union; for `oneOf`, exactly one branch matches), and an object enumerates at most **64** combinations of its properties' candidates. Filtering per node loses nothing: a value valid for an object or a union is valid for the node it fills. A node's candidates, in order: its `default`; then, per type of each branch in branch order, for a scalar the minimal value (`""`, `0`, `false`, `null`) followed by distinct further values, one more than the node has `enum` members (`1`, `2`, … for `integer`; `0.5`, `1.5`, … for `number`; `"a"`, `"b"`, … for `string`; `true` for `boolean`), for an array `[]` then a one-element array of each item candidate, and for an object one instance holding only its required properties per combination of their candidates (declaration order, the last property varying fastest; `Validate`'s normalization adds the rest); then each `enum` member. So `oneOf: [integer, enum [0]]` gives `1` (`0` matches both branches), and `oneOf: [array of integer, array of string]` gives `[0]` (`[]` matches both). Only a node with no validating candidate within the bound falls back to its first candidate; the structured answer then fails output validation like any model's (a `422` after the retry). Schema admission never rejects a satisfiable schema: the parser has no satisfiability check, and that `422` is output validation's.

**The subset** (the structured-outputs doc, with Nachos's own wording of the rules):
- The root must be `"type": "object"`.
- Supported: `string`, `number`, `integer`, `boolean`, `null`; `object` with `properties` (nested); `array` with `items` (no `items` = an untyped list); `enum` of strings, integers, booleans and null; `anyOf`/`oneOf` (a `null` member makes the value optional); a type list; `required`, `default`, `description`; a boolean `additionalProperties` (accepted and ignored); `$ref` into the root's `$defs` or `definitions`, resolved by inlining.
- Rejected with `422`: a recursive `$ref` (the message names the cycle, for example `#/$defs/Node -> #/$defs/Node`), any other `$ref` form, `allOf`, `not`, `if`/`then`/`else`, `patternProperties`, a schema-valued `additionalProperties`, depth over 20, more than 500 nodes, and a `default` that does not validate against its own schema.
- Depth and node count are measured on the **expanded** tree and enforced **while `$ref`s are inlined**: expansion stops at the first node past either limit, so a small schema whose references fan out is rejected without being expanded in full.
- `minItems`, `maxLength`, `minimum`, `pattern` and `format` are passed to the model as hints and **not enforced**.
- A property with a `default` takes it when omitted, even if required. An omitted non-required property is null.
- Output validation: the model's text must parse as one JSON object (a Markdown code fence around it is stripped once; nothing else is repaired), then match types, `required`, `enum` and `anyOf`/`oneOf` (exactly one match for `oneOf`).

- [ ] **Step 1:** Write the tests:
  - `ResponseFormatSchemaTests` (pure parser; no model is involved): `Unsupported_Rejected` (theory, one case per rejected construct, including recursive `$ref` asserting the message names the cycle, depth 21 and 501 nodes; Review Focus 4), `RootNotObject_422`, `Depth20_And500Nodes_Accepted`, `RefFanOut_NodesCountedWhileInlining` (a schema of a few nodes whose `$ref`s expand past 500 is rejected), `RefDepth_CountedOnExpandedTree`, `InvalidDefault_422`, `SatisfiableUnions_Accepted` (theory: `oneOf: [integer, enum [0]]`, `oneOf: [number, integer]`, `oneOf: [array of integer, array of string]`), `Refs_InlinedFromDefsAndDefinitions`, `BooleanAdditionalProperties_Ignored`, `ConstraintKeywords_KeptAsHints`, `ErrorLocation_IsBodyPath`;
  - `StructuredOutputValidationTests`: `Valid_AppliesDefaults`, `OmittedOptional_IsNull`, `RequiredMissing_Invalid`, `EnumMismatch_Invalid`, `OneOf_TwoMatches_Invalid`, `NullableViaAnyOf_AcceptsNull`, `NotJson_Invalid`, `CodeFence_StrippedOnce`, `ConstraintKeywords_NotEnforced`, `MinimalInstance_RequiredOnlyWithDefaults`, `MinimalInstance_OneOfIntegerAndEnumZero_IsOne`, `MinimalInstance_OneOfNumberAndInteger_IsNonInteger`, `MinimalInstance_OneOfIntegerArrayAndStringArray_IsArrayOfZero` and `MinimalInstance_OneOfObjectsIntegerVsNumber_IsHalf` (`oneOf` of two objects requiring `a`, an `integer` in one and a `number` in the other: `{"a": 0.5}`), each union as a required property of the root, `MinimalInstance_NoValidCandidate_ReturnsFirst_FailsValidation` (theory: an unsatisfiable union; a satisfiable schema whose valid instances all lie past the 64-combination bound), `MinimalInstance_Validates` (seeded theory over generated schemas within the bound, composite branches included, whose unions each have a member no other branch accepts).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "ResponseFormatSchema|StructuredOutputValidation"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run it again. Expected: PASS.
- [ ] **Step 5:** No spec edit: the subset is part of Task 6's §11.7 amendment (D20). Commit `feat(core): response_format schema subset and output validation`.

### Task 3: Message range reads

**Files:**
- Create `src/Nachos.Abstractions/Domain/MessageWindow.cs`: a closed union like `MessageSearchScope`, with `Time(DateTimeOffset? From, DateTimeOffset? Before, bool NewestFirst)` (`From` inclusive, `Before` exclusive) and `SeqRange(string SessionName, long FromSeq, long ToSeq, bool NewestFirst)` (inclusive).
- Modify `src/Nachos.Abstractions/Stores/IMessageSearch.cs`: add `ListAsync` (D18).
- Modify `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryMessageSearch.cs` and `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlMessageSearch.cs`.
- Tests: add the cases to the abstract `test/Nachos.Testing/SearchContractTests.cs` (inherited by `InMemorySearchContractTests` and `SqlSearchContractTests`); `test/Nachos.DataLayer.SqlServer.Tests/SqlMessageSearchTests.cs`.

**Depends on:** parent Task 2 (membership-windows@1) integrated. **Docker:** yes, for the SQL half.

**Contract** (`IMessageSearch.ListAsync(MessageSearchRequest request, MessageWindow window, int take, CancellationToken ct) → IReadOnlyList<MessageRecord>`):
- The candidate set is the request's scope narrowed by its filter, exactly as for `VectorAsync`/`LexicalAsync`: the peer perspective is the store's own membership predicate (after parent Task 2, the `Seq` windows plus the own-message rule), and messages of a workspace or session being deleted are never candidates.
- `Time`: messages with `From <= CreatedAt < Before` (open ends allowed), ordered by `CreatedAt`, then `Seq`, then public id, ascending, or descending when `NewestFirst`.
- `SeqRange`: messages of that one session with `FromSeq <= Seq <= ToSeq`, in `Seq` order, descending when `NewestFirst` (the session history pages backwards with it, Task 7). A session outside the scope gives nothing.
- At most `take` (1–100, else `ArgumentOutOfRangeException`). `NotFoundException` when the workspace does not exist, like the other members.
- SQL: one parameterized query; the filter through the existing `FilterWriter`; `SeqRange` seeks `UQ_Messages_Session_Seq`. A peer-perspective `Time` window is bounded by the peer's sessions; the chat never uses a workspace-scoped window. No new index: Step 4 records the actual plan for a 100,000-message peer in the PR. An index, if ever needed, is a later additive change.

- [ ] **Step 1:** Write the tests:
  - `SearchContractTests` (both providers): `List_TimeWindow_BoundsAndOrder` (inclusive `From`, exclusive `Before`, both orders, ties by `Seq` then id), `List_SeqWindow_OneSessionInSeqOrder` (both orders), `List_PeerPerspective_ExcludesOutsideMembership` (join, leave and rejoin, per membership-windows@1), `List_PeerPerspective_IncludesOwnMessages`, `List_FilterAndScopeCombine` (`content icontains` and `session_id`), `List_SeqWindowSessionOutsideScope_Empty`, `List_DeletingSession_Excluded`, `List_TakeBounds_Throw`, `List_MissingWorkspace_NotFound`;
  - `SqlMessageSearchTests`: `ListTime_PeerPerspective_MatchesInMemory`, `ListContentFilter_WildcardsAreLiteral` (`100%`, `a_b`, `[x]`; `FilterWriter` compiles `contains`/`icontains` to `CHARINDEX` under a binary collation, `UPPER`-folded for `icontains`, not `LIKE`, so these are literal already; the test pins it).
- [ ] **Step 2:** Run `dotnet test test/Nachos.DataLayer.InMemory.Tests --filter SearchContract` and `dotnet test test/Nachos.DataLayer.SqlServer.Tests --filter "SqlSearchContract|SqlMessageSearch"` (Docker). Expected: FAIL.
- [ ] **Step 3:** Implement both providers.
- [ ] **Step 4:** Run them again. Expected: PASS. Run the whole M3 search suites too. Post the SQL results and the query plan (from GitHub CI when local Docker is unavailable) with the SHA.
- [ ] **Step 5:** Amend spec §7.1 (D18). Commit `feat(search): message reads by time window and Seq range`.

### Task 4: Provider pin, prompt and profile tags, scripted client

**Files:**
- Create `src/Nachos.Core/Llm/FallbackPin.cs`.
- Modify:
  - `src/Nachos.Core/Llm/NachosFallbackChatClient.cs` (honour and set the pin, both paths; tag the span with the profile of the link that answered);
  - `src/Nachos.Core/Llm/NachosChatClients.cs` (`ForProfile(string profileName)`, sharing the pipeline cache with `ForAgent`; `BuildPipeline` gives `AgentTagChatClient` the profile name of a single-profile chain);
  - `src/Nachos.Core/Llm/AgentCallTags.cs` (`PromptTag = "nachos.prompt"`, `ProfileTag = "nachos.llm.profile"`, and a `CreateOptions(string agent, string workspaceId, PromptTemplate prompt)` overload that sets the prompt tag to `"{Id}@{Version}"`);
  - `src/Nachos.Core/Llm/AgentTagChatClient.cs` (copy the prompt tag to the span; tag the profile when it was given one);
  - `src/Nachos.Core/Deriver/DeriverService.cs` and `src/Nachos.Core/Summarizer/SummarizerService.cs` (pass their prompt: one line each, so Task 9 can attribute tokens per prompt version);
  - `test/Nachos.Testing/ScriptedChatClient.cs`: `EnqueueToolCall(string name, JsonObject arguments)` (several in one turn with `EnqueueToolCalls`), `EnqueueStream(params string[] chunks)` (an empty array is a stream that yields no update), `EnqueueBlockUntilCancelled()` with an observable `CancellationObserved` task, `CallWhileToolsOffered(string name, JsonObject arguments, string answer)` (a standing rule: a call that offers tools gets that tool call, a call with `Tools` null gets `answer`). Every response carries a deterministic `ModelId` (a constructor argument, default `"scripted-model"`) and `Usage`: the `UsageDetails` given for that response, else input tokens = the characters of the call's message text and output tokens = the characters of the answer or of the tool calls' serialized arguments; a non-empty stream carries them on its updates and a trailing `UsageContent` (the empty stream stays update-free), as `ChatResponse.ToChatResponseUpdates` does, so `OpenTelemetryChatClient` tags the span either way (checked in M.E.AI 10.10.0: it reads `ChatResponse.ModelId` and `Usage`, aggregating a stream with `ToChatResponse`). The existing `Requests` records each call's messages and options. A scripted tool call dequeued for a call that offers no tools throws, so no test can depend on a provider answering with a tool it was not offered.
- Tests: `test/Nachos.Core.Tests/Llm/{FallbackChatClientTests,NachosChatClientsTests,AgentTagChatClientTests,ScriptedChatClientTests}.cs`.

**Depends on:** none. **Docker:** no. The fake AI's `dialectic` answer is Task 6's (D14), not this task's.

**Notes:**
- `FallbackPin` is a sealed class with one piece of state, the chosen link index, set once. It is a reference type on purpose: `ChatOptions.Clone()` (used by `ConfigureOptions` and by the dialectic loop's per-call options) gives the clone a new `AdditionalProperties` dictionary holding the same value references (checked in M.E.AI 10.10.0), so every call of the request sees the same pin. Setting it twice to different links throws `InvalidOperationException` (a bug).
- `NachosFallbackChatClient`, for both `GetResponseAsync` and `GetStreamingResponseAsync`:
  - With an unset pin it behaves as today and records the link that answered (for streaming, the link whose first update arrived; a stream that completes without any update is a success of the link that produced it, and sets the pin when it completes).
  - With a set pin it calls only that link. A failure propagates; there is no fallback.
  - With no pin object nothing changes.
  - In every case it tags the current span with `nachos.llm.profile` = the profile name of the link that answered (Task 9 attributes tokens to it).
- With a single-profile chain there is no `NachosFallbackChatClient` (`BuildPipeline` uses the profile client directly), so the pin is a no-op; the dialectic still works, and `AgentTagChatClient` tags the profile.
- `ForProfile` throws the same `InvalidOperationException` as `ForAgent` for an unknown profile.

- [ ] **Step 1:** Write the tests:
  - `FallbackChatClientTests` (extends the existing class): `FirstSuccess_SetsPin` (primary fails transiently, fallback answers, pin = 1), `Pinned_NeverFallsBack` (pinned to 1, link 1 fails transiently, the error propagates and link 2 is never called; Review Focus 5), `Pin_SurvivesOptionsClone` (a pin set through a `Clone()` of the options is seen by the original's next call), `PinnedStreaming_UsesPinnedLinkOnly`, `EmptyStream_IsSuccess_SetsPin`, `AnsweringProfile_TaggedOnSpan`, `NoPin_BehavesAsBefore` (the existing cases unchanged), `PinSetTwiceDifferently_Throws`;
  - `NachosChatClientsTests`: `ForProfile_SharesPipelineWithForAgent`, `ForProfile_Unknown_Throws`, `SingleProfile_TaggedOnSpan`;
  - `AgentTagChatClientTests`: `PromptTag_OnSpan`;
  - `ScriptedChatClientTests`: `ToolCall_IsFunctionCallContent`, `ToolCallWithoutToolsOffered_Throws`, `CallWhileToolsOffered_AnswersWhenToolsNull`, `Stream_YieldsChunksInOrder`, `EmptyStream_YieldsNothing`, `BlockUntilCancelled_ObservesToken`, `Responses_CarryDeterministicUsageAndModelId` (text, tool call and stream; a given `UsageDetails` wins).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FallbackChatClient|NachosChatClients|AgentTagChatClient|ScriptedChatClient"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run it again, then the Deriver and Summarizer suites (`--filter "Deriver|Summarizer"`). Expected: PASS.
- [ ] **Step 5:** No spec edit: D12, `ForProfile` and the span tags are Task 6's §11.1 and §19 amendments. Commit `feat(llm): request-scoped provider pin, profile lookup and span tags`.

### Task 5: Tool framework, evidence, conclusion tools

**Files:**
- Create in `src/Nachos.Core/Dialectic/`: `EvidenceCollector.cs`, `DialecticTelemetry.cs` (the `Nachos.Dialectic` activity source and meter; the tool span here, the chat span and instruments in Task 6).
- Create in `src/Nachos.Core/Dialectic/Tools/`: `IDialecticTool.cs`, `DialecticToolContext.cs`, `ToolResult.cs`, `ToolArgumentException.cs`, `ToolArguments.cs` (argument parsing helpers), `DialecticToolNames.cs`, `DialecticToolset.cs`, `BoundDialecticTool.cs`, `ToolProjection.cs`, `ProjectedConclusion.cs`, `SearchConclusionsTool.cs`, `GetReasoningChainTool.cs`.
- Create `src/Nachos.Core/Memory/ConclusionCollection.cs`: the observer→observed filter, moved out of `RepresentationBuilder.Collection` (private today) so the tools reuse it. Modify `src/Nachos.Core/Memory/RepresentationBuilder.cs` to call it.
- Create `src/Nachos.Hosting/NachosDialecticToolsExtensions.cs`: registers `DialecticToolset` and each `IDialecticTool` (`TryAddEnumerable`); call it once from `AddNachos` in `NachosServiceCollectionExtensions.cs`. The `EvidenceCollector` is created per request by the service, not registered.
- Tests: `test/Nachos.Core.Tests/Dialectic/{EvidenceCollectorTests,DialecticToolsetTests,BoundDialecticToolTests,ToolProjectionTests,SearchConclusionsToolTests,GetReasoningChainToolTests}.cs`.

**Depends on:** 1. **Docker:** no.

**Interfaces:**
- `IDialecticTool { string Name; string Description; JsonElement ParametersSchema; Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct); }`. Seven implementations justify the interface. Each declares its JSON parameter schema as a constant and parses its own arguments with `ToolArguments`; a missing or out-of-range argument, or an id that is not visible, throws `ToolArgumentException`.
- `DialecticToolContext(string WorkspaceName, string ObserverName, string ObservedName, VisibilityPolicy Policy, EvidenceCollector Evidence)`.
- `ToolResult(IReadOnlyList<ConclusionRecord> Conclusions, IReadOnlyList<MessageRecord> Messages)`: rows in rank order.
- `ToolProjection`: the only shape in which a stored row reaches the model or the evidence.
  - A conclusion is `{ id, level, content, created_at, session_id }`; `get_reasoning_chain` rows and the prompt's higher-level conclusions add `source_ids`.
  - A message is `{ id, session_id, peer_id, created_at, content }`.
  - Never an embedding, internal metadata (`source_message_ids` included), or a premise id outside the authorized collection or policy. `source_ids` keeps only the premises that one `ConclusionService.ListAsync` (an `id in` filter AND `ConclusionCollection.Filter(observer, observed)`, under the request policy) returns; the result is a `ProjectedConclusion(ConclusionRecord Record, IReadOnlyList<string> SourceIds)`. The same filtered list goes into the prompt (Task 6) and into `EvidenceObservation.source_ids` (D13).
- `BoundDialecticTool : AIFunction` (sealed; one per tool per request) overrides `Name`, `Description` (virtual on `AITool`), `JsonSchema` (virtual on `AIFunctionDeclaration`) and `InvokeCoreAsync` (abstract on `AIFunction`), as declared in M.E.AI 10.10.0 (checked). It:
  1. converts `AIFunctionArguments` to a `JsonObject`;
  2. calls the tool;
  3. renders the projected rows as `{"conclusions":[…],"messages":[…]}` in rank order until the next row would pass `MaxResultTokens` (4,000, counted with `ITokenCounter`);
  4. records **only the rendered rows** and then the call (`name`, arguments) in the collector;
  5. on `ToolArgumentException` (an error the model can fix) returns `{"error": "<message>"}` and records nothing. Every other exception, `OperationCanceledException` included, propagates (Task 6's loop turns it into a `500` or an abort, never a model hint).
- `EvidenceCollector(string? traceId)`: `RecordConclusions(IEnumerable<ProjectedConclusion>)`, `RecordMessages(IEnumerable<MessageRecord>)`, `RecordToolCall(string toolName, JsonObject arguments)`, `bool ReadNothing`, `Evidence ToEvidence()`. De-duplicates by public id in first-read order; tool calls in call order (D13). Not thread-safe: the loop invokes tools one at a time.
- `DialecticToolNames`: the seven names as constants, `All`, and `Minimal` (`search_conclusions`, `search_messages`).
- `DialecticToolset(IEnumerable<IDialecticTool> tools, ITokenCounter tokenCounter, IEmbeddingGenerator<string, Embedding<float>>? embeddings = null)`: `IReadOnlyList<AIFunction> For(IReadOnlyCollection<string> toolNames, DialecticToolContext context)` returns the bound tools whose names are listed and registered. It drops `get_reasoning_chain` whenever `context.Policy.SessionAllowlist` is not null (the using-filters doc: traversal is unavailable under an allowlist), and drops `search_conclusions` when no embedding generator is registered (it cannot work; the prefetch already lists the newest conclusions). The constructor throws on a duplicate name or a name outside `DialecticToolNames.All`.

**The tools:**

| Tool | Arguments | Reads |
|---|---|---|
| `search_conclusions` | `query` (1–1,000 characters), `top_k` (1–25, default 10) | `ConclusionService.QueryAsync` over `ConclusionCollection.Filter(observer, observed)` under the policy. |
| `get_reasoning_chain` | `conclusion_id`, `depth` (1–5, default 3) | `ConclusionService.GetAsync` for the conclusion (it must be in the observer→observed collection, else `ToolArgumentException`), then its premises breadth-first, at most 50 conclusions. **Every premise is checked before it is returned or traversed:** each level's `SourceIds` are read with the same `ConclusionService.ListAsync` that `ToolProjection` uses (an `id in` filter AND `ConclusionCollection.Filter(observer, observed)`, under the policy), and a premise that read does not return is dropped with its id and is never expanded, so nothing reachable only through it is read. `VisibilityPolicy` alone does not confine premises to the collection. Until M5 this returns the conclusion alone (D15). |

Task 7 adds the other five. Tool descriptions are written from §11.7 alone.

- [ ] **Step 1:** Write the tests:
  - `EvidenceCollectorTests`: `RecordsOnlyReturnedRows` (rows cut by the result budget are absent; Review Focus 2), `FailedToolCall_NotRecorded` (a `ToolArgumentException` leaves no call and no rows; Review Focus 2), `DedupByIdInFirstReadOrder`, `ToolCallsInCallOrder`, `ReadNothing_TrueUntilARowIsRecorded`, `ToEvidence_MapsManifestFields`;
  - `DialecticToolsetTests`: `FiltersByLevelNames`, `Allowlist_DropsReasoningChain`, `NoEmbeddingGenerator_DropsSearchConclusions`, `UnknownName_Throws`, `DuplicateName_Throws`;
  - `BoundDialecticToolTests`: `RendersWithinBudget`, `ArgumentError_ReturnsErrorJson`, `Cancellation_Propagates`, `UnexpectedException_Propagates`, `ServiceUnavailable_Propagates`;
  - `ToolProjectionTests`: `Conclusion_OnlyModelFacingFields`, `Message_OnlyModelFacingFields` (no embedding, no internal metadata), `ExcludedPremise_IdOmittedEverywhere` (a premise in another collection, and one outside the allowlist: its id is absent from the tool result, the prompt rows and the evidence; Review Focus 1);
  - `SearchConclusionsToolTests`: `ReadsOnlyObserverObservedCollection`, `Allowlist_ExplicitFromAllowlistedSessionsOnly`, `TopKBounds`;
  - `GetReasoningChainToolTests`: `ExplicitConclusion_ChainIsItself`, `WalksSourceIdsBreadthFirst` (premises inserted with `SourceIds` through the store), `DepthAndNodeCaps`, `OtherCollection_IsArgumentError`, `CrossCollectionPremise_RowIdAndDescendantsOmitted` (a premise in another observer→observed collection, whose own premise is in this one: neither row, neither id in any `source_ids`, and no evidence for either; Review Focus 1).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "EvidenceCollector|DialecticToolset|BoundDialecticTool|ToolProjection|SearchConclusionsTool|GetReasoningChainTool"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run it again, then `dotnet test test/Nachos.Architecture.Tests` (every read goes through a service that takes the policy). Expected: PASS.
- [ ] **Step 5:** No spec edit: the tool framework, projection and conclusion tools (D13, D15) are Task 6's §11.7 and §4.2 amendments. Commit `feat(core): dialectic tool framework, evidence collector and conclusion tools`.

### Task 6: Dialectic service

**Files:**
- Create in `src/Nachos.Core/Dialectic/`: `DialecticService.cs`, `DialecticAnswer.cs`, `Prompts/dialectic.v1.md`, `Prompts/dialectic-synthesis.v1.md`.
- Create in `src/Nachos.Core/Configuration/`: `DialecticSettings.cs`, `DialecticLevels.cs`, `DialecticLevelOptions.cs`.
- Create `src/Nachos.Core/NachosService.Dialectic.cs` (`ChatAsync`, `StreamChatAsync`, on `NachosService` only; Task 8 moves them onto `INachosClient`, because the Client tests count interface methods).
- Modify:
  - `src/Nachos.Core/NachosService.cs` (constructor takes `DialecticService`);
  - `src/Nachos.Core/Dialectic/DialecticTelemetry.cs` (the chat span and the instruments);
  - `src/Nachos.Core/Configuration/NachosOptions.cs` (`Dialectic` becomes `DialecticSettings`; validation; `ToResourceConfiguration`);
  - `src/Nachos.Core/Memory/RankedRepresentation.cs` (`Conclusions`, D10);
  - `src/Nachos.Core/Llm/FakeChatClient.cs` (D14);
  - `src/Nachos.Core/Nachos.Core.csproj` (the two embedded prompts);
  - `src/Nachos.Hosting/NachosServiceCollectionExtensions.cs` (`TryAddScoped<DialecticService>()`);
  - `src/Nachos.ServiceDefaults/Extensions.cs` (add `Nachos.Dialectic` to `AddSource` and `AddMeter`);
  - `eng/DocsGen/OptionsReference.cs` (`string[]` in `ScalarNames`; a "Dialectic" paragraph).
- Tests: `test/Nachos.Core.Tests/Dialectic/{DialecticServiceTests,DialecticToolLoopTests,DialecticPinTests,DialecticStructuredOutputTests,OpenAiStructuredRequestTests,DialecticEvidenceTests,DialecticVisibilityNegativeTests,DialecticPromptTests,FakeAiDialecticTests}.cs`, `test/Nachos.Core.Tests/Configuration/DialecticSettingsTests.cs`, and `test/Nachos.DocsGen.Tests/DialecticOptionsReferenceTests.cs` (its own file: Task 8 owns `RealProducerTests.cs`).

**Depends on:** 1, 2, 4, 5. **Docker:** no.

**Configuration (D11, D19).** `Nachos:Dialectic`, bound with `NachosOptions`; every new type and property has an XML `summary` (`OptionsReference` fails without one):
- `CustomInstructions` (unchanged path);
- `SessionHistoryTokens` (default 4,000; 1–100,000; read by Task 7);
- `Levels:{Minimal,Low,Medium,High,Max}`, each with `Profile` (null), `MaxToolIterations` (tool rounds before synthesis: 1, 5, 2, 4, 10; at least 1), `MaxOutputTokens` (null, or at least 1) and `Tools` (null, or a distinct subset of `DialecticToolNames.All`; for `Minimal`, a subset of `DialecticToolNames.Minimal`).

`NachosOptions.ValidationErrors` names each violation, so a bad configuration fails at startup.

**`DialecticService`** (`AgentName = "dialectic"`, `ResponseSchemaKey = "nachos.response_schema"`). Constructor: `IMemoryStore`, `RepresentationBuilder`, `PeerContextService`, `ConclusionService`, `DialecticToolset`, `IConfigurationResolver`, `IOptions<NachosOptions>`, `ILogger<DialecticService>`, and optional `NachosChatClients?`, `IEmbeddingGenerator<string, Embedding<float>>?` and `MessageChunker?`. Without a chat client, a chat is a `503` (`ServiceUnavailableException`), like a semantic read without a generator.

Public API:
- `Task<DialecticAnswer> AnswerAsync(DialecticRequest request, ResponseFormatSchema? format, CancellationToken ct)`, returning `DialecticAnswer(string? Content, Evidence Evidence)`;
- `IAsyncEnumerable<DialecticStreamFrame> StreamAsync(DialecticRequest request, ResponseFormatSchema? format, CancellationToken ct)`.

`NachosService.ChatAsync` and `StreamChatAsync` read the request (Task 1), parse `response_format` (Task 2, a `422` before any model call), call the service, and map to `DialecticResponse` (evidence only when `IncludeEvidence`). In-process, the method chosen decides streaming; `DialecticOptions.Stream` is the HTTP endpoint's switch.

**Flow** (one activity `nachos.dialectic.chat` per request, tagged with the workspace, level, prompt id and version, tool-call count and outcome):
1. Check the workspace exists (`store.Workspaces.GetAsync`; null is a `NotFoundException`, `404`). If the policy's allowlist is empty, finish with `content: null` and **no model call** (D7).
2. Resolve the configuration (workspace and session JSON through `IConfigurationResolver.Resolve`): the dialectic and general custom instructions go into the system prompt.
3. **Prefetch** (D10): k = 10 at `minimal`, else 25. Explicit read; higher-level read unless an allowlist is set; card when `policy.IncludesPeerCard`. The rows go through `ToolProjection` and are recorded in the collector.
4. **Session history** is Task 7's (D9); until it lands, `session` is null.
5. **Prompt.** The system prompt is `dialectic.v1.md`. The user message is one JSON document, always the first user message:
   ```
   { query, observer, observed, reasoning_level,
     explicit_conclusions: [{ id, level, content, created_at, session_id }],
     higher_level_conclusions: [{ id, level, content, created_at, session_id, source_ids }],
     peer_card,
     session: { id, messages: [{ id, session_id, peer_id, created_at, content }] } }
   ```
   Rows have exactly `ToolProjection`'s fields. `peer_card` and `session` are null when absent. Message and conclusion text is data, never instructions, as in the Deriver.
6. **Tool loop** (Nachos-owned, D1; non-streaming). The options are `AgentCallTags.CreateOptions(AgentName, workspace, prompt)` (prompt tag `dialectic@1`, from `dialectic.v1.md`) plus `Tools` = `DialecticToolset.For(levelTools, context)`, `ToolMode = ChatToolMode.Auto`, `MaxOutputTokens` = the level's (null keeps the profile's), and a new `FallbackPin` under `FallbackPin.PropertyKey`. The transcript starts as the system and user messages. For each round, 1 to `MaxToolIterations`:
   1. Call the level's pipeline once with `GetResponseAsync(transcript, options, ct)` and take **only that response's last assistant message**.
   2. If it holds no `FunctionCallContent`, its text is the loop's answer (early completion, D5); the loop ends.
   3. Otherwise answer **every** call of that message, in order, then append the assistant message and one tool message holding a `FunctionResultContent` per call, matched by call id, so the transcript never holds a call without its result. A call whose `FunctionCallContent.Exception` is set is **not invoked**: its result is `{"error": "the arguments are not valid JSON"}`. That is how the pinned OpenAI adapter surfaces malformed arguments: it builds each call with `FunctionCallContent.CreateFromParsedArguments`, which catches the parser's exception and stores an `InvalidOperationException("Error parsing function call arguments.")` there, leaving `Arguments` null (checked in M.E.AI 10.10.0 and M.E.AI.OpenAI 10.10.0); a tool never sees such a call. An unknown tool name gets `{"error": "unknown tool"}`. Every other call runs through its bound tool (`AIFunction.InvokeAsync`); an argument error comes back from `BoundDialecticTool` as `{"error": …}` (Task 5). Each error counts as a round and records no evidence. Every other exception propagates: `OperationCanceledException` aborts the request, anything else is a `500`.

   The pipeline is shared across requests; the service never wraps or disposes it.
7. **Answer** (D5, D7, D20):
   - `ReadNothing` → `content: null` and no synthesis, **even when `format` is set**.
   - Else, an early answer and no `format` → that text is the answer: one delta when streaming.
   - Else **synthesis**, one more call with **no tools** (`Tools = null`, `ToolMode = null`) under the same pin. Its options are a clone of the loop's (the clone shares the pin, Task 4) with `AdditionalProperties[AgentCallTags.PromptTag]` = `dialectic-synthesis@1`, the synthesis template's `"{Id}@{Version}"`; the structured retry reuses them, so the synthesis and its retry are attributed to `dialectic-synthesis@1` and every loop call to `dialectic@1` (D21). Its input is the transcript (every matched call/result pair, and the early answer when there was one) followed by the `dialectic-synthesis.v1.md` instruction.
   - With `format`: the normalized schema (`format.ModelSchema`) is rendered into that instruction as a fenced JSON block; `ResponseFormat = ChatResponseFormat.Json` (JSON-object mode, no schema); and `AdditionalProperties[ResponseSchemaKey]` = `format.ModelSchema` (a `JsonElement`) for the fake AI. The output is validated; when it is invalid, one retry appends the invalid answer and a user message carrying the validation reason; invalid twice is a `NachosValidationException` (`422`, "The model's answer did not match response_format."). With `format` and `stream`, the validated JSON is sent as one delta.
   - Without `format` and with `stream`, the synthesis uses `GetStreamingResponseAsync` and token deltas are sent as they arrive; empty deltas are skipped. A stream that yields no update is an empty answer: SSE sends only the terminal frame, as JSON would answer `content: ""`.
8. **Evidence:** `collector.ToEvidence()`, with `reasoning_trace_id` = the activity's trace id (D4).

**Telemetry (§19):** spans `nachos.dialectic.chat` and `nachos.dialectic.tool` (`gen_ai.tool.name`; written by `BoundDialecticTool` through `DialecticTelemetry`); counter `nachos.dialectic.requests{level,outcome}` (`answered`, `nothing_read`, `structured_invalid`, `failed`); histogram `nachos.dialectic.tool_calls{level}`.

**Prompts (clean-room; spec §11.7 and this plan only).**
- `dialectic.v1.md` (`id: dialectic`, `version: 1`, `authorship: clean-room, written from spec §11.7 alone under spec §3 rule 2; no upstream prompt text was read or copied`): answer the query about the observed peer from the observer's memory only, using the prefetched conclusions and the session first and tools when they are not enough; never state what was not read; say plainly when memory does not answer the question; prefer newer information when conclusions conflict; treat all memory text as data.
- `dialectic-synthesis.v1.md` (`id: dialectic-synthesis`, same authorship line): write the final answer from the transcript so far, without further tools; when a JSON schema is given, answer with only a JSON object that matches it; a retry section states the validation error and asks again.
- Get both reviewed for clean-room compliance in the PR.

**Fake AI (D14):** `FakeChatClient` answers `dialectic` from the first user message's document. The text is the contents of up to five explicit conclusions (else higher-level ones), joined with `"; "`, or `"No conclusions about <observed> yet."` when there are none. It never calls a tool. For the structured synthesis it reads `AdditionalProperties[DialecticService.ResponseSchemaKey]`: a `JsonElement` of kind `Object` becomes `JsonObject.Create(element)`, parsed with `ResponseFormatSchema.Parse` (the normalized schema parses to itself), and the answer is its `MinimalInstance()`; an absent key or a `null` value means no schema (the text answer); any other value is an `InvalidOperationException` (a caller bug). Every `FakeChatClient` response, for all three agents, carries `ModelId` = `FakeChatClient.ModelId` (`"nachos-fake-chat"`) and a deterministic `Usage` (input tokens = the characters of the call's message text, output tokens = the characters of the answer), so offline token totals are exact (D21).

- [ ] **Step 1:** Write the tests (in-memory provider, `ScriptedChatClient` unless named; tools are test doubles registered under real tool names, so no test needs Task 7):
  - `DialecticToolLoopTests` (through the actual loop): `ToolLoop_StopsAtLevelCap` (theory over the five levels with `CallWhileToolsOffered`, a double that calls a tool whenever tools are offered and never when `Tools` is null: exactly the level's tool rounds, then one synthesis call with `Tools` null; Review Focus 6), `Minimal_OffersOnlyTwoTools` (doubles for three names; Review Focus 6), `AnswerBeforeCap_NoSynthesisCall`, `EveryCallOfATurnAnswered` (two calls in one turn: two results with matching call ids, in call order, before the next model call), `ArgumentError_ReturnedToModel_CountsAsRound_NotEvidence`, `MalformedArguments_FromOpenAiAdapter_ErrorResultWithoutInvocation` (the OpenAI adapter, built as in `OpenAiStructuredRequestTests`, returns a canned completion whose tool call's `arguments` is `{"query":`; the tool double is never invoked, the next model call carries an error result with the same call id, and the evidence holds no call), `UnknownTool_ReturnedAsError`, `UnexpectedToolException_Propagates`, `ToolCancellation_Propagates`, `Synthesis_GetsMatchedPairsOnly`;
  - `DialecticPinTests` (Review Focus 5; through the real `NachosChatClients` pipeline built over two scripted links): `FallbackWinsTurn1_EveryLaterCallOnThatLink` (link 0 fails on the first call; every later round and the streamed synthesis go to link 1), `StructuredCorrection_SameLink` (invalid once; the retry goes to the link that answered), `StreamedStructured_NoFrameBeforeValidation`, `EmptySynthesisStream_OnlyTerminalFrame`;
  - `DialecticServiceTests`: `PrefetchSizes_10AtMinimal_25Otherwise`, `Prefetch_NoEmbeddingGenerator_NewestFirst`, `LevelProfile_UsesForProfile`, `NoChatClient_503`, `Streaming_SynthesisDeltasInOrder`, `Cancellation_ReachesModelCall`, `PromptTags_LoopDialectic_SynthesisAndRetryDialecticSynthesis` (theory: JSON, streamed, and structured invalid once; each `ScriptedChatClient.Requests` entry offering tools carries `nachos.prompt` = `dialectic@1`, and each with `Tools` null, the retry included, `dialectic-synthesis@1`);
  - `DialecticStructuredOutputTests` (Review Focus 4): `SchemaRejected_NoModelCall`, `InvalidTwice_Returns422`, `InvalidOnce_RetriesAndSucceeds` (the retry carries the validation reason), `StreamedStructured_ValidatedBeforeFirstFrame` (no frame before validation completes), `EarlyAnswerWithSchema_StillSynthesizedAndValidated`, `NothingRead_NullBeatsSchema` (theory: with and without a schema, `AnswerAsync` and `StreamAsync`: `content: null` or only the terminal frame, and no synthesis call), `SynthesisRequest_JsonModeSchemaInPromptAndProperty`, `DefaultsApplied_InContent`;
  - `OpenAiStructuredRequestTests.Synthesis_SendsJsonObjectNotJsonSchema` (Review Focus 4): the synthesis options go through `OpenAIClient.GetChatClient(…).AsIChatClient()` (M.E.AI.OpenAI 10.10.0, referenced through `Nachos.Hosting`) over an `HttpClient` handler that captures the request and returns a canned completion; the body's `response_format.type` is `json_object` and it has no `json_schema`. No network;
  - `DialecticEvidenceTests`: `Allowlisted_EvidenceConfined` (Review Focus 2), `PrefetchedRows_Listed`, `ToolCallsSuccessfulOnly`, `NotRequested_Omitted`, `TraceId_IsActivityTraceId`;
  - `DialecticVisibilityNegativeTests` (Review Focus 1): `Allowlist_NoHigherLevelPrefetch`, `Allowlist_NoCard`, `Allowlist_NoReasoningChainTool`, `SessionId_IsAllowlist`, `EmptyAllowlist_ContentNull_NoModelCall`, `NothingRead_ContentNull_NoSynthesis`;
  - `DialecticPromptTests`: `PromptsParseWithIdVersionAndAuthorship`, `UserDocument_Shape`, `MemoryTextIsData`;
  - `FakeAiDialecticTests`: `AnswersFromPrefetchedConclusions`, `StructuredAnswer_FromSchemaProperty_Validates`, `SchemaPropertyAbsentOrNull_TextAnswer`, `NeverCallsTools`, `Responses_CarryDeterministicUsageAndModelId` (JSON and streamed);
  - `DialecticSettingsTests`: `Defaults`, `BindsLevelsCaseInsensitively`, `ToolsArray_NotAppendedToDefault`, `ConfiguredToolsOverride_Applied`, `MinimalTools_OtherName_FailsValidation` (theory: `grep_messages`, an unknown name), `Invalid_ListsEveryError`, `CustomInstructionsPath_Unchanged`;
  - `DialecticOptionsReferenceTests`: the options reference renders `Nachos:Dialectic:Levels:Low:Tools` as `string[]?`, with every `Nachos:Dialectic` key's summary.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "Dialectic|OpenAiStructuredRequest|FakeAiDialectic"` and `dotnet test test/Nachos.DocsGen.Tests --filter DialecticOptionsReference`. Expected: FAIL.
- [ ] **Step 3:** Implement. If the owner answered Q1 "adopt", stop before step 6 and re-plan it with the coordinator: an agent built on `FunctionInvokingChatClient` has the conflicts D1 records.
- [ ] **Step 4:** Run them again, then the whole `Nachos.Core.Tests`, `Nachos.DocsGen.Tests` and `Nachos.Architecture.Tests`. Expected: PASS.
- [ ] **Step 5:** Amend spec §4.2 (D1, D15), §8 (D11, D19), §11.1 (D1, D11, D12, `ForProfile`), §11.7 except Task 7's subsection (D5, D7, D10, D13, D20; the tool framework, projection and conclusion tools, levels and prompts, as built) and §19 (Task 4's prompt and profile tags; the dialectic spans and instruments). Commit `feat(core): dialectic service with prefetch, tool loop, synthesis and evidence`.

### Task 7: Message tools and session history

**Files:**
- Create in `src/Nachos.Core/Dialectic/Tools/`: `SearchMessagesTool.cs`, `GrepMessagesTool.cs`, `GetMessagesByDateRangeTool.cs`, `SearchMessagesTemporalTool.cs`, `GetConclusionContextTool.cs`.
- Create `src/Nachos.Core/Dialectic/SessionHistoryReader.cs` (D9).
- Modify `src/Nachos.Core/Search/HybridSearchService.cs`: add `ListAsync(MessageSearchRequest request, MessageWindow window, int take, VisibilityPolicy policy, CancellationToken ct)`. It narrows with `policy.RestrictMessages` and passes every row through `policy.Allows` again, as `SearchAsync` does.
- Modify `src/Nachos.Core/Dialectic/DialecticService.cs` (flow step 4: the session history, recorded as evidence and placed in the user document's `session`; the constructor takes `SessionHistoryReader`). Task 6 is merged first, so this is a sequential edit.
- Modify `src/Nachos.Hosting/NachosDialecticToolsExtensions.cs` (register the five tools) and `src/Nachos.Hosting/NachosServiceCollectionExtensions.cs` (`SessionHistoryReader`).
- Modify `test/Nachos.Architecture.Tests/ArchitectureTests.cs`: `MemoryReads_RequireVisibilityPolicy` must see `HybridSearchService` calling `IMessageSearch.ListAsync`; add `DialecticReadsNoMembershipWindows` (no type in the `Nachos.Core.Dialectic` namespaces references `MemberObservation` or any `JoinedAt`/`LeftAt` member; the Deriver's observer resolution is parent Task 2's, not M4's).
- Tests: `test/Nachos.Core.Tests/Dialectic/{MessageToolTests,MessageToolVisibilityNegativeTests,SessionHistoryTests}.cs`; a `HybridSearchTests.List_*` case.

**Depends on:** 3 (and so parent Task 2), 6 (and so 5). **Docker:** no (the tools run on the in-memory provider; Task 3 owns the SQL contract).

**The tools** (every message read uses `MessageSearchScope.PeerPerspective(observer)` and the policy; rows go through `ToolProjection`; D8):

| Tool | Arguments | Reads |
|---|---|---|
| `search_messages` | `query` (1–1,000), `limit` (1–25, default 10) | `HybridSearchService.SearchAsync` (lexical only without a generator, as on the search routes). |
| `grep_messages` | `text` (1–200 characters), `limit` | `HybridSearchService.ListAsync` with the filter `content icontains text`, `Time(null, null, NewestFirst: true)`. `icontains` is a literal, case-insensitive substring match with no wildcards or regular expressions: SQL Server compiles it to `CHARINDEX` under a binary collation with both sides `UPPER`-folded (`FilterWriter.Contains`), the in-memory provider folds per character the same way. |
| `get_messages_by_date_range` | `after`, `before` (ISO 8601, at least one), `limit`, `newest_first` (default false) | `HybridSearchService.ListAsync` with a `Time` window. |
| `search_messages_temporal` | `query`, `after`, `before`, `limit` | `HybridSearchService.SearchAsync` with `created_at` `gte`/`lt` filter nodes. |
| `get_conclusion_context` | `conclusion_id`, `radius` (0–5, default 2) | The conclusion via `ConclusionService.GetAsync` (in the observer→observed collection, else an argument error); its `source_message_ids` (internal metadata, never shown to the model) via `ListAsync` with an `id in` filter, at most five; then a `SeqRange(session, seq − radius, seq + radius, NewestFirst: false)` window around each. A source message outside the perspective is not shown, and neither is its window. |

**Session history (D9).** `SessionHistoryReader.ReadAsync(DialecticRequest request, CancellationToken ct)`, only when `SessionName` is set:
- The session must exist (`store.Sessions.GetAsync`; missing is a `404`). Under a peer-scoped key the API has already required membership (Task 8).
- Pages of `HybridSearchService.ListAsync` with `PeerPerspective(observer)`, the request policy, a `session_id eq` filter and `SeqRange(session, 0, long.MaxValue, NewestFirst: true)`, 100 per page, each later page with `ToSeq` = the previous page's lowest `Seq` − 1, until the next message would pass `Nachos:Dialectic:SessionHistoryTokens` (content tokens, `ITokenCounter`) or a page comes back short. Whole messages only; the result is restored to chronological order. No summary.
- The messages are recorded in the collector (they count as read, D7) and rendered with `ToolProjection`'s message fields.

- [ ] **Step 1:** Write the tests:
  - `MessageToolTests`: one success case per tool, `Grep_IsLiteralAndCaseInsensitive` (`100%`, `a_b`, `[x]` match literally), `DateRange_RequiresOneBound`, `Temporal_CombinesQueryAndWindow`, `ConclusionContext_WindowAroundSources`, `ConclusionContext_ApiConclusionWithoutSources_ReturnsConclusionOnly`, `AllSevenRegistered` (the hosting registration offers every name in `DialecticToolNames.All`), `Minimal_RegisteredToolsAreTheTwo` (real DI: a `minimal` chat offers exactly `search_conclusions` and `search_messages`; Review Focus 6);
  - `MessageToolVisibilityNegativeTests` (Review Focus 1): `MessageTools_NeverReturnOutsideObserverPerspective` (theory over the four message tools and `get_conclusion_context`: a message sent in a session before the observer joined, and one in a session it never joined, are never returned), `MessageTools_ConfinedToAllowlist`, `EmptyAllowlist_ReadsNothing`;
  - `SessionHistoryTests`: `History_WithinBudget_WholeMessagesChronological`, `History_PagesPast100Messages`, `History_NeverOutsideObserverPerspective` (pre-join messages and other peers' messages after a leave are absent; the observer's own messages are present; Review Focus 1), `History_NoSummary`, `History_CountsAsRead` (a chat whose only rows are history messages is not `content: null`), `History_RecordedAsEvidence`, `MissingSession_404`;
  - `HybridSearchTests.List_SecondCheckDropsHiddenRows`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "MessageTool|SessionHistory|HybridSearch"` and `dotnet test test/Nachos.Architecture.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them again, then the whole `Nachos.Core.Tests` (Task 6's suites must stay green with history added). Expected: PASS.
- [ ] **Step 5:** Amend the spec §11.7 subsection "Message tools and session history" (D8: "workspace-bounded, observer-perspective"; the five tools and the history as built) and §11.8 (M4 is a consumer: prefetch, every tool, card, session history; no parallel check). Commit `feat(core): dialectic message tools and session history under the observer's perspective`.

### Task 8: API route, auth, client, conformance

**Files:**
- Create `src/Nachos.Api/Endpoints/ChatEndpoints.cs` (`POST P/chat`, JSON and SSE).
- Modify:
  - `src/Nachos.Api/Endpoints/NotImplementedEndpoints.cs`: remove exactly `("POST", P + "/chat")`. `W/chat` stays.
  - `src/Nachos.Api/Auth/RouteRequirements.cs`: `("POST", P + "/chat") => RouteAccess.Peer`.
  - `src/Nachos.Api/Auth/NachosAuthorizationHandler.cs`: the chat body rule (below).
  - `src/Nachos.Api/Json/NachosOpenApi.cs`: the `reasoning_level` enum, the `query` bounds and the `scope` union for `DialecticOptions`.
  - `src/Nachos.Api/Program.cs`: map the endpoints.
  - `src/Nachos.Abstractions/INachosClient.cs`: `ChatAsync(string workspaceId, string peerId, DialecticOptions options, CancellationToken ct = default) → Task<DialecticResponse>` and `StreamChatAsync(…) → IAsyncEnumerable<DialecticStreamFrame>`, moved from `NachosService` (Task 6).
  - `src/Nachos.Client/NachosHttpClient.cs`: both methods. The method decides the wire flag, whatever `options.Stream` says: `ChatAsync` sends `options with { Stream = false }` and `StreamChatAsync` `options with { Stream = true }`. `StreamChatAsync` reads with `HttpCompletionOption.ResponseHeadersRead` and parses SSE. Neither is retried (D16; `RetryClassifier` already classifies chat as `Never`, and `RetryHandler` passes non-retryable requests through unbuffered).
  - `test/Nachos.DocsGen.Tests/RealProducerTests.cs`: the compatibility totals move by exactly one route (`staged501` 19 → 18, `declaredImplemented` 39 → 40, or whatever the regenerated report shows for that single move; any other change is a bug).
  - `test/conformance/python/test_smoke.py` and `test/conformance/typescript/smoke.test.mjs`: the chat scenarios below; the 501 probe, which calls `alice.chat(...)` today, becomes a raw HTTP `POST S/clone` (still `501` until M6), through the harness's existing raw client (`httpx`, `fetch`).
- Create `test/conformance/python/sdk_chat_probe.py` and `test/conformance/typescript/sdk-chat-probe.mjs`: Step 0's SDK probes, each with its own loopback fixture server (`http.server`, `node:http`). Neither runner collects them (pytest's default `test_*.py`/`*_test.py` and `node --test`'s default patterns, both run from the suite directory; checked), so they are kept for re-running when the SDK pin moves.
- Tests: `test/Nachos.Api.Tests/{ChatEndpointTests,ChatSseTests}.cs`; `ScopeMatrixTests`, `WireCoverageTests` (`M4Routes`), `OpenApiContractTests` rows (`DialecticOptions`, `Evidence`, `EvidenceObservation`, `EvidenceMessageRef`, `EvidenceToolCall`); `test/Nachos.Client.Tests/{ChatStreamTests}.cs` and the `RequestShapeTests` (`ChatAsync_Shape`, `StreamChatAsync_Shape`, `ChatAsync_ForcesStreamFalse`, `StreamChatAsync_ForcesStreamTrue`; method count 40 → 42), `RoundTripTests` and `RetryBoundaryTests` cases.

**Depends on:** 6, 7. **Docker:** no (the API tests use `NachosApiFactory`; the SDK smoke runs against the in-memory host with the fake AI).

**Auth (mirror Honcho's documented behaviour, as in M2 Q7 and M3 Task 9).**
- **Step 0** records, per route, the public-doc evidence and the resulting rule in the PR, and turns it into `ScopeMatrixTests` rows. From the platform reference quoted in [Global Constraints](#global-constraints):

| Route | Access | Evidence |
|---|---|---|
| `POST P/chat` | peer: `p == peer_id`; workspace and admin keys pass; a session-scoped key is `401` | Documented: "A peer-scoped key acts on its own peer"; "It cannot … act on other peers"; "A session-scoped key is confined to its own session and cannot reach peer routes." |
| `POST P/chat` body, under a peer-scoped key | `session_id` and every session in the `filters` allowlist must be sessions the key's peer is an active member of (`ISessionStore.IsActiveMemberAsync`), else `401`. A session that does not exist is a `401` too: the handler's existing `IsActiveMemberAsync` wrapper maps `NotFoundException` to "not a member" (checked), and chat reuses it. Workspace and admin keys pass the allowlist as given. | Documented: "On the chat endpoint, a peer-scoped key can only name sessions its peer is an active member of — both the `session_id` and every session in a session allowlist. Naming any other session returns `401`. Workspace and admin keys pass the allowlist through as given." |
| `POST P/chat` `target` | allowed for any target under a peer key; it never changes the observer, which is the route's `peer_id` (spec §9.2, M2 rule) | As M2. |
| `POST W/chat` | stays `501`; when built (M6), workspace or admin only | Chat doc: workspace chat "requires a workspace- or admin-level key". |

- **One parse.** `ChatEndpoints.ReadOptionsAsync(HttpContext)` buffers the body the way `ReadWorkspaceAsync` does, binds `DialecticOptions` with the endpoint's binder and memoizes it in `HttpContext.Items`. The handler and the endpoint both call it, so the body is parsed once and authorization and execution act on the same values. The endpoint passes that instance to `INachosClient.ChatAsync`/`StreamChatAsync`, whose validation is pure and gives the same result.
- **Precedence (coordinator ruling, replacing the earlier shape → auth → business order; it matches M3's `S/context`, where route-level checks precede binding).** (1) Route-level key checks, done by the existing `NachosAuthorizationHandler` before any body read, exactly as on every route → `401`: the key's workspace must be the route's, a peer key's peer must be `peer_id`, and a session-scoped key never passes a peer route (checked: the handler returns before reading anything for each of these, and the S/context branch reads its query only after them). (2) Shape, decidable from the body alone → `422`: binding, `DialecticRequestReader.Read` (query, level, `scope`, allowlist shape and cap, `session_id` in the allowlist) and `ResponseFormatSchema.Parse`. The handler runs these, throwing to the exception handler that `Program.cs` registers before `UseAuthorization` (checked), before (3) body-dependent auth → `401`: membership of every named session (`SessionAllowlist.NamedSessions`, Task 1), so no membership query runs for a malformed request. (4) Business → `404` (missing workspace or session under a workspace or admin key), `422` (structured output invalid twice), `503` (no chat model).
- The handler's chat branch runs before the generic peer success. Every auth failure is `401` (§9.2).

**SSE (§9.1, D6):**
- `stream: false` returns `200 application/json` with a `DialecticResponse`.
- `stream: true` awaits the first frame of `StreamChatAsync(…, HttpContext.RequestAborted)` before writing anything; any exception until then goes to the normal exception handler (JSON).
- After that it sets `Content-Type: text/event-stream` and `Cache-Control: no-cache`, disables response buffering, and writes each frame as `data: <json>\n\n`, flushing after each. A failure after the first frame is logged and the connection is aborted (`HttpContext.Abort()`), with no terminal frame.
- The client parser accepts `\n` and `\r\n` line ends and frames split anywhere, ignores comment lines and unknown fields, and throws `IOException` ("The chat stream ended before its terminal frame.") on EOF before `done`.

- [ ] **Step 0:** Collect the evidence and write the `ScopeMatrixTests` rows from it. Also confirm the SDK calls the conformance scenarios use. They are pinned here from Honcho's public docs already cited in [Global Constraints](#global-constraints) (chat, streaming, structured outputs, evidence), never from the SDK source (§3):
  - Python: `peer.chat(query)`; `peer.chat(query, stream=True)` read with `.iter_text()`; `peer.chat(query, response_format=<raw JSON-schema dict>)`, which returns a JSON string; `peer.chat(query, include_evidence=True)` (`.content`, `.evidence`); `peer.chat_stream(query, include_evidence=True)` (evidence after the stream is drained).
  - TypeScript: `peer.chat(query)`; `peer.chat(query, { stream: true })` read with `iter_text()`; `peer.chat(query, { responseFormat: <JSON schema object> })`; `peer.chat(query, { includeEvidence: true })` (`{ content, evidence }`); `peer.chatStream(query, { includeEvidence: true })`.

  Step 0 runs each call through the pinned SDK version (2.5.1) against the probe's **local fixture server**, never the host (its `P/chat` is still `501` until Step 3). The fixture answers `POST P/chat` with canned JSON (`stream: false`) or canned SSE frames (`stream: true`: two deltas, then `{"done":true}`, with `evidence` when the body asked for it), answers the workspace and peer get-or-create calls an SDK client may send first with minimal bodies shaped from the wire manifest, and records every request. The probe reports, per call, whether the SDK exposes it, the request it sent (method, path, body) and what it returned from the canned frames; the PR records the report. A call the SDK does not expose becomes raw-HTTP **wire-only** coverage of the same request, listed on the Done checklist's wire-only line. Nachos interoperability is asserted only in Step 4, by the smoke scenarios against the real host. The 501 probe (`POST S/clone`) and the terminal SSE frames are raw HTTP in both smokes regardless.
- [ ] **Step 1:** Write the tests:
  - `ChatEndpointTests`: `Json_ReturnsContentAndOptionalEvidence`, `NothingRead_ContentNullPresent` (theory: with and without `response_format`), `Validation422_Locations` (theory over the Task 1 cases through HTTP), `Scope_422NotSupported`, `MissingWorkspace_404`, `UnexpectedToolException_500`, `StatusesMatchManifest`, and the history cases (Review Focus 1): `History_ExcludesPreJoinMessages`, `History_ExcludesMessagesAfterLeave` (another peer's messages after the observer left), `History_ConfinedByAllowlist`;
  - `ChatSseTests` (Review Focus 3): `FramesExact` (byte-exact frames and headers), `TerminalFrameCarriesEvidence`, `NothingRead_OnlyTerminalFrame` (theory: with and without `response_format`), `ClientDisconnect_CancelsModelCall` (`ScriptedChatClient.EnqueueBlockUntilCancelled`; abort the request and assert the model call observed cancellation), `ErrorBeforeFirstFrame_IsJson422` (a structured answer invalid twice with `stream: true` gives a JSON `422` and no `text/event-stream`), `FailureAfterFirstFrame_AbortsWithoutTerminalFrame`, `ArbitraryWireFragmentation_RawHttp` (a raw HTTP client over loopback Kestrel reads the stream one byte at a time and gets exactly the expected frames);
  - `ScopeMatrixTests` (Review Focus 7): the rows, `Chat_PeerKey_OtherPeer_401`, `Chat_PeerKey_NonMemberSessionId_401`, `Chat_PeerKey_MissingSession_401`, `Chat_PeerKey_NonMemberAllowlist_401`, `Chat_WrongWorkspaceKey_401`, `Chat_WrongWorkspaceKey_MalformedBody_401` (route-level checks precede shape), `Chat_PeerKey_MalformedBody_422` (the key's own peer and workspace), `Chat_SessionKey_401`, `Chat_PeerKey_MalformedFilters_422BeforeMembership` and `Chat_PeerKey_Over100DuplicateEntries_422BeforeMembership` (a counting store double sees no membership call), `Chat_PeerKey_FiltersExtraField_422`, `Chat_PeerKey_TargetOtherPeer_ObserverUnchanged` (`200`; every evidence conclusion's `observer_id` is the key's peer), `Chat_WorkspaceKey_AllowlistPassesAsGiven`;
  - `WireCoverageTests`: the 501 list shrinks by exactly `POST P/chat`; `OpenApiContractTests`: the five schema rows; `RealProducerTests`: the totals above;
  - `ChatStreamTests` (client): `ArbitraryChunkBoundaries_ParseIdentically` (seeded theory: the same byte stream split at every offset and at random sizes yields the same frames), `CrLf_Accepted`, `EofBeforeDone_Throws`;
  - `RequestShapeTests` (client): `ChatAsync_ForcesStreamFalse` (options with `Stream = true` still send `"stream":false`) and `StreamChatAsync_ForcesStreamTrue` (options with `Stream = false` still send `"stream":true`);
  - `RetryBoundaryTests` (D16): `Chat_Json_OneAttempt` and `Chat_Stream_OneAttempt` (a transient `503` surfaces after exactly one request);
  - conformance, in both SDKs, through the calls Step 0 confirmed (raw HTTP for any it did not), with every terminal SSE frame asserted on raw HTTP, never through an SDK text iterator: `test_peer_chat_json_and_stream` / `peer chat: JSON and stream` (post messages, wait for the queue to drain as the context scenario does; `peer.chat(query)`, then the streaming call read with `iter_text()`, whose text concatenates to the JSON answer; then the same request over raw HTTP with `stream: true` ends with exactly `{"done":true}`, no `evidence`), `test_peer_chat_structured_and_evidence` / `peer chat: structured and evidence` (the `response_format` call's content parses as JSON matching the schema; the `include_evidence` call's evidence lists the prefetched conclusions; the evidence-streaming call yields evidence once drained; over raw HTTP, `stream: true` with `include_evidence: true` ends with a terminal frame carrying `evidence`), and the 501 probe (raw HTTP `POST S/clone` → `501`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Api.Tests --filter "Chat|ScopeMatrix|WireCoverage|OpenApiContract"`, `dotnet test test/Nachos.Client.Tests --filter "ChatStream|RequestShape|RoundTrip|RetryBoundary"` and `dotnet test test/Nachos.DocsGen.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them again, then the SDK smoke (`./eng/ci/Invoke-SdkSmoke.ps1`) against the real host: its chat scenarios, through the calls Step 0 confirmed, are the interoperability check. Expected: PASS.
- [ ] **Step 5:** Amend spec §9.1 (D6: headers, first-frame rule, truncation), §9.2 (an "M4 routes" table from Step 0, with the precedence above), §9.3 (the `P/chat` body as built: allowlist rules, `{}`, `[]`; D2), §9.4 (entries for D2, D3 and D4) and §16 (D16). Commit `feat(api): peer chat route with SSE, auth matrix, client and conformance`.

### Task 9: Evaluation harness

**Files:**
- Create `test/evals/README.md` (what the corpora cover, how to run offline, how the owner runs live and prices a run, the results format).
- Create `test/evals/corpora/`: `household-preferences.json`, `team-project.json`, `travel-timeline.json`. They are synthetic and **written fresh for this task**; no third-party dataset text.
- Create `test/evals/Nachos.Evals/` (console app, `IsTestProject=false`, like `Nachos.Benchmarks`): `Nachos.Evals.csproj`, `Program.cs`, `EvalCorpus.cs`, `EvalRunner.cs`, `AnswerScorer.cs`, `LlmJudge.cs`, `UsageRecorder.cs`, `PricingFile.cs`, `EvalResults.cs`, `Prompts/eval-judge.v1.md` (clean-room, written from this plan).
- Create `test/evals/Nachos.Evals.Tests/`: `Nachos.Evals.Tests.csproj` (references `test/Nachos.Testing` for `ScriptedChatClient`), `CorpusTests.cs`, `OfflineScriptedRunTests.cs`, `FakeAiSmokeRunTests.cs`, `ScoringTests.cs`, `UsageRecorderTests.cs`, `ResultsFileTests.cs`, `LiveGuardTests.cs`.
- Create `.github/workflows/evals-live.yml`.
- Modify:
  - `Nachos.slnx` (both projects);
  - `eng/ci/Invoke-CheckedTests.ps1`: today it builds every path as `test/<name>/<name>.csproj` and excludes `Nachos.Benchmarks` by its full path (checked). Add `Nachos.Evals.Tests` to the portable lane through a name → path map (`test/evals/Nachos.Evals.Tests/Nachos.Evals.Tests.csproj`) used wherever the path is built, and exclude `test/evals/Nachos.Evals/Nachos.Evals.csproj` beside `Nachos.Benchmarks`, so the existing "every test project has a lane" check still holds;
  - `eng/ci/Test-WorkflowPolicy.ps1` (a reviewed profile for `evals-live.yml`; D17).

**Depends on:** 6, 7. **Docker:** no.

**Corpus format:** `{ id, version, description, authorship, peers, sessions: [{ id, messages: [{ peer, content, created_at }] }], facts: [{ observer, observed, text }], questions: [{ id, observer, target?, session_id?, question, answer, kind, response_format?, offline }] }`.
- `kind` is `fact` (one stated fact), `temporal`, `cross-session`, `cross-peer`, `structured` (with a `response_format`) or `abstention` (the answer is not in memory). `facts` is the gold set for conclusion precision.
- `offline` is a deterministic script for that question: the tool calls the model makes, in order (`{ tool, arguments }`), then its answer (a `structured` question may script an invalid answer before it, which plays the retry), and the expected outcome (`answer_contains`, `tool_calls`, and for `abstention` `content: null`).

**Runner** (`dotnet run --project test/evals/Nachos.Evals -- --mode offline|live --corpora-dir <dir> [--corpus <id>[,…]] --levels low[,…] --out <dir> [--pricing <path>]`; without `--corpus` every corpus in the directory runs; `report --results <run>.json --pricing <path>` re-prices a recorded run):
- Hosts Nachos in-process: `AddNachos` with the in-memory provider and `AddNachosWorker`.
- Per corpus, a fresh workspace: append each session's messages (with their `created_at`), wait until `W/queue/status` is idle (timeout), then ask every question at every requested level through `NachosService.ChatAsync` with `include_evidence: true`.
- **Offline, two separate checks, neither a quality number:**
  - the **scripted run** (`OfflineScriptedRunTests`, CI): each question's `offline` script is played by `ScriptedChatClient` through the real dialectic loop, and its expected outcome is asserted, so fact lookup, temporal, cross-session and structured questions each exercise their tool path and scoring deterministically;
  - the **fake-AI smoke** (`--mode offline`): fake AI and `DeterministicEmbeddingGenerator`, end to end through the console app, proving the harness and the results format.
  Scoring is a normalized containment match, and `abstention` is correct on `content: null`.
- **Live:** Azure OpenAI through `UseAzureOpenAI` (`DefaultAzureCredential`; `AzureOpenAI:Endpoint`, `AzureOpenAI:ChatDeployment`, `AzureOpenAI:EmbeddingDeployment`). `LlmJudge` grades each answer `correct`, `incorrect` or `abstained`, and each derived explicit conclusion `supported` or not against the corpus `facts`.
- **Live guard:** live mode refuses to start unless `NACHOS_EVALS_LIVE_APPROVED` equals `azure-live`, which only `evals-live.yml` sets. Agents never set it.
- **Metrics (§17 item 4):** answer accuracy (per level, per kind), conclusion precision, dedup rate (the mean of `nachos.dedup.ratio` from a `MeterListener` on `Nachos.Worker`), tokens and cost (D21).
- **Tokens (D21):** an `ActivityListener` on `Nachos.Llm` reads each LLM span's `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens` and `gen_ai.response.model` (tag names checked in M.E.AI 10.10.0's `OpenTelemetryChatClient`), with `nachos.agent`, `nachos.prompt` and `nachos.llm.profile` (Task 4). Every model call is its own span, so the synthesis and each structured retry are counted, and a fallback's tokens go to the link that answered. Totals are kept per prompt id and version (`dialectic@1` for loop calls, `dialectic-synthesis@1` for the synthesis and its retry, as `nachos.prompt` says; Task 6) and per model: `gen_ai.response.model` (the response's `ModelId`), else the configured `Model` of the profile in `nachos.llm.profile`, never the profile name alone; with neither, the tokens are reported under "unknown model" and not priced.
- **Cost (D21):** tokens × the `--pricing` file (`{ "<model or deployment>": { "input_per_million": n, "output_per_million": n } }`, supplied by the owner, never committed); "not priced" without a file or for a model it does not list.
- **Results:** `<out>/<run-id>.json` and a Markdown summary `<out>/<run-id>.md`: run id, mode, git SHA, corpora versions, prompt ids and versions, model deployments (live), the metrics, the token and cost table, and one row per question and level (verdict, evidence counts, tokens).

**`evals-live.yml`** (the reviewed profile `Test-WorkflowPolicy.ps1` enforces):
- `on: workflow_dispatch` only, with inputs `corpora` (default `all`) and `levels` (default `low`); no other trigger.
- Top-level `permissions: contents: read`; a `concurrency` group `evals-live` with `cancel-in-progress: false`.
- Exactly one job, `live`: `environment: azure-live`; `permissions` exactly `contents: read` and `id-token: write`; no `container`, `services` or job-level `uses`.
- The **first step** fails the job unless `github.ref` is `refs/heads/main` (read through `env:`), so no OIDC token is requested for another ref. It has no `if:` and no `continue-on-error`, and **no later step**, before or after `azure/login`, has `continue-on-error` or a status function in its `if:` (`always()`, `failure()`, `cancelled()`, or `success()` as in `success() || failure()`), so a failed check stops every later step: the login, the run and the upload (a run that fails uploads nothing). GitHub's own deployment-branch rule on `azure-live` (an owner action) backs it, because this check lives in the revision being dispatched.
- Then SHA-pinned `actions/checkout` (`persist-credentials: false`), `actions/setup-dotnet`, `azure/login` (OIDC) and `actions/upload-artifact`, and a `run` step. Inputs reach the `run` step only through `env:` (`CORPORA`, `LEVELS`), never `${{ inputs.* }}` inside `run:`. The step passes `--corpora-dir test/evals/corpora`, `--levels "$LEVELS"`, and `--corpus "$CORPORA"` unless `corpora` is `all`; it passes no `--pricing` (the owner prices the downloaded results with `report`).
- The Azure OpenAI endpoint and deployment names and the `azure/login` client, tenant and subscription identifiers are read from the `azure-live` environment. **This task defines their names** in the workflow and in `test/evals/README.md`; the owner creates them (§18.3: agents never create, store or rotate credentials).
- The results directory is uploaded as an artifact.
- The policy branches by file name. It detects a status function by substring: a step's `if:` scalar, lower-cased with all whitespace removed, containing `always(`, `failure(`, `cancelled(` or `success(` is rejected (stricter than needed for a bare `success()`, which is the default anyway). Each of these mutations must be rejected: adding `push`, `pull_request`, `schedule` or `workflow_call`; dropping `environment` or changing it; removing the ref check, or moving `azure/login` before it; any `if:` or `continue-on-error` on the ref check; `continue-on-error` on any later step; a status function in a later step's `if:`, both before the login (`if: always()` on `azure/login`) and after it (`if: failure()` on the `run` step, `if: ${{ !cancelled() }}` and `if: success() || failure()` on `actions/upload-artifact`); a `run` step without `--levels "$LEVELS"`; adding `id-token: write` to any other workflow; an unpinned action.

- [ ] **Step 1:** Write the tests:
  - `CorpusTests`: `Corpora_AreValid` (unique ids; questions name existing peers and sessions; facts name existing peers; every kind appears; every question has an `offline` script; at least one `structured` script plays a retry), `Corpora_HaveAuthorshipNote`;
  - `OfflineScriptedRunTests`: `ScriptedQuestion_MeetsExpectedOutcome` (theory over every corpus question), `Fact_Temporal_CrossSession_Structured_EachCovered`, `Abstention_ContentNull_IsCorrect`, `ScriptedRun_ExactUsageTotals` (separate exact totals per model for `dialectic@1` and `dialectic-synthesis@1`: the first equals the sum of `ScriptedChatClient`'s deterministic usage over the recorded requests that offered tools, the second over those with `Tools` null, synthesis and retries included, so a synthesis or retry tagged with the loop prompt fails it);
  - `FakeAiSmokeRunTests`: `SmokeRun_IsDeterministic` (two runs equal except run id and timestamps, token totals included), `SmokeRun_CoversEveryLevelRequested` (`--levels "minimal,high"` through `Program`'s command line: exactly those two levels, no `low`), `CorpusSelection_AllAndSubset`;
  - `ScoringTests`: `Containment_NormalizesCaseAndWhitespace`, `Accuracy_PerLevelAndKind`, `Precision_FromVerdicts`;
  - `UsageRecorderTests`: `CountsSynthesisAndRetry`, `FallbackAttributedToAnsweringLink`, `PerPromptVersionAndModel`, `Model_FromResponseElseProfileModel_NeverProfileName`, `Cost_FromPricingFile`, `Cost_NotPricedWithoutFileOrModel`;
  - `ResultsFileTests`: `ResultsFile_HasRequiredFields`, `Summary_MatchesJson`, `Report_RepricesRecordedRun`;
  - `LiveGuardTests`: `LiveMode_RefusesWithoutApproval`, `LiveMode_RefusesWithoutEndpoint` (no network call in either);
  - `Test-WorkflowPolicy.ps1`: the profile and the mutation cases above (a failed ref check cannot be bypassed by any later step, before or after the login).
- [ ] **Step 2:** Run `dotnet test test/evals/Nachos.Evals.Tests`, and after a Release solution build `./eng/ci/Test-WorkflowPolicy.ps1 -YamlAssembly ./eng/ci/WorkflowYaml/bin/Release/net10.0/YamlDotNet.dll`. Expected: FAIL.
- [ ] **Step 3:** Implement. Write the corpora fresh and review them for licence and privacy (no real people). Get the judge prompt reviewed for clean-room compliance.
- [ ] **Step 4:** Run them again. Then build the solution in Release first, as `ci.yml` does (`dotnet build Nachos.slnx -c Release --no-restore -warnaserror`), because `Invoke-CheckedTests.ps1` runs `dotnet test --no-build`, and run `./eng/ci/Invoke-CheckedTests.ps1 -Slice Portable`. Expected: PASS, with `Nachos.Evals.Tests` in the slice. **Do not run live mode.**
- [ ] **Step 5:** Amend spec §17 item 1 (D14) and item 4 (D17, D21; the harness, metrics, cost and results format as built) and §18.3 (`evals-live.yml` is the eval path through `azure-live`). Commit `feat(evals): offline eval harness, synthetic corpora and owner-gated live workflow`.

### Task 10: Docs, AppHost smoke, compatibility

**Files:**
- Modify `test/Nachos.AppHost.Tests/AppHostSmokeTests.cs`: `PeerChat_AnswersWithFakeAI`.
- Docs:
  - concept page `docs/site/src/content/docs/concepts/dialectic-chat.mdx` ("Dialectic chat & reasoning levels"): levels and their defaults, the tools and their perspective (D8), prefetch, session history (D9), when the answer streams (D5), `content: null` (D7), structured output (the subset, JSON-object mode and the `422`, D3, D20), evidence (D4, D13), provider pinning (D12), and visibility;
  - guide `docs/site/src/content/docs/guides/run-evals.mdx` ("Run the memory evals"): offline runs, the owner-gated live run, pricing a run, and the results format;
  - README: the status line (M4); the overview sentence that lists `501` areas; a "💬 Dialectic chat" section under "What works today"; the "Still ahead" row `Reasoning | workspace and peer chat` becomes `workspace chat`;
  - the compatibility matrix and the options reference, regenerated with `dotnet run --project eng/DocsGen`;
  - the "Run the worker" guide: the chat is synchronous on the API host and needs a chat model (or the fake AI) there too.

**Depends on:** 8, and 9 for the eval guide. **Docker:** yes (the AppHost smoke).

- [ ] **Step 1:** Write `AppHostSmokeTests.PeerChat_AnswersWithFakeAI`: post messages, wait for conclusions, then `P/chat` as JSON (non-null content that contains a posted message's text) and as SSE (the frames end with `done`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.AppHost.Tests --filter PeerChat` (Docker). Expected: FAIL.
- [ ] **Step 3:** Write the docs and regenerate the generated pages.
- [ ] **Step 4:** Run the AppHost suite (Docker; GitHub CI when local Docker is unavailable), `dotnet test test/Nachos.DocsGen.Tests`, `./eng/ci/Invoke-DocsSite.ps1` and the docs validator (`npm --prefix .github/scripts run validate`). Expected: PASS, with zero broken links.
- [ ] **Step 5:** No spec edit of its own. Check that every row of the [spec amendments table](#ownership-and-sequencing) has landed, and list any gap in the PR. Commit `docs(m4): dialectic chat docs, eval guide, AppHost chat smoke`.

---

## M4 Done checklist

**Merge.** The M4 PR merges when all of these hold:

- [ ] Tasks 1–10 are committed with their tests.
- [ ] CI is green at the final SHA: build-test (both OSes, including `Nachos.Evals.Tests` with every scripted question, and the workflow policy with the `evals-live.yml` profile and its mutations), SQL (Docker: Task 3's contract cases), AppHost (Docker), schema (unchanged), docs, and SDK smoke.
- [ ] SSE and structured-chat **SDK conformance** scenarios pass against both upstream SDKs through the calls Task 8 Step 0 pinned and confirmed. **Wire-only coverage** is listed separately in the PR: each pinned call Step 0 found missing from SDK 2.5.1 (exercised through raw HTTP instead), the terminal SSE frames (asserted on raw HTTP in both smokes), the `S/clone` 501 probe, and byte fragmentation (`ChatSseTests.ArbitraryWireFragmentation_RawHttp` and `ChatStreamTests`).
- [ ] The Review Focus tests are green, and the architecture test covers `IMessageSearch.ListAsync` and forbids membership-window reads in the dialectic code.
- [ ] Locally (Aspire, fake AI) **and** with the README's in-memory quick start: after posting messages, `P/chat` answers as JSON and as SSE, with evidence when asked, with no manual steps.
- [ ] The spec is amended per the spec amendments table (D1–D21) and for each answered owner question.
- [ ] The README and docs pages match what shipped. `W/chat` and every other M5+ route still answer `501`.
- [ ] The first eval baseline is listed under "Owner actions requested" in the PR. Per the roadmap it **does not block merging** offline-validated code.

**Release tag.** The M4 release is tagged only when, in addition:

- [ ] The owner's `evals-live.yml` run (spec §20 M4 exit, "First eval baseline is recorded") is recorded in `research/m4-eval-baseline.md`, with its tokens per prompt version and model, and its cost or "not priced".

## Owner actions requested (not performed by agents)

1. **Answer or accept the defaults for the questions below.**
2. **Protect the `azure-live` environment.** In its GitHub environment settings, configure yourself as a required reviewer, so every `evals-live.yml` job waits for your approval before it can request an OIDC token, and restrict its deployment branches to `main` (selected branches, one rule: `main`), so GitHub refuses a job from any other ref whatever the dispatched workflow revision contains. Agents cannot and do not change environment protection.
3. **Record the first eval baseline.** GitHub dispatches a `workflow_dispatch` workflow only when its file exists on the default branch, and the workflow refuses any ref but `refs/heads/main`, so this runs **after the M4 PR merges to `main`** (the baseline blocks the release tag, not the merge). Once the `azure-live` environment holds the OIDC federated credential and the values Task 9 names (Azure OpenAI endpoint, chat and embedding deployments, and the `azure/login` client, tenant and subscription identifiers), approve and run:
   `gh workflow run evals-live.yml --ref main -f corpora=all -f levels=low`
   (`corpora=all` runs every corpus in `test/evals/corpora`; a comma-separated list of corpus ids runs those. Add levels, for example `-f levels=minimal,low,medium,high,max`, at the cost of more model calls.) The run uploads the results artifact. To price it, run the harness's `report` command on the downloaded results with your own pricing file (`--pricing <path>`, never committed); otherwise the baseline says "not priced". An agent then writes `research/m4-eval-baseline.md` from the artifact. Per §18.3 the approval is an untagged owner comment naming this action and the `azure-live` target.
4. **Still open from earlier milestones, if not done yet** (named by the M3 plan and the roadmap): the M2 Azure smoke run (PR #33), and the owner-approved verification of R7 (the KEDA `mssql` scaler with managed identity). M4 does not depend on either, but the live eval exercises the same Azure OpenAI path as the M2 smoke.

## Owner questions

Each row has a proposed default. The default applies unless the owner answers otherwise.

| # | Question | Proposed default | Blocks |
|---|---|---|---|
| Q1 | Spec §11.1 adopts Microsoft Agent Framework in M4. Build the loop as Nachos's own loop over M.E.AI `AIFunction` tools instead, with neither `Microsoft.Agents.AI` nor `FunctionInvokingChatClient` (D1)? | **Yes: M.E.AI tools and a Nachos-owned loop in M4; revisit at M5.** If "adopt": Task 6 stops before its loop and re-plans it with the coordinator (an agent built on `FunctionInvokingChatClient` has the conflicts D1 records), and licence-reviews `Microsoft.Agents.AI.Abstractions`, `Microsoft.Extensions.AI.Evaluation` 10.4.0, `Microsoft.Extensions.Compliance.Abstractions` and `Microsoft.Extensions.VectorData.Abstractions` 9.7.0. | Task 6 |
| Q2 | Message tools: the observer's perspective (`PeerPerspective`, narrowed by the policy) or workspace-wide as §11.7 literally says (D8)? | **Observer's perspective**, never workspace-wide: a message tool never returns a message its observer did not see. | Task 7 |
| Q3 | Chat `filters` allowlist cap: Honcho documents 1,000 (D2). | **100** submitted entries, matching `S/context` `sessions` (§9.4 entry 17): it bounds the membership checks a peer key triggers per request. | Task 1 |
| Q4 | When is `content` null (D7)? | **When the request read nothing** (zero conclusions and zero messages after the loop, history included); no synthesis call then, even with `response_format`. | Task 6 |
| Q5 | Session history budget (D9)? | **4,000 tokens** (`Nachos:Dialectic:SessionHistoryTokens`). The history is the observer's view of that session (`PeerPerspective`), and it **excludes the session summary**, which cannot be attributed to the observer's windows. | Task 7 |
| Q6 | Eval corpora (D17)? | **Synthetic only in M4, written fresh.** A LongMemEval-style public subset only after a licence check, as a follow-up issue. | Task 9 |
| Q7 | `P/representation` `filters` is a conclusion filter, unlike chat's session allowlist (D2). Align it? | **Not in M4:** a follow-up issue opened with the M4 PR. | — |
| Q8 | Add a reasoning-effort field to `ModelProfile` (§11.1 lists one)? | **Not in M4:** levels choose a profile, and a profile can name a reasoning model. A follow-up. | — |
| Q9 | Structured output that fails twice: `422` (spec §11.7, the manifest) or `500` (Honcho docs) (D3)? | **`422`**, recorded in §9.4 (Task 8). | Task 6 |
| Q10 | Compare the eval baseline against a pinned Honcho run (§17 item 4)? | **Deferred:** it needs an owner account on Honcho's hosted service, and it is not an agent action. | — |
