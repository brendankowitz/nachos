# Nachos M4 — Dialectic Implementation Plan

> **For agentic workers:** execute each task with the `implement-task-next` skill (task slug `issue-2-m4-<name>`). Steps use checkbox (`- [ ]`) syntax for tracking. Do not start a task until every task on its **Depends on** line is merged on the milestone branch (`nachos-m4`). "Parent Task 2" means the membership-windows@1 change (half-open `Seq` membership windows) from the parent coordination table; a task that depends on it waits until it is integrated on `nachos-m4`. Open questions are in [Owner questions](#owner-questions); each has a proposed default that applies unless the owner answers otherwise.

**Goal:** A peer can ask what it knows, and gets an answer built only from memory it may read.
- `POST P/chat` answers as JSON or as Server-Sent Events, at five reasoning levels (`minimal`, `low`, `medium`, `high`, `max`).
- The answer comes from a tool loop over seven read-only tools, after a prefetch of explicit and higher-level conclusions and an optional session history.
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
  - the tools (`IDialecticTool`, seven implementations, `DialecticToolset`, `BoundDialecticTool`) and the request-scoped `EvidenceCollector`;
  - `DialecticService`: prefetch, session history, the tool loop, synthesis, the structured retry and evidence;
  - two prompts (`dialectic.v1.md`, `dialectic-synthesis.v1.md`).
- The LLM layer gains a request-scoped provider pin (`FallbackPin`) in `NachosFallbackChatClient`, `NachosChatClients.ForProfile`, and a prompt tag on spans. The fake AI answers the `dialectic` agent.
- Both providers implement the new `IMessageSearch` member. No schema change.
- `Nachos.Api` maps `POST P/chat` (JSON and SSE). `Nachos.Client` gains `ChatAsync` and `StreamChatAsync`.

**Tech Stack:** M3's stack. The tool loop uses `Microsoft.Extensions.AI` 10.10.0, already pinned: `AIFunction` tools and a per-request `FunctionInvokingChatClient` (D1). **No new NuGet packages are expected.** `Microsoft.Agents.AI` is not added in M4 (Q1). The JSON Schema subset is validated by Nachos's own code over `System.Text.Json.Nodes`, not a schema library: the subset is small and its rejection rules are Nachos's (Task 2).

**Spec:** [`docs/superpowers/specs/2026-10-07-nachos-design.md`](../specs/2026-10-07-nachos-design.md): §3, §4.2, §8, §9.1 (SSE), §9.2, §9.3, §9.4, §11.1, §11.4–§11.8, §11.11, §16, §17 (items 1, 3, 4), §18.3, §19, §20 (M4), §21 (R3), §22. Roadmap: [`2026-10-07-nachos-roadmap.md`](2026-10-07-nachos-roadmap.md). Previous milestone: [`2026-11-08-nachos-m3-recall.md`](2026-11-08-nachos-m3-recall.md). Wire manifest: `test/contracts/honcho-v3-wire.json` (Honcho 3.6.0). Tracking issue: #2.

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
- **Membership (membership-windows@1):** every chat read that depends on membership (the four message tools, the message part of `get_conclusion_context`) goes through `MessageSearchScope.PeerPerspective` inside `IMessageSearch`, which parent Task 2 updates. No M4 code reads `SessionPeers.JoinedAt`/`LeftAt` directly; `ArchitectureTests` keeps it that way (Task 7).
- **Docker:** local Docker on the agents' hosts is unstable. Docker-heavy tasks are marked; their full SQL and AppHost validation runs on GitHub CI, and the PR records the CI run.
- **Coding standards:** the owner's .NET standards (`~/.claude/CLAUDE.md`) apply. Seal classes, use one constructor and constructor injection, pass `CancellationToken` all the way down, return `IReadOnlyList<T>`, and add no speculative abstraction. Comments only for a non-obvious *why*.
- **SDK/CPM/Nullable/TreatWarningsAsErrors:** unchanged.

## Ownership and sequencing

The tasks are agent-neutral. Two or three authors can work in parallel on disjoint files. **Docker-heavy:** Task 3 (its SQL half) and Task 10 (the AppHost smoke).

```
1 Contracts + validation ──> 5 Tool framework + conclusion tools ──┬──> 6 DialecticService ──┬──> 8 API, auth, client, conformance ──┬──> 10 Docs, AppHost smoke
2 Structured-output subset ─────────────────────────────────────────┤                         │                                      │
4 Provider pin + scripted client ───────────────────────────────────┘                         ├──> 9 Eval harness ────────────────────┘
parent Task 2 ──> 3 Message range reads ──> 7 Message tools (also needs 5) ───────────────────┘
```

- Tasks 1, 2 and 4 start immediately and in parallel. Task 3 starts when parent Task 2 (membership-windows@1) is integrated. Task 4 makes a one-line edit to `DeriverService.cs` and `SummarizerService.cs`; if parent Task 2 is still editing `DeriverService.cs`, coordinate in the PR's coordination table.
- Task 6 needs 1, 2, 4 and 5. Task 7 needs 3 and 5. **6 and 7 run in parallel on disjoint files:** Task 6 registers `DialecticService` in `NachosServiceCollectionExtensions.cs`; Task 7 registers its tools only in `NachosDialecticToolsExtensions.cs` (created by Task 5). Neither edits the other's files.
- Tasks 8 and 9 need 6 and 7 and run in parallel. Task 10 needs 8, and 9 for the eval guide.
- Spec amendments belong to the implementing task: each task's last step names its § edits.

## Review Focus

These are the high-risk behaviours. Each is pinned by a named test in its owning task.

1. **Visibility on every chat input.** Under an allowlist there is no higher-level prefetch, no card and no `get_reasoning_chain` tool, and every message tool stays inside the allowlisted sessions. An empty allowlist reads nothing, makes no model call and returns `content: null`. A message tool never returns a message outside the observer's perspective. Pinned by `DialecticVisibilityNegativeTests` (Task 6) and `MessageToolVisibilityNegativeTests.MessageTools_NeverReturnOutsideObserverPerspective` and `.MessageTools_ConfinedToAllowlist` (Task 7).
2. **Evidence equals what was read, and never widens.** Pinned by `EvidenceCollectorTests.RecordsOnlyReturnedRows` and `.FailedToolCall_NotRecorded` (Task 5), and `DialecticEvidenceTests.Allowlisted_EvidenceConfined` (Task 6).
3. **SSE framing and cancellation.** The frames are byte-exact, the terminal frame carries evidence, a client disconnect cancels the model call, and an error before the first frame is a normal JSON `422`. Pinned by `ChatSseTests.FramesExact`, `.TerminalFrameCarriesEvidence`, `.ClientDisconnect_CancelsModelCall`, `.ErrorBeforeFirstFrame_IsJson422` (Task 8), `ChatStreamTests.ArbitraryChunkBoundaries_ParseIdentically` (Task 8), and the SDK streaming scenario in both smokes.
4. **Structured output.** Every rejected construct is a `422` before any model call, including a recursive `$ref` (the error names the cycle), depth 21 and 501 nodes. An answer that fails validation twice is a `422`; once, it is retried and succeeds; a streamed structured answer is validated before its first frame. Pinned by `ResponseFormatSchemaTests.Unsupported_Rejected_BeforeModelCall` (Task 2) and `DialecticStructuredOutputTests.InvalidTwice_Returns422`, `.InvalidOnce_RetriesAndSucceeds`, `.StreamedStructured_ValidatedBeforeFirstFrame` (Task 6).
5. **Provider pinning.** Once a request has a provider, it never falls back to another one. Pinned by `FallbackChatClientTests.Pinned_NeverFallsBack` and `.FirstSuccess_SetsPin` (Task 4), and `DialecticServiceTests.FinalSynthesis_UsesLoopProvider` (Task 6).
6. **Level caps and tool sets.** Pinned by `DialecticServiceTests.ToolLoop_StopsAtLevelCap` (theory over the five levels) and `.Minimal_OffersOnlyTwoTools` (Task 6).
7. **Auth.** Pinned by the `ScopeMatrixTests` rows and `Chat_PeerKey_OtherPeer_401`, `Chat_PeerKey_NonMemberSessionId_401`, `Chat_PeerKey_NonMemberAllowlist_401`, `Chat_SessionKey_401` (Task 8).

---

## Spec-vs-code divergences (resolved by this plan)

| # | Spec or Honcho docs say | Code on `main` | Plan |
|---|---|---|---|
| D1 | §11.1 and §4.2: Microsoft Agent Framework (`ChatClientAgent`, `AIFunction` tool loops) is adopted in M4 for the dialectic agent. | `Microsoft.Extensions.AI` 10.10.0 is pinned; `Microsoft.Agents.AI` is not referenced. | **(Q1 default)** No `Microsoft.Agents.AI` in M4. The loop is a per-request `FunctionInvokingChatClient` over the dialectic pipeline, with `AIFunction` tools and `MaximumIterationsPerRequest` set from the level. `ChatClientAgent` wraps the same function-invocation client; the dialectic is stateless per request (no threads, no memory providers); Nachos needs per-call control for the non-streaming loop then streaming synthesis, provider pinning, evidence and the structured retry. Agent Framework 1.4.0 also brings transitive packages unused here (`Microsoft.Agents.AI.Abstractions`, `Microsoft.Extensions.AI.Evaluation` 10.4.0, `Microsoft.Extensions.Compliance.Abstractions`, `Microsoft.Extensions.VectorData.Abstractions` 9.7.0), each needing licence review and widening the vulnerability surface. Tools are plain `AIFunction`s, so adopting `ChatClientAgent` later (for example for M5's dream specialists) does not change them. Task 6 amends §11.1 and §4.2. |
| D2 | Honcho docs: chat `filters` is a session allowlist, capped at 1,000 sessions. | `P/representation` parses `filters` as a conclusion filter (`FilterParser.Parse(…, ResourceKind.Conclusion)` in `NachosService.Memory.cs`). | Chat `filters` is the fail-closed session allowlist of the using-filters doc, capped at **100 sessions** (`422` at `["body","filters","session_id"]` above it), matching §9.4 entry 17's bound on membership checks per request (Q3). `session_id` with `filters` must be in the allowlist, else `422` at `["body","session_id"]`. The effective allowlist is `session_id` ∩ `filters`, passed to `VisibilityPolicy.Create`. `{}` is the same as no `filters` (Nachos choice). The `P/representation` `filters` parity gap is a follow-up issue, not M4 (Q7). New §9.4 entry (Task 1). |
| D3 | Honcho docs: structured output that fails after retries is `500`. | — | Spec §11.7 and the manifest (statuses 200 and 422 only): retry once, then **`422`** with `detail`. New §9.4 entry (Task 6; Q9). |
| D4 | Honcho docs: `reasoning_trace_id` is "currently always null". | — | Nachos sends the request's W3C trace id (lower-case hex, from the dialectic activity, else `Activity.Current`), or null when no trace is active. The field is a nullable string, so this is additive. New §9.4 entry (Task 6). |
| D5 | §11.7: "the tool loop runs non-streaming, then the final synthesis streams". | — | The loop runs non-streaming. If the model answers (no tool call) before the cap and no `response_format` is set, that text is the answer, sent as one delta, with no second model call (the chat doc's "usually … a single chunk"). A **separate synthesis call** (tools offered with `ChatToolMode.None`) runs only when the cap is reached or `response_format` is set. It streams token deltas when `stream` is true and there is no `response_format`. With `response_format` and `stream`, the synthesis output is buffered, validated (and retried once) and then sent as one delta, so a `422` is still a normal JSON error before any SSE byte. Task 6 amends §11.7 "Streaming". |
| D6 | §9.1 defines the frames; no error frame is specified. | — | Request validation, auth, `scope` and schema-subset failures are normal JSON errors before any SSE byte. Response headers are not sent until the first frame is ready. A failure after the first frame aborts the response without a terminal `done` frame (a client sees a truncated stream) and is logged; no error frame is invented (Honcho documents none). A client disconnect cancels the model call through `RequestAborted`. Task 8 amends §9.1. |
| D7 | Honcho docs: `{"content": null}` "when nothing relevant was found". | — | **(Q4 default)** "Nothing relevant" means **nothing read**: after the loop the `EvidenceCollector` (always active; serialized only when `include_evidence`) holds zero conclusions and zero messages. Then no synthesis call is made; JSON returns `{"content": null}` and SSE sends only the terminal frame. An empty allowlist short-circuits before any model call. Task 6 amends §11.7. |
| D8 | §11.7: tools are "all workspace-scoped and filtered by visibility". | `MessageSearchScope.PeerPerspective` exists (M3). | **(Q2 default)** Message tools read `MessageSearchScope.PeerPerspective(observer)`, where the observer is the route's `peer_id`, further narrowed by the policy (allowlist or `session_id`). They never read workspace-wide, so a message tool never returns a message its observer did not see. Conclusion tools read the observer→observed collection. §11.7 is clarified to "workspace-bounded, observer-perspective" (Task 7). |
| D9 | §11.7 step 4: "Optionally add session history". | `SessionContextService.GetContextAsync` assembles a session's summary and messages within a token budget. | **(Q5 default)** Only when `session_id` is set: `SessionContextService.GetContextAsync` for that session, with the request policy, a `Nachos:Dialectic:SessionHistoryTokens` budget (default 4,000) and no representation or card part (the prefetch supplies those). This is the session's own context, as `S/context` returns it, **not** filtered to the observer's membership windows; it is the one chat input that is not observer-perspective. Q5 offers the alternative. A missing session is a `404`, as on `S/context`. Task 6 amends §11.7. |
| D10 | §11.7 step 3: prefetch explicit and higher-level conclusions separately (10 each at `minimal`, 25 otherwise). | `RepresentationBuilder.RankAsync` ranks semantic matches then newest, but `RankedRepresentation` exposes only `Count` and `Format`, not its conclusions. | Two `RankAsync` reads of the observer→observed collection under the policy's `Restrict`: explicit (`Level eq explicit`) and higher-level (`Level in deductive, inductive, contradiction`), each with `MaxConclusions` = `SearchTopK` = k. The query is the search text only when an embedding generator is registered (its first chunk, as `SessionContextService` embeds), else the reads are newest-first. `RankedRepresentation` gains `Conclusions` (best-ranked first) so the rows can be recorded as evidence. Under an allowlist the higher-level read is skipped. The card (observer→observed) is read when `policy.IncludesPeerCard`. Task 6 amends §11.7. |
| D11 | §11.1: `ModelProfile` has a reasoning effort and a tool-iteration cap; "each dialectic level names a profile". | `ModelProfile` has `Model`, `MaxOutputTokens`, `Temperature`, `Fallback`. `NachosChatClients` resolves pipelines only by agent (`ForAgent`). | Levels live in `Nachos:Dialectic:Levels:{Minimal,Low,Medium,High,Max}` = `{ Profile, MaxToolIterations, MaxOutputTokens, Tools }`. `Profile` null (the default) uses `ForAgent("dialectic")` (`Llm:Agents:dialectic`, else the `default` profile); a name uses the new `NachosChatClients.ForProfile`. Iterations default 1, 5, 2, 4, 10; `MaxOutputTokens` null (the profile's); `Tools` null means all seven, except `minimal` (two). `reasoning_level` absent is `low` (chat doc). `ModelProfile` gains **no** reasoning-effort field in M4 (Q8). Task 6 amends §11.1 and §8. |
| D12 | §11.1: "Once a tool loop has settled on a provider, the final streaming attempt is pinned to that provider." | `NachosFallbackChatClient` falls back per call; streaming falls back only before the first update. | A request-scoped `FallbackPin` object travels in `ChatOptions.AdditionalProperties` under `FallbackPin.PropertyKey`. The first successful call of a request records which chain link answered; every later call of that request (the remaining loop turns, the synthesis, the structured retry) goes only to that link, with no fallback. Without a pin the behaviour is unchanged (Deriver, Summarizer). Task 4 amends §11.1. |
| D13 | §11.7: the `EvidenceCollector` records conclusions, messages, ordered tool calls and the trace id. | — | Shape per the Evidence doc and the manifest: conclusions as `EvidenceObservation` (with the manifest's required `observer_id`, `observed_id`, and `source_ids`), messages as `EvidenceMessageRef` (identity only), tool calls in call order with their JSON arguments (successful only). Rows are de-duplicated by id in first-read order. Prefetched rows and session-history messages count as read. Only rows a tool actually returned count (a row cut by the tool-result budget was not read). Task 5. |
| D14 | §17 item 1: unit tests use `FakeChatClient`, "which returns scripted responses and tool calls". | `FakeChatClient` (fake-AI mode) answers only `deriver` and `summarizer`; `ScriptedChatClient` (`test/Nachos.Testing`) scripts text and failures. | The fake AI answers `dialectic` deterministically: no tool calls; an answer built from the prefetched conclusions in its input; with a JSON schema in `ChatOptions.ResponseFormat`, a minimal schema-valid instance. That lets the AppHost smoke and SDK conformance run without a model. Scripted tool calls, streams and blocking calls are added to `ScriptedChatClient` (Task 4); the fake AI's dialectic answer is Task 6 (it needs Task 2's schema model and Task 6's input document). |
| D15 | §4.2: `get_reasoning_chain` walks premises ↔ conclusions (M5); §11.7 prefetches higher-level conclusions. | Every stored conclusion is explicit (Deriver output or `POST C`); `ConclusionRecord.SourceIds` is empty for all of them. | `get_reasoning_chain` walks `SourceIds` (premises) only, breadth-first. **Until M5 derives conclusions, the chain is the conclusion itself with no premises**, and the higher-level prefetch is empty. The tool and the read are built now so M5 adds data, not code paths. The reverse direction (conclusions derived from this one) needs a `ConclusionSources` query and is M5's. Task 5 amends §4.2. |
| D16 | §16: "`IAsyncEnumerable<string>` chat streaming"; "all chat calls are never auto-retried". | `RetryClassifier.Classify` already returns `Never` for any template ending in `chat`. | **Chat is never retried**, JSON or streaming, as §16 and the code already say (an LLM call is not free to repeat). `StreamChatAsync` yields `DialecticStreamFrame`, not `string`, because the evidence rides on the terminal frame; the content deltas are `frame.Delta?.Content`. Task 8 amends §16. |
| D17 | §17 item 4: corpora are "LongMemEval-style subsets plus synthetic multi-peer cases"; "Compare against a pinned Honcho baseline run". | No `test/evals`. `eng/ci/Test-WorkflowPolicy.ps1` requires every workflow to run on exactly `pull_request`, `push` and `workflow_dispatch` and forbids `id-token: write` outside the Pages deploy job. | **(Q6, Q10 defaults)** M4's corpora are synthetic, written fresh. A LongMemEval-style public subset is a follow-up after a licence check. The Honcho baseline comparison is deferred (it needs an owner account on Honcho's hosted service). The live run is a new `workflow_dispatch`-only workflow, `evals-live.yml`, in the `azure-live` environment; Task 9 adds a reviewed profile for it to `Test-WorkflowPolicy.ps1`, with mutation tests. Task 9 amends §17 and §18.3. |
| D18 | §7.1 lists the store interfaces. | `IMessageSearch` has `VectorAsync` and `LexicalAsync` only. `IMessageStore.ListAsync`/`ListRangeAsync` read one session with no peer perspective. | `IMessageSearch.ListAsync(MessageSearchRequest request, MessageWindow window, int take, CancellationToken ct)`, where `MessageWindow` is `Time(DateTimeOffset? From, DateTimeOffset? Before, bool NewestFirst)` or `SeqRange(string SessionName, long FromSeq, long ToSeq)`. The scope (including the peer perspective, with the store's own membership predicate) and the filter apply as in the other two members. No new index (Task 3 records the plan of a peer-perspective time window). Task 3 amends §7.1. |
| D19 | §8: a `Dialectic` options section holds the levels. | `NachosOptions.Dialectic` is the wire record `DialecticConfiguration` (custom instructions only). `eng/DocsGen` `OptionsReference.AppendObject` throws on any property type it does not know, including dictionaries and arrays. | `NachosOptions.Dialectic` becomes `DialecticSettings` (`CustomInstructions`, `Levels`, `SessionHistoryTokens`), mapped back to `DialecticConfiguration` by `ToResourceConfiguration`. It is not named `DialecticOptions` because that is the wire request record. `Levels` is a class with five named properties, not a dictionary. `OptionsReference` learns `string[]`. `Tools` defaults to null because the configuration binder appends to a non-null default array. Task 6. |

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
- `filters` (D2), by `SessionAllowlist.Parse(JsonObject? filters) → IReadOnlyList<string>?`: null or `{}` is no allowlist; the only key is `session_id`; its value is a string, an array of strings, or `{"in": [strings]}`; every id passes `IdValidator`; duplicates collapse; more than 100 distinct ids, any other key, or any other shape is a `422` at the offending location under `["body","filters", …]`. `[]` and `{"in": []}` are an empty allowlist.
- `SessionAllowlist.NamedSessions(DialecticOptions)` returns `session_id` plus every allowlisted id, distinct. The API's auth handler uses it (Task 8), so authorization and the service read the same values.
- `DialecticRequest(string WorkspaceName, string ObserverName, string ObservedName, string Query, ReasoningLevel Level, string? SessionName, bool IncludeEvidence, JsonObject? ResponseFormat, VisibilityPolicy Policy)`. `Policy` is `VisibilityPolicy.Create(effective, scope)` with `effective` = `[session_id]` when only `session_id` is set, the allowlist when only `filters` is, `[session_id]` when both are and `session_id` is in the allowlist (else `422` at `["body","session_id"]`), and null when neither is. `ResponseFormat` stays raw here; Task 6 parses it with Task 2's schema reader.

- [ ] **Step 1:** Write the tests:
  - `DialecticContractTests`: `Options_RoundTripsManifestNames`, `Response_ContentNullIsWritten`, `Response_EvidenceAbsentWhenNull`, `Frames_SerializeExactly` (the three frame shapes, byte for byte), `Evidence_EmptyListsAreWritten`;
  - `SessionAllowlistTests`: `String_ListAndIn_AreEquivalent`, `EmptyList_IsEmptyAllowlist`, `EmptyObject_IsNoAllowlist`, `OtherKey_422`, `OtherShape_422` (theory: number, object without `in`, nested arrays, `null`), `MalformedId_422WithIndex`, `Over100_422`, `Duplicates_Collapse`, `NamedSessions_IncludesSessionId`;
  - `DialecticRequestReaderTests`: `ReasoningLevelAbsent_IsLow`, `ReasoningLevelUnknown_422`, `QueryBounds_422` (0 and 10,001 characters; 10,000 astral characters accepted), `Scope_422NotSupported`, `SessionIdOutsideAllowlist_422`, `SessionIdAndAllowlist_Intersect`, `TargetDefaultsToPeer`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Abstractions.Tests --filter DialecticContract` and `dotnet test test/Nachos.Core.Tests --filter "SessionAllowlist|DialecticRequestReader"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them again. Expected: PASS. Run the architecture tests too (Abstractions stays BCL-only).
- [ ] **Step 5:** Amend spec §9.3 (the `P/chat` body as built: allowlist rules, `{}`, `[]`) and add a §9.4 entry for D2 (the 100-session cap, and that chat `filters` differs from the conclusion filter of `P/representation`). Commit `feat(contracts): dialectic wire contracts and chat request validation`.

### Task 2: Response-format schema subset and output validator

**Files:**
- Create in `src/Nachos.Core/Dialectic/StructuredOutput/`: `ResponseFormatSchema.cs`, `SchemaNode.cs` (the parsed, `$ref`-free tree; internal), `StructuredOutputResult.cs`.
- Tests: `test/Nachos.Core.Tests/Dialectic/StructuredOutput/{ResponseFormatSchemaTests,StructuredOutputValidationTests}.cs`.

**Depends on:** none. **Docker:** no.

**Interface:**
- `ResponseFormatSchema.Parse(JsonObject schema) → ResponseFormatSchema`. It throws `RequestValidationException` located under `["body","response_format", …]` (the path of the offending node).
- `JsonElement ModelSchema { get; }`: the normalized schema sent to the model (references inlined, unsupported annotations kept as hints).
- `StructuredOutputResult Validate(string modelOutput)`: `Valid(JsonObject Value)` or `Invalid(string Reason)`. `Value` has defaults applied and omitted non-required properties set to null; `Reason` is short and names the JSON path, for the retry prompt.
- `JsonObject MinimalInstance()`: the smallest value that validates (the fake AI's structured answer, Task 6).

**The subset** (the structured-outputs doc, with Nachos's own wording of the rules):
- The root must be `"type": "object"`.
- Supported: `string`, `number`, `integer`, `boolean`, `null`; `object` with `properties` (nested); `array` with `items` (no `items` = an untyped list); `enum` of strings, integers, booleans and null; `anyOf`/`oneOf` (a `null` member makes the value optional); a type list; `required`, `default`, `description`; a boolean `additionalProperties` (accepted and ignored); `$ref` into the root's `$defs` or `definitions`, resolved by inlining.
- Rejected with `422`: a recursive `$ref` (the message names the cycle, for example `#/$defs/Node -> #/$defs/Node`), any other `$ref` form, `allOf`, `not`, `if`/`then`/`else`, `patternProperties`, a schema-valued `additionalProperties`, depth over 20, and more than 500 nodes (counted after inlining).
- `minItems`, `maxLength`, `minimum`, `pattern` and `format` are passed to the model as hints and **not enforced**.
- A property with a `default` takes it when omitted, even if required. An omitted non-required property is null.
- Output validation: the model's text must parse as one JSON object (a Markdown code fence around it is stripped once; nothing else is repaired), then match types, `required`, `enum` and `anyOf`/`oneOf` (exactly one match for `oneOf`).

- [ ] **Step 1:** Write the tests:
  - `ResponseFormatSchemaTests`: `Unsupported_Rejected_BeforeModelCall` (theory, one case per rejected construct, including recursive `$ref` asserting the message names the cycle, depth 21 and 501 nodes; Review Focus 4), `RootNotObject_422`, `Depth20_And500Nodes_Accepted`, `Refs_InlinedFromDefsAndDefinitions`, `BooleanAdditionalProperties_Ignored`, `ConstraintKeywords_KeptAsHints`, `ErrorLocation_IsBodyPath`;
  - `StructuredOutputValidationTests`: `Valid_AppliesDefaults`, `OmittedOptional_IsNull`, `RequiredMissing_Invalid`, `EnumMismatch_Invalid`, `OneOf_TwoMatches_Invalid`, `NullableViaAnyOf_AcceptsNull`, `NotJson_Invalid`, `CodeFence_StrippedOnce`, `ConstraintKeywords_NotEnforced`, `MinimalInstance_Validates` (seeded theory over generated schemas).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "ResponseFormatSchema|StructuredOutputValidation"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run it again. Expected: PASS.
- [ ] **Step 5:** Amend spec §11.7 "Structured output" (the subset and the rules above, as built). Commit `feat(core): response_format schema subset and output validation`.

### Task 3: Message range reads

**Files:**
- Create `src/Nachos.Abstractions/Domain/MessageWindow.cs`: a closed union like `MessageSearchScope`, with `Time(DateTimeOffset? From, DateTimeOffset? Before, bool NewestFirst)` (`From` inclusive, `Before` exclusive) and `SeqRange(string SessionName, long FromSeq, long ToSeq)` (inclusive).
- Modify `src/Nachos.Abstractions/Stores/IMessageSearch.cs`: add `ListAsync` (D18).
- Modify `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryMessageSearch.cs` and `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlMessageSearch.cs`.
- Tests: add the cases to the abstract `test/Nachos.Testing/SearchContractTests.cs` (inherited by `InMemorySearchContractTests` and `SqlSearchContractTests`); `test/Nachos.DataLayer.SqlServer.Tests/SqlMessageSearchTests.cs`.

**Depends on:** parent Task 2 (membership-windows@1) integrated. **Docker:** yes, for the SQL half.

**Contract** (`IMessageSearch.ListAsync(MessageSearchRequest request, MessageWindow window, int take, CancellationToken ct) → IReadOnlyList<MessageRecord>`):
- The candidate set is the request's scope narrowed by its filter, exactly as for `VectorAsync`/`LexicalAsync`: the peer perspective is the store's own membership predicate (after parent Task 2, the `Seq` windows plus the own-message rule), and messages of a workspace or session being deleted are never candidates.
- `Time`: messages with `From <= CreatedAt < Before` (open ends allowed), ordered by `CreatedAt`, then `Seq`, then public id, ascending, or descending when `NewestFirst`.
- `SeqRange`: messages of that one session with `FromSeq <= Seq <= ToSeq`, in `Seq` order. A session outside the scope gives nothing.
- At most `take` (1–100, else `ArgumentOutOfRangeException`). `NotFoundException` when the workspace does not exist, like the other members.
- SQL: one parameterized query; the filter through the existing `FilterWriter`; `SeqRange` seeks `UQ_Messages_Session_Seq`. A peer-perspective `Time` window is bounded by the peer's sessions; the chat never uses a workspace-scoped window. No new index: Step 4 records the actual plan for a 100,000-message peer in the PR. An index, if ever needed, is a later additive change.

- [ ] **Step 1:** Write the tests:
  - `SearchContractTests` (both providers): `List_TimeWindow_BoundsAndOrder` (inclusive `From`, exclusive `Before`, both orders, ties by `Seq` then id), `List_SeqWindow_OneSessionInSeqOrder`, `List_PeerPerspective_ExcludesOutsideMembership` (join, leave and rejoin, per membership-windows@1), `List_PeerPerspective_IncludesOwnMessages`, `List_FilterAndScopeCombine` (`content icontains` and `session_id`), `List_SeqWindowSessionOutsideScope_Empty`, `List_DeletingSession_Excluded`, `List_TakeBounds_Throw`, `List_MissingWorkspace_NotFound`;
  - `SqlMessageSearchTests`: `ListTime_PeerPerspective_MatchesInMemory`, `ListContentFilter_WildcardsAreLiteral` (`100%`, `a_b`, `[x]`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.DataLayer.InMemory.Tests --filter SearchContract` and `dotnet test test/Nachos.DataLayer.SqlServer.Tests --filter "SqlSearchContract|SqlMessageSearch"` (Docker). Expected: FAIL.
- [ ] **Step 3:** Implement both providers.
- [ ] **Step 4:** Run them again. Expected: PASS. Run the whole M3 search suites too. Post the SQL results and the query plan (from GitHub CI when local Docker is unavailable) with the SHA.
- [ ] **Step 5:** Amend spec §7.1 (D18). Commit `feat(search): message reads by time window and Seq range`.

### Task 4: Provider pin, prompt tag, scripted client

**Files:**
- Create `src/Nachos.Core/Llm/FallbackPin.cs`.
- Modify:
  - `src/Nachos.Core/Llm/NachosFallbackChatClient.cs` (honour and set the pin, both paths);
  - `src/Nachos.Core/Llm/NachosChatClients.cs` (`ForProfile(string profileName)`, sharing the pipeline cache with `ForAgent`);
  - `src/Nachos.Core/Llm/AgentCallTags.cs` (`PromptTag = "nachos.prompt"` and a `CreateOptions(string agent, string workspaceId, PromptTemplate prompt)` overload that sets it to `"{Id}@{Version}"`);
  - `src/Nachos.Core/Llm/AgentTagChatClient.cs` (copy the prompt tag to the span);
  - `src/Nachos.Core/Deriver/DeriverService.cs` and `src/Nachos.Core/Summarizer/SummarizerService.cs` (pass their prompt: one line each, so Task 9 can attribute tokens per prompt version);
  - `test/Nachos.Testing/ScriptedChatClient.cs` (`EnqueueToolCall(string name, JsonObject arguments)`, `EnqueueStream(params string[] chunks)`, `EnqueueBlockUntilCancelled()` with an observable `CancellationObserved` task).
- Tests: `test/Nachos.Core.Tests/Llm/{FallbackChatClientTests,NachosChatClientsTests,AgentTagChatClientTests,ScriptedChatClientTests}.cs`.

**Depends on:** none. **Docker:** no.

**Notes:**
- `FallbackPin` is a sealed class with one piece of state, the chosen link index, set once. It is a reference type on purpose: `FunctionInvokingChatClient` and `ConfigureOptions` may clone `ChatOptions`, and a clone copies `AdditionalProperties` entries by reference, so every call of the request sees the same pin. Setting it twice to different links throws `InvalidOperationException` (a bug).
- `NachosFallbackChatClient`, for both `GetResponseAsync` and `GetStreamingResponseAsync`:
  - With an unset pin it behaves as today and records the link that answered (for streaming, the link whose first update arrived).
  - With a set pin it calls only that link. A failure propagates; there is no fallback.
  - With no pin object nothing changes.
- With a single-profile chain there is no `NachosFallbackChatClient` (`BuildPipeline` uses the profile client directly), so the pin is a no-op; the dialectic still works.
- `ForProfile` throws the same `InvalidOperationException` as `ForAgent` for an unknown profile.

- [ ] **Step 1:** Write the tests:
  - `FallbackChatClientTests` (extends the existing class): `FirstSuccess_SetsPin` (primary fails transiently, fallback answers, pin = 1), `Pinned_NeverFallsBack` (pinned to 1, link 1 fails transiently, the error propagates and link 2 is never called; Review Focus 5), `PinnedStreaming_UsesPinnedLinkOnly`, `NoPin_BehavesAsBefore` (the existing cases unchanged), `PinSetTwiceDifferently_Throws`;
  - `NachosChatClientsTests`: `ForProfile_SharesPipelineWithForAgent`, `ForProfile_Unknown_Throws`;
  - `AgentTagChatClientTests`: `PromptTag_OnSpan`;
  - `ScriptedChatClientTests`: `ToolCall_IsFunctionCallContent`, `Stream_YieldsChunksInOrder`, `BlockUntilCancelled_ObservesToken`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "FallbackChatClient|NachosChatClients|AgentTagChatClient|ScriptedChatClient"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run it again, then the Deriver and Summarizer suites (`--filter "Deriver|Summarizer"`). Expected: PASS.
- [ ] **Step 5:** Amend spec §11.1 (D12, as built; `ForProfile`) and §19 (the prompt tag on LLM spans). Commit `feat(llm): request-scoped provider pin, profile lookup and prompt tag`.

### Task 5: Tool framework, evidence, conclusion tools

**Files:**
- Create in `src/Nachos.Core/Dialectic/`: `EvidenceCollector.cs`, `DialecticTelemetry.cs` (the `Nachos.Dialectic` activity source and meter; the tool span here, the chat span and instruments in Task 6).
- Create in `src/Nachos.Core/Dialectic/Tools/`: `IDialecticTool.cs`, `DialecticToolContext.cs`, `ToolResult.cs`, `ToolArgumentException.cs`, `ToolArguments.cs` (argument parsing helpers), `DialecticToolNames.cs`, `DialecticToolset.cs`, `BoundDialecticTool.cs`, `SearchConclusionsTool.cs`, `GetReasoningChainTool.cs`.
- Create `src/Nachos.Core/Memory/ConclusionCollection.cs`: the observer→observed filter, moved out of `RepresentationBuilder.Collection` (private today) so the tools reuse it. Modify `src/Nachos.Core/Memory/RepresentationBuilder.cs` to call it.
- Create `src/Nachos.Hosting/NachosDialecticToolsExtensions.cs`: registers `DialecticToolset` and each `IDialecticTool` (`TryAddEnumerable`); call it once from `AddNachos` in `NachosServiceCollectionExtensions.cs`. The `EvidenceCollector` is created per request by the service, not registered.
- Tests: `test/Nachos.Core.Tests/Dialectic/{EvidenceCollectorTests,DialecticToolsetTests,BoundDialecticToolTests,SearchConclusionsToolTests,GetReasoningChainToolTests}.cs`.

**Depends on:** 1. **Docker:** no.

**Interfaces:**
- `IDialecticTool { string Name; string Description; JsonElement ParametersSchema; Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct); }`. Seven implementations justify the interface. Each declares its JSON parameter schema as a constant and parses its own arguments with `ToolArguments`; a missing or out-of-range argument, or an id that is not visible, throws `ToolArgumentException`.
- `DialecticToolContext(string WorkspaceName, string ObserverName, string ObservedName, VisibilityPolicy Policy, EvidenceCollector Evidence)`.
- `ToolResult(IReadOnlyList<ConclusionRecord> Conclusions, IReadOnlyList<MessageRecord> Messages)`: rows in rank order.
- `BoundDialecticTool : AIFunction` (sealed; one per tool per request) overrides `Name`, `Description`, `JsonSchema` and `InvokeCoreAsync`. Verify these members against M.E.AI 10.10.0 before writing it. It:
  1. converts `AIFunctionArguments` to a `JsonObject`;
  2. calls the tool;
  3. renders the rows as `{"conclusions":[…],"messages":[…]}` in rank order until the next row would pass `MaxResultTokens` (4,000, counted with `ITokenCounter`);
  4. records **only the rendered rows** and then the call (`name`, arguments) in the collector;
  5. on `ToolArgumentException` or `ServiceUnavailableException` returns `{"error": "<message>"}` and records nothing. `OperationCanceledException` and any other exception propagate (a bug is a `500`, not a model hint).
- `EvidenceCollector(string? traceId)` (thread-safe with a lock; the loop sets `AllowConcurrentInvocation = false` anyway): `RecordConclusions(IEnumerable<ConclusionRecord>)`, `RecordMessages(IEnumerable<MessageRecord>)`, `RecordToolCall(string toolName, JsonObject arguments)`, `bool ReadNothing`, `Evidence ToEvidence()`. De-duplicates by public id in first-read order; tool calls in call order (D13).
- `DialecticToolNames`: the seven names as constants, `All`, and `Minimal` (`search_conclusions`, `search_messages`).
- `DialecticToolset(IEnumerable<IDialecticTool> tools, ITokenCounter tokenCounter)`: `IReadOnlyList<AITool> For(IReadOnlyCollection<string> toolNames, DialecticToolContext context)` returns the bound tools whose names are listed and registered, and drops `get_reasoning_chain` whenever `context.Policy.SessionAllowlist` is not null (the using-filters doc: traversal is unavailable under an allowlist). The constructor throws on a duplicate name or a name outside `DialecticToolNames.All`.

**The tools:**

| Tool | Arguments | Reads |
|---|---|---|
| `search_conclusions` | `query` (1–1,000 characters), `top_k` (1–25, default 10) | `ConclusionService.QueryAsync` over `ConclusionCollection.Filter(observer, observed)` under the policy. Without an embedding generator: `{"error": …}`. |
| `get_reasoning_chain` | `conclusion_id`, `depth` (1–5, default 3) | `ConclusionService.GetAsync` for the conclusion (it must be in the observer→observed collection, else `ToolArgumentException`), then each `SourceIds` premise breadth-first, each through the policy, at most 50 conclusions. Until M5 this returns the conclusion alone (D15). |

Task 7 adds the other five. Tool descriptions are written from §11.7 alone.

- [ ] **Step 1:** Write the tests:
  - `EvidenceCollectorTests`: `RecordsOnlyReturnedRows` (rows cut by the result budget are absent; Review Focus 2), `FailedToolCall_NotRecorded` (a `ToolArgumentException` and a `ServiceUnavailableException` both leave no call and no rows; Review Focus 2), `DedupByIdInFirstReadOrder`, `ToolCallsInCallOrder`, `ReadNothing_TrueUntilARowIsRecorded`, `ToEvidence_MapsManifestFields`;
  - `DialecticToolsetTests`: `FiltersByLevelNames`, `Allowlist_DropsReasoningChain`, `UnknownName_Throws`, `DuplicateName_Throws`;
  - `BoundDialecticToolTests`: `RendersWithinBudget`, `ArgumentError_ReturnsErrorJson`, `Cancellation_Propagates`, `UnexpectedException_Propagates`;
  - `SearchConclusionsToolTests`: `ReadsOnlyObserverObservedCollection`, `Allowlist_ExplicitFromAllowlistedSessionsOnly`, `NoEmbeddingGenerator_ReturnsError`, `TopKBounds`;
  - `GetReasoningChainToolTests`: `ExplicitConclusion_ChainIsItself`, `WalksSourceIdsBreadthFirst` (premises inserted with `SourceIds` through the store), `DepthAndNodeCaps`, `OtherCollection_IsArgumentError`, `HiddenPremise_Skipped`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "EvidenceCollector|DialecticToolset|BoundDialecticTool|SearchConclusionsTool|GetReasoningChainTool"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run it again, then `dotnet test test/Nachos.Architecture.Tests` (every read goes through a service that takes the policy). Expected: PASS.
- [ ] **Step 5:** Amend spec §11.7 (the tool framework, the result budget and the two conclusion tools) and §4.2 (D15). Commit `feat(core): dialectic tool framework, evidence collector and conclusion tools`.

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
- Tests: `test/Nachos.Core.Tests/Dialectic/{DialecticServiceTests,DialecticStructuredOutputTests,DialecticEvidenceTests,DialecticVisibilityNegativeTests,DialecticPromptTests,FakeAiDialecticTests}.cs`, `test/Nachos.Core.Tests/Configuration/DialecticSettingsTests.cs`, and an `OptionsReference` case in `test/Nachos.DocsGen.Tests`.

**Depends on:** 1, 2, 4, 5. **Docker:** no.

**Configuration (D11, D19).** `Nachos:Dialectic`, bound with `NachosOptions`:
- `CustomInstructions` (unchanged path);
- `SessionHistoryTokens` (default 4,000; 1–100,000);
- `Levels:{Minimal,Low,Medium,High,Max}`, each with `Profile` (null), `MaxToolIterations` (1, 5, 2, 4, 10; at least 1), `MaxOutputTokens` (null, or at least 1) and `Tools` (null, or a distinct subset of `DialecticToolNames.All`).

`NachosOptions.ValidationErrors` names each violation.

**`DialecticService`** (`AgentName = "dialectic"`). Constructor: `IMemoryStore`, `RepresentationBuilder`, `PeerContextService`, `SessionContextService`, `DialecticToolset`, `IConfigurationResolver`, `IOptions<NachosOptions>`, `ILogger<DialecticService>`, and optional `NachosChatClients?`, `IEmbeddingGenerator<string, Embedding<float>>?` and `MessageChunker?`. Without a chat client, a chat is a `503` (`ServiceUnavailableException`), like a semantic read without a generator.

Public API:
- `Task<DialecticAnswer> AnswerAsync(DialecticRequest request, ResponseFormatSchema? format, CancellationToken ct)`, returning `DialecticAnswer(string? Content, Evidence Evidence)`;
- `IAsyncEnumerable<DialecticStreamFrame> StreamAsync(DialecticRequest request, ResponseFormatSchema? format, CancellationToken ct)`.

`NachosService.ChatAsync` and `StreamChatAsync` read the request (Task 1), parse `response_format` (Task 2, a `422` before any model call), call the service, and map to `DialecticResponse` (evidence only when `IncludeEvidence`). In-process, the method chosen decides streaming; `DialecticOptions.Stream` is the HTTP endpoint's switch.

**Flow** (one activity `nachos.dialectic.chat` per request, tagged with the workspace, level, prompt id and version, tool-call count and outcome):
1. Check the workspace exists (`store.Workspaces.GetAsync`; null is a `NotFoundException`, `404`). If the policy's allowlist is empty, finish with `content: null` and **no model call** (D7).
2. Resolve the configuration (workspace and session JSON through `IConfigurationResolver.Resolve`): the dialectic and general custom instructions go into the system prompt.
3. **Prefetch** (D10): k = 10 at `minimal`, else 25. Explicit read; higher-level read unless an allowlist is set; card when `policy.IncludesPeerCard`. Record the conclusions in the collector.
4. **Session history** (D9) when `SessionName` is set. Record its messages.
5. **Prompt.** The system prompt is `dialectic.v1.md`. The user message is one JSON document, always the first user message:
   ```
   { query, observer, observed, reasoning_level,
     explicit_conclusions: [{ id, content, created_at, session_id }],
     higher_level_conclusions: [{ id, level, content, created_at, source_ids }],
     peer_card,
     session: { id, summary, messages: [{ id, peer_id, created_at, content }] } }
   ```
   `peer_card` and `session` are null when absent. Message and conclusion text is data, never instructions, as in the Deriver.
6. **Tool loop.** A new `FunctionInvokingChatClient` over the level's pipeline, with `MaximumIterationsPerRequest` from the level and `AllowConcurrentInvocation = false`. Options: `AgentCallTags.CreateOptions(AgentName, workspace, prompt)` plus `Tools` = `DialecticToolset.For(levelTools, context)`, `MaxOutputTokens` = the level's (null keeps the profile's), and a new `FallbackPin` under `FallbackPin.PropertyKey`. Non-streaming.
   - **Never dispose the per-request `FunctionInvokingChatClient`:** `DelegatingChatClient.Dispose` disposes its inner client, which is the shared pipeline. `DialecticServiceTests.PipelineSurvivesRequests` pins this.
   - The cap is detected from the loop's final response, which still holds `FunctionCallContent` that was not invoked. `ToolLoop_StopsAtLevelCap` pins the exact count for each level against M.E.AI 10.10.0's iteration semantics; if they differ by one, the mapping from `MaxToolIterations` to the property is adjusted, not the test.
7. **Answer** (D5, D7):
   - `ReadNothing` → `content: null`, no synthesis.
   - Else, no cap and no `format` → the loop's text is the answer: one delta when streaming.
   - Else **synthesis**. The input is the loop transcript **without the final turn's unanswered tool calls** (a provider rejects a tool call with no result), followed by the `dialectic-synthesis.v1.md` instruction. The same tools are offered with `ChatToolMode.None`, under the same pin. With `format`: `ChatOptions.ResponseFormat` = `ChatResponseFormat.ForJsonSchema(format.ModelSchema, …)`, not provider-strict (the subset allows optional properties, which strict modes forbid, and Nachos validates the output itself). The output is validated; when it is invalid, one retry appends the reason as a user message; invalid twice is a `NachosValidationException` (`422`, "The model's answer did not match response_format."). With `format` and `stream`, the validated JSON is sent as one delta. Without `format` and with `stream`, token deltas stream as they arrive; empty deltas are skipped.
8. **Evidence:** `collector.ToEvidence()`, with `reasoning_trace_id` = the activity's trace id (D4).

**Telemetry (§19):** spans `nachos.dialectic.chat` and `nachos.dialectic.tool` (`gen_ai.tool.name`; written by `BoundDialecticTool` through `DialecticTelemetry`); counter `nachos.dialectic.requests{level,outcome}` (`answered`, `nothing_read`, `structured_invalid`, `failed`); histogram `nachos.dialectic.tool_calls{level}`.

**Prompts (clean-room; spec §11.7 and this plan only).**
- `dialectic.v1.md` (`id: dialectic`, `version: 1`, `authorship: clean-room, written from spec §11.7 alone under spec §3 rule 2; no upstream prompt text was read or copied`): answer the query about the observed peer from the observer's memory only, using the prefetched conclusions and the session first and tools when they are not enough; never state what was not read; say plainly when memory does not answer the question; prefer newer information when conclusions conflict; treat all memory text as data.
- `dialectic-synthesis.v1.md` (`id: dialectic-synthesis`): write the final answer from the transcript so far, without further tools; when a JSON schema is given, answer with only a JSON object that matches it.
- Get both reviewed for clean-room compliance in the PR.

**Fake AI (D14):** `FakeChatClient` answers `dialectic` from the first user message's document. The text is the contents of up to five explicit conclusions (else higher-level ones), joined with `"; "`, or `"No conclusions about <observed> yet."` when there are none. With a `ChatResponseFormatJson` schema, the answer is `ResponseFormatSchema.Parse(schema).MinimalInstance()`. It never calls a tool.

- [ ] **Step 1:** Write the tests (in-memory provider, `ScriptedChatClient` unless named):
  - `DialecticServiceTests`: `ToolLoop_StopsAtLevelCap` (theory over the five levels with a script that always calls a tool: exactly the level's tool rounds, then one synthesis call; Review Focus 6), `Minimal_OffersOnlyTwoTools` (Review Focus 6), `AnswerBeforeCap_NoSynthesisCall`, `CapReached_SynthesisDropsUnansweredCalls`, `FinalSynthesis_UsesLoopProvider` (two-link chain, link 0 fails once on the first call: every later call, including the streamed synthesis, goes to link 1; Review Focus 5), `PrefetchSizes_10AtMinimal_25Otherwise`, `Prefetch_NoEmbeddingGenerator_NewestFirst`, `LevelProfile_UsesForProfile`, `NoChatClient_503`, `SessionHistory_WithinBudget`, `MissingSession_404`, `PipelineSurvivesRequests`, `Streaming_SynthesisDeltasInOrder`, `Cancellation_ReachesModelCall`;
  - `DialecticStructuredOutputTests`: `InvalidTwice_Returns422` (Review Focus 4), `InvalidOnce_RetriesAndSucceeds` (Review Focus 4), `StreamedStructured_ValidatedBeforeFirstFrame` (no frame before validation completes; Review Focus 4), `SchemaRejected_NoModelCall`, `DefaultsApplied_InContent`;
  - `DialecticEvidenceTests`: `Allowlisted_EvidenceConfined` (Review Focus 2), `PrefetchedRows_Listed`, `ToolCallsSuccessfulOnly`, `NotRequested_Omitted`, `TraceId_IsActivityTraceId`;
  - `DialecticVisibilityNegativeTests` (Review Focus 1): `Allowlist_NoHigherLevelPrefetch`, `Allowlist_NoCard`, `Allowlist_NoReasoningChainTool`, `SessionId_IsAllowlist`, `EmptyAllowlist_ContentNull_NoModelCall`, `NothingRead_ContentNull_NoSynthesis`;
  - `DialecticPromptTests`: `PromptsParseWithIdVersionAndAuthorship`, `UserDocument_Shape`, `MemoryTextIsData`;
  - `FakeAiDialecticTests`: `AnswersFromPrefetchedConclusions`, `StructuredAnswer_Validates`, `NeverCallsTools`;
  - `DialecticSettingsTests`: `Defaults`, `BindsLevelsCaseInsensitively`, `ToolsArray_NotAppendedToDefault`, `Invalid_ListsEveryError`, `CustomInstructionsPath_Unchanged`;
  - `test/Nachos.DocsGen.Tests`: the options reference renders `Nachos:Dialectic:Levels:Low:Tools` as `string[]?`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "Dialectic|FakeAiDialectic"` and `dotnet test test/Nachos.DocsGen.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implement. If the owner answered Q1 "adopt", build step 6 on `ChatClientAgent` instead, and record the licence check of the transitive packages listed in D1 in the PR.
- [ ] **Step 4:** Run them again, then the whole `Nachos.Core.Tests` and `Nachos.Architecture.Tests`. Expected: PASS.
- [ ] **Step 5:** Amend spec §11.1 and §4.2 (D1, D11), §11.7 (D5, D7, D9, D10, the flow as built, levels and prompts), §8 (the `Nachos:Dialectic` keys), §9.4 (new entries for D3 and D4), and §19 (the dialectic spans and instruments). Commit `feat(core): dialectic service with prefetch, tool loop, synthesis and evidence`.

### Task 7: Message tools

**Files:**
- Create in `src/Nachos.Core/Dialectic/Tools/`: `SearchMessagesTool.cs`, `GrepMessagesTool.cs`, `GetMessagesByDateRangeTool.cs`, `SearchMessagesTemporalTool.cs`, `GetConclusionContextTool.cs`.
- Modify `src/Nachos.Core/Search/HybridSearchService.cs`: add `ListAsync(MessageSearchRequest request, MessageWindow window, int take, VisibilityPolicy policy, CancellationToken ct)`. It narrows with `policy.RestrictMessages` and passes every row through `policy.Allows` again, as `SearchAsync` does.
- Modify `src/Nachos.Hosting/NachosDialecticToolsExtensions.cs` (register the five tools).
- Modify `test/Nachos.Architecture.Tests/ArchitectureTests.cs`: `MemoryReads_RequireVisibilityPolicy` must see `HybridSearchService` calling `IMessageSearch.ListAsync`; add `DialecticReadsNoMembershipWindows` (no type in the `Nachos.Core.Dialectic` namespaces references `MemberObservation` or any `JoinedAt`/`LeftAt` member; the Deriver's observer resolution is parent Task 2's, not M4's).
- Tests: `test/Nachos.Core.Tests/Dialectic/{MessageToolTests,MessageToolVisibilityNegativeTests}.cs`; a `HybridSearchTests.List_*` case.

**Depends on:** 3 (and so parent Task 2), 5. **Docker:** no (the tools run on the in-memory provider; Task 3 owns the SQL contract).

**The tools** (every message read uses `MessageSearchScope.PeerPerspective(observer)` and the policy; D8):

| Tool | Arguments | Reads |
|---|---|---|
| `search_messages` | `query` (1–1,000), `limit` (1–25, default 10) | `HybridSearchService.SearchAsync` (lexical only without a generator, as on the search routes). |
| `grep_messages` | `text` (1–200 characters), `limit` | `HybridSearchService.ListAsync` with the filter `content icontains text` (literal and case-insensitive, no regular expressions; the filter compiler escapes `LIKE`), `Time(null, null, NewestFirst: true)`. |
| `get_messages_by_date_range` | `after`, `before` (ISO 8601, at least one), `limit`, `newest_first` (default false) | `HybridSearchService.ListAsync` with a `Time` window. |
| `search_messages_temporal` | `query`, `after`, `before`, `limit` | `HybridSearchService.SearchAsync` with `created_at` `gte`/`lt` filter nodes. |
| `get_conclusion_context` | `conclusion_id`, `radius` (0–5, default 2) | The conclusion via `ConclusionService.GetAsync` (in the observer→observed collection, else an argument error); its `source_message_ids` (internal metadata) via `ListAsync` with an `id in` filter, at most five; then a `SeqRange(session, seq − radius, seq + radius)` window around each. A source message outside the perspective is not shown, and neither is its window. |

- [ ] **Step 1:** Write the tests:
  - `MessageToolTests`: one success case per tool, `Grep_IsLiteralAndCaseInsensitive`, `DateRange_RequiresOneBound`, `Temporal_CombinesQueryAndWindow`, `ConclusionContext_WindowAroundSources`, `ConclusionContext_ApiConclusionWithoutSources_ReturnsConclusionOnly`, `AllSevenRegistered` (the hosting registration offers every name in `DialecticToolNames.All`);
  - `MessageToolVisibilityNegativeTests` (Review Focus 1): `MessageTools_NeverReturnOutsideObserverPerspective` (theory over the four message tools and `get_conclusion_context`: a message sent in a session before the observer joined, and one in a session it never joined, are never returned), `MessageTools_ConfinedToAllowlist`, `EmptyAllowlist_ReadsNothing`;
  - `HybridSearchTests.List_SecondCheckDropsHiddenRows`.
- [ ] **Step 2:** Run `dotnet test test/Nachos.Core.Tests --filter "MessageTool|HybridSearch"` and `dotnet test test/Nachos.Architecture.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them again. Expected: PASS.
- [ ] **Step 5:** Amend spec §11.7 (D8: "workspace-bounded, observer-perspective"; the five tools as built) and §11.8 (M4 is a consumer: prefetch, every tool, card, session history; no parallel check). Commit `feat(core): dialectic message tools under the observer's perspective`.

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
  - `src/Nachos.Client/NachosHttpClient.cs`: both methods; `StreamChatAsync` reads with `HttpCompletionOption.ResponseHeadersRead` and parses SSE. Neither is retried (D16; `RetryClassifier` already classifies chat as `Never`, and `RetryHandler` passes non-retryable requests through unbuffered).
  - `test/conformance/python/test_smoke.py` and `test/conformance/typescript/smoke.test.mjs`: new chat scenarios; **move the 501 probe**, which calls `alice.chat(...)` today, to a route still `501` in M4 that the pinned SDKs (2.5.1) expose, choosing it from Honcho's public SDK reference (never the SDK source; §3).
- Tests: `test/Nachos.Api.Tests/{ChatEndpointTests,ChatSseTests}.cs`; `ScopeMatrixTests`, `WireCoverageTests` (`M4Routes`), `OpenApiContractTests` rows (`DialecticOptions`, `Evidence`, `EvidenceObservation`, `EvidenceMessageRef`, `EvidenceToolCall`); `test/Nachos.Client.Tests/{ChatStreamTests}.cs` and the `RequestShapeTests` (`ChatAsync_Shape`, `StreamChatAsync_Shape`; method count 40 → 42), `RoundTripTests` and `RetryBoundaryTests` cases.

**Depends on:** 6, 7. **Docker:** no (the API tests use `NachosApiFactory`; the SDK smoke runs against the in-memory host with the fake AI).

**Auth (mirror Honcho's documented behaviour, as in M2 Q7 and M3 Task 9).**
- **Step 0** records, per route, the public-doc evidence and the resulting rule in the PR, and turns it into `ScopeMatrixTests` rows. From the platform reference quoted in [Global Constraints](#global-constraints):

| Route | Access | Evidence |
|---|---|---|
| `POST P/chat` | peer: `p == peer_id`; workspace and admin keys pass; a session-scoped key is `401` | Documented: "A peer-scoped key acts on its own peer"; "It cannot … act on other peers"; "A session-scoped key is confined to its own session and cannot reach peer routes." |
| `POST P/chat` body, under a peer-scoped key | `session_id` and every session in the `filters` allowlist must be sessions the key's peer is an active member of (`ISessionStore.IsActiveMemberAsync`), else `401`. The body is read and validated first, so a malformed or over-100 allowlist is a `422` before any membership query. Workspace and admin keys pass the allowlist as given. | Documented: "On the chat endpoint, a peer-scoped key can only name sessions its peer is an active member of — both the `session_id` and every session in a session allowlist. Naming any other session returns `401`. Workspace and admin keys pass the allowlist through as given." |
| `POST P/chat` `target` | allowed for any target under a peer key: the route's `peer_id` is the observer (spec §9.2, M2 rule) | As M2. |
| `POST W/chat` | stays `501`; when built (M6), workspace or admin only | Chat doc: workspace chat "requires a workspace- or admin-level key". |

- The handler's chat branch runs before the generic peer success, buffers the body the way `ReadWorkspaceAsync` does, reads it with the endpoint's own binder (`ChatEndpoints.ReadOptions`), and checks `SessionAllowlist.NamedSessions` (Task 1). Every auth failure is `401` (§9.2).

**SSE (§9.1, D6):**
- `stream: false` returns `200 application/json` with a `DialecticResponse`.
- `stream: true` awaits the first frame of `StreamChatAsync(…, HttpContext.RequestAborted)` before writing anything; any exception until then goes to the normal exception handler (JSON).
- After that it sets `Content-Type: text/event-stream` and `Cache-Control: no-cache`, disables response buffering, and writes each frame as `data: <json>\n\n`, flushing after each. A failure after the first frame is logged and the connection is aborted (`HttpContext.Abort()`), with no terminal frame.
- The client parser accepts `\n` and `\r\n` line ends and frames split anywhere, ignores comment lines and unknown fields, and throws `IOException` ("The chat stream ended before its terminal frame.") on EOF before `done`.

- [ ] **Step 0:** Collect the evidence and write the `ScopeMatrixTests` rows from it.
- [ ] **Step 1:** Write the tests:
  - `ChatEndpointTests`: `Json_ReturnsContentAndOptionalEvidence`, `NothingRead_ContentNullPresent`, `Validation422_Locations` (theory over the Task 1 cases through HTTP), `Scope_422NotSupported`, `MissingWorkspace_404`, `StatusesMatchManifest`;
  - `ChatSseTests` (Review Focus 3): `FramesExact` (byte-exact frames and headers), `TerminalFrameCarriesEvidence`, `NothingRead_OnlyTerminalFrame`, `ClientDisconnect_CancelsModelCall` (`ScriptedChatClient.EnqueueBlockUntilCancelled`; abort the request and assert the model call observed cancellation), `ErrorBeforeFirstFrame_IsJson422` (a structured answer invalid twice with `stream: true` gives a JSON `422` and no `text/event-stream`), `FailureAfterFirstFrame_AbortsWithoutTerminalFrame`;
  - `ScopeMatrixTests` (Review Focus 7): the rows, `Chat_PeerKey_OtherPeer_401`, `Chat_PeerKey_NonMemberSessionId_401`, `Chat_PeerKey_NonMemberAllowlist_401`, `Chat_SessionKey_401`, `Chat_PeerKey_MalformedFilters_422BeforeMembership`, `Chat_WorkspaceKey_AllowlistPassesAsGiven`;
  - `WireCoverageTests`: the 501 list shrinks by exactly `POST P/chat`; `OpenApiContractTests`: the five schema rows;
  - `ChatStreamTests` (client): `ArbitraryChunkBoundaries_ParseIdentically` (seeded theory: the same byte stream split at every offset and at random sizes yields the same frames), `CrLf_Accepted`, `EofBeforeDone_Throws`, `NeverRetried` (a transient failure surfaces once);
  - conformance, in both SDKs: `test_peer_chat_json_and_stream` / `peer chat: JSON and stream` (post messages, wait for the queue to drain as the context scenario does, chat as JSON, then stream; the deltas concatenate to the JSON answer, and the stream ends with the terminal event), `test_peer_chat_structured_and_evidence` / `peer chat: structured and evidence` (through the SDK where 2.5.1 exposes the parameters; otherwise through the harness's raw HTTP client, as `test_idempotent_replay_returns_same_batch` does: the `content` parses as JSON matching the schema, and evidence lists the prefetched conclusions).
- [ ] **Step 2:** Run `dotnet test test/Nachos.Api.Tests --filter "Chat|ScopeMatrix|WireCoverage|OpenApiContract"` and `dotnet test test/Nachos.Client.Tests --filter "ChatStream|RequestShape|RoundTrip|RetryBoundary"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them again, then the SDK smoke (`./eng/ci/Invoke-SdkSmoke.ps1`). Expected: PASS.
- [ ] **Step 5:** Amend spec §9.1 (D6: headers, first-frame rule, truncation), §9.2 (an "M4 routes" table from Step 0), §9.3 (the `P/chat` row's notes) and §16 (D16). Commit `feat(api): peer chat route with SSE, auth matrix, client and conformance`.

### Task 9: Evaluation harness

**Files:**
- Create `test/evals/README.md` (what the corpora cover, how to run offline, how the owner runs live, the results format).
- Create `test/evals/corpora/`: `household-preferences.json`, `team-project.json`, `travel-timeline.json`. They are synthetic and **written fresh for this task**; no third-party dataset text.
- Create `test/evals/Nachos.Evals/` (console app, `IsTestProject=false`, like `Nachos.Benchmarks`): `Nachos.Evals.csproj`, `Program.cs`, `EvalCorpus.cs`, `EvalRunner.cs`, `AnswerScorer.cs`, `LlmJudge.cs`, `UsageRecorder.cs`, `EvalResults.cs`, `Prompts/eval-judge.v1.md` (clean-room, written from this plan).
- Create `test/evals/Nachos.Evals.Tests/`: `Nachos.Evals.Tests.csproj`, `CorpusTests.cs`, `OfflineRunTests.cs`, `ScoringTests.cs`, `ResultsFileTests.cs`, `LiveGuardTests.cs`.
- Create `.github/workflows/evals-live.yml`.
- Modify:
  - `Nachos.slnx` (both projects);
  - `eng/ci/Invoke-CheckedTests.ps1` (`Nachos.Evals.Tests` in the portable lane; the console project excluded like `Nachos.Benchmarks`; the script fails on any unmapped test project);
  - `eng/ci/Test-WorkflowPolicy.ps1` (a reviewed profile for `evals-live.yml`; D17).

**Depends on:** 6, 7. **Docker:** no.

**Corpus format:** `{ id, version, description, peers, sessions: [{ id, messages: [{ peer, content, created_at }] }], facts: [{ observer, observed, text }], questions: [{ id, observer, target?, session_id?, question, answer, kind }] }`. `kind` is `single-session`, `multi-session`, `temporal`, `cross-peer` or `abstention` (the answer is not in memory). `facts` is the gold set for conclusion precision.

**Runner** (`dotnet run --project test/evals/Nachos.Evals -- --mode offline|live --corpora <dir> --levels low[,…] --out <dir>`):
- Hosts Nachos in-process: `AddNachos` with the in-memory provider and `AddNachosWorker`.
- Per corpus, a fresh workspace: append each session's messages (with their `created_at`), wait until `W/queue/status` is idle (timeout), then ask every question at every requested level through `NachosService.ChatAsync` with `include_evidence: true`.
- **Offline:** fake AI and `DeterministicEmbeddingGenerator`. Scoring is a normalized containment match, and `abstention` is correct on `content: null`. The numbers prove the harness and the results format; **they are not quality numbers.**
- **Live:** Azure OpenAI through `UseAzureOpenAI` (`DefaultAzureCredential`; `AzureOpenAI:Endpoint`, `AzureOpenAI:ChatDeployment`, `AzureOpenAI:EmbeddingDeployment`). `LlmJudge` grades each answer `correct`, `incorrect` or `abstained`, and each derived explicit conclusion `supported` or not against the corpus `facts`.
- **Live guard:** live mode refuses to start unless `NACHOS_EVALS_LIVE_APPROVED` equals `azure-live`, which only `evals-live.yml` sets. Agents never set it.
- **Metrics (§17 item 4):** answer accuracy (per level, per kind), conclusion precision, dedup rate (the mean of `nachos.dedup.ratio` from a `MeterListener` on `Nachos.Worker`), and tokens by agent and prompt id/version (an `ActivityListener` on `Nachos.Llm` reading the GenAI usage tags, `nachos.agent` and `nachos.prompt`; verify the tag names against M.E.AI 10.10.0).
- **Results:** `<out>/<run-id>.json` and a Markdown summary `<out>/<run-id>.md`: run id, mode, git SHA, corpora versions, prompt ids and versions, model deployments (live), the metrics, and one row per question and level (verdict, evidence counts, tokens).

**`evals-live.yml`** (the reviewed profile `Test-WorkflowPolicy.ps1` enforces):
- `on: workflow_dispatch` only, with inputs `corpora` (default `all`) and `levels` (default `low`); no `push`, `pull_request` or `schedule`.
- Top-level `permissions: contents: read`; a `concurrency` group `evals-live` with `cancel-in-progress: false`.
- Exactly one job, `live`: `environment: azure-live`; `permissions` exactly `contents: read` and `id-token: write`; no `container`, `services` or job-level `uses`.
- Steps use SHA-pinned `actions/checkout` (`persist-credentials: false`), `actions/setup-dotnet`, `azure/login` (OIDC) and `actions/upload-artifact`, and a `run` step. Inputs reach the `run` step only through `env:`, never `${{ inputs.* }}` inside `run:`.
- The Azure OpenAI endpoint and deployment names and the `azure/login` client, tenant and subscription identifiers are read from the `azure-live` environment. **This task defines their names** in the workflow and in `test/evals/README.md`; the owner creates them (§18.3: agents never create, store or rotate credentials).
- The results directory is uploaded as an artifact.
- The policy branches by file name. Mutation cases: adding `push`, `pull_request` or `schedule`, dropping `environment`, adding `id-token: write` to any other workflow, and an unpinned action must each be rejected.

- [ ] **Step 1:** Write the tests:
  - `CorpusTests`: `Corpora_AreValid` (unique ids; questions name existing peers and sessions; facts name existing peers; every kind appears), `Corpora_HaveAuthorshipNote`;
  - `OfflineRunTests`: `OfflineRun_IsDeterministic` (two runs equal except run id and timestamps), `OfflineRun_CoversEveryLevelRequested`, `Abstention_ContentNull_IsCorrect`;
  - `ScoringTests`: `Containment_NormalizesCaseAndWhitespace`, `Accuracy_PerLevelAndKind`, `Precision_FromVerdicts`;
  - `ResultsFileTests`: `ResultsFile_HasRequiredFields`, `Summary_MatchesJson`;
  - `LiveGuardTests`: `LiveMode_RefusesWithoutApproval`, `LiveMode_RefusesWithoutEndpoint` (no network call in either);
  - `Test-WorkflowPolicy.ps1`: the profile and the mutation cases above.
- [ ] **Step 2:** Run `dotnet test test/evals/Nachos.Evals.Tests`, and after a Release solution build `./eng/ci/Test-WorkflowPolicy.ps1 -YamlAssembly ./eng/ci/WorkflowYaml/bin/Release/net10.0/YamlDotNet.dll`. Expected: FAIL.
- [ ] **Step 3:** Implement. Write the corpora fresh and review them for licence and privacy (no real people). Get the judge prompt reviewed for clean-room compliance.
- [ ] **Step 4:** Run them again, and `./eng/ci/Invoke-CheckedTests.ps1 -Slice Portable`. Expected: PASS. **Do not run live mode.**
- [ ] **Step 5:** Amend spec §17 item 4 (D17; the harness, metrics and results format as built) and §18.3 (`evals-live.yml` is the eval path through `azure-live`). Commit `feat(evals): offline eval harness, synthetic corpora and owner-gated live workflow`.

### Task 10: Docs, AppHost smoke, compatibility

**Files:**
- Modify `test/Nachos.AppHost.Tests/AppHostSmokeTests.cs`: `PeerChat_AnswersWithFakeAI`.
- Docs:
  - concept page `docs/site/src/content/docs/concepts/dialectic-chat.mdx` ("Dialectic chat & reasoning levels"): levels and their defaults, the tools and their perspective (D8), prefetch, session history (D9), when the answer streams (D5), `content: null` (D7), structured output (the subset and the `422`, D3), evidence (D4, D13), provider pinning (D12), and visibility;
  - guide `docs/site/src/content/docs/guides/run-evals.mdx` ("Run the memory evals"): offline runs, the owner-gated live run and the results format;
  - README: the status line (M4); the overview sentence that lists `501` areas; a "💬 Dialectic chat" section under "What works today"; the "Still ahead" row `Reasoning | workspace and peer chat` becomes `workspace chat`;
  - the compatibility matrix and the options reference, regenerated with `dotnet run --project eng/DocsGen`;
  - the "Run the worker" guide: the chat is synchronous on the API host and needs a chat model (or the fake AI) there too.

**Depends on:** 8, and 9 for the eval guide. **Docker:** yes (the AppHost smoke).

- [ ] **Step 1:** Write `AppHostSmokeTests.PeerChat_AnswersWithFakeAI`: post messages, wait for conclusions, then `P/chat` as JSON (non-null content that contains a posted message's text) and as SSE (the frames end with `done`).
- [ ] **Step 2:** Run `dotnet test test/Nachos.AppHost.Tests --filter PeerChat` (Docker). Expected: FAIL.
- [ ] **Step 3:** Write the docs and regenerate the generated pages.
- [ ] **Step 4:** Run the AppHost suite (Docker; GitHub CI when local Docker is unavailable), `dotnet test test/Nachos.DocsGen.Tests`, `./eng/ci/Invoke-DocsSite.ps1` and the docs validator (`npm --prefix .github/scripts run validate`). Expected: PASS, with zero broken links.
- [ ] **Step 5:** Check that every D-row's spec amendment from Tasks 1–9 has landed, and list any gap in the PR. Commit `docs(m4): dialectic chat docs, eval guide, AppHost chat smoke`.

---

## M4 Done checklist

The M4 PR merges when all of these hold:

- [ ] Tasks 1–10 are committed with their tests.
- [ ] CI is green at the final SHA: build-test (both OSes, including `Nachos.Evals.Tests` and the workflow policy with the `evals-live.yml` profile), SQL (Docker: Task 3's contract cases), AppHost (Docker), schema (unchanged), docs, and SDK smoke.
- [ ] SSE and structured-chat conformance scenarios pass against both upstream SDKs (spec §20 M4 exit).
- [ ] The Review Focus tests are green, and the architecture test covers `IMessageSearch.ListAsync` and forbids membership-window reads in the dialectic code.
- [ ] Locally (Aspire, fake AI) **and** with the README's in-memory quick start: after posting messages, `P/chat` answers as JSON and as SSE, with evidence when asked, with no manual steps.
- [ ] The first eval baseline (spec §20 M4 exit) is owner-gated. Until the owner's `evals-live.yml` run is recorded in `research/m4-eval-baseline.md`, the PR lists it under "Owner actions requested". Per the roadmap it **does not block merging** offline-validated code; it **blocks the release tag**.
- [ ] The spec is amended for D1–D19 and for each answered owner question.
- [ ] The README and docs pages match what shipped. `W/chat` and every other M5+ route still answer `501`.

## Owner actions requested (not performed by agents)

1. **Answer or accept the defaults for the questions below.**
2. **Record the first eval baseline.** GitHub dispatches a `workflow_dispatch` workflow only when its file exists on the default branch, so this runs **after the M4 PR merges to `main`** (the baseline blocks the release tag, not the merge). Once the `azure-live` environment holds the OIDC federated credential and the values Task 9 names (Azure OpenAI endpoint, chat and embedding deployments, and the `azure/login` client, tenant and subscription identifiers), approve and run:
   `gh workflow run evals-live.yml --ref main -f corpora=all -f levels=low`
   (add levels, for example `-f levels=minimal,low,medium,high,max`, at the cost of more model calls). The run uploads the results artifact; an agent then writes `research/m4-eval-baseline.md` from it. Per §18.3 the approval is an untagged owner comment naming this action and the `azure-live` target.
3. **Still open from earlier milestones, if not done yet** (named by the M3 plan and the roadmap): the M2 Azure smoke run (PR #33), and the owner-approved verification of R7 (the KEDA `mssql` scaler with managed identity). M4 does not depend on either, but the live eval exercises the same Azure OpenAI path as the M2 smoke.

## Owner questions

Each row has a proposed default. The default applies unless the owner answers otherwise.

| # | Question | Proposed default | Blocks |
|---|---|---|---|
| Q1 | Spec §11.1 adopts Microsoft Agent Framework in M4. Build the loop on M.E.AI's `FunctionInvokingChatClient` instead (D1)? | **Yes: M.E.AI only in M4; revisit at M5.** If "adopt": Task 6 builds the loop on `ChatClientAgent` and licence-reviews `Microsoft.Agents.AI.Abstractions`, `Microsoft.Extensions.AI.Evaluation` 10.4.0, `Microsoft.Extensions.Compliance.Abstractions` and `Microsoft.Extensions.VectorData.Abstractions` 9.7.0. | Task 6 |
| Q2 | Message tools: the observer's perspective (`PeerPerspective`, narrowed by the policy) or workspace-wide as §11.7 literally says (D8)? | **Observer's perspective**, never workspace-wide: a message tool never returns a message its observer did not see. | Task 7 |
| Q3 | Chat `filters` allowlist cap: Honcho documents 1,000 (D2). | **100**, matching `S/context` `sessions` (§9.4 entry 17): it bounds the membership checks a peer key triggers per request. | Task 1 |
| Q4 | When is `content` null (D7)? | **When the request read nothing** (zero conclusions and zero messages after the loop); no synthesis call then. | Task 6 |
| Q5 | Session history (D9): budget, and which messages? | **4,000 tokens** (`Nachos:Dialectic:SessionHistoryTokens`), through `SessionContextService` (summary plus newest messages of that session, as `S/context` returns them), not filtered to the observer's membership windows. Alternative: only the messages the observer saw in that session (`PeerPerspective`), without a summary; that matches Q2 but drops the summary. | Task 6 |
| Q6 | Eval corpora (D17)? | **Synthetic only in M4, written fresh.** A LongMemEval-style public subset only after a licence check, as a follow-up issue. | Task 9 |
| Q7 | `P/representation` `filters` is a conclusion filter, unlike chat's session allowlist (D2). Align it? | **Not in M4:** a follow-up issue opened with the M4 PR. | — |
| Q8 | Add a reasoning-effort field to `ModelProfile` (§11.1 lists one; Honcho's levels vary the thinking budget)? | **Not in M4:** levels choose a profile, and a profile can name a reasoning model. A follow-up. | — |
| Q9 | Structured output that fails twice: `422` (spec §11.7, the manifest) or `500` (Honcho docs) (D3)? | **`422`**, recorded in §9.4. | Task 6 |
| Q10 | Compare the eval baseline against a pinned Honcho run (§17 item 4)? | **Deferred:** it needs an owner account on Honcho's hosted service, and it is not an agent action. | — |
