# Invariants

These rules must hold in every change to Nachos. Each one names the code that enforces it and the tests that prove it, and
says where no test does.

The [design spec](superpowers/specs/2026-10-07-nachos-design.md) describes the whole system, and the
[decision records](adr/README.md) explain choices that are easy to undo by accident. This file lists only rules that the
code upholds today. For reviews, see also [REVIEW.md](../REVIEW.md) and the
[security review instructions](../.github/instructions/nachos-security.instructions.md).

## How to use this file

- **Before a change:** find the invariants whose "Enforced by" files you touch, and read the tests they name.
- **When a rule changes:** change the code, the test and the entry here in the same pull request.
- **When you add a rule:** add an entry with the next free number, and name a test that would fail without the rule. Do
  not renumber or reuse old numbers.
- **When no test proves a rule:** write "No test covers this directly."

### What "Providers" means

Nachos has two stores, in-memory and SQL Server. Most store rules are tested once, in an abstract class under
`test/Nachos.Testing/`, and run against both:

| Provider | Test classes | Needs Docker |
|---|---|---|
| In-memory | `test/Nachos.DataLayer.InMemory.Tests/InMemory*ContractTests.cs` | No |
| SQL Server | `test/Nachos.DataLayer.SqlServer.Tests/Sql*ContractTests.cs` | Yes |

- **Both** means that the named test runs against both stores.
- **In-memory** means that the named test uses the in-memory store only.
- **SQL Server** means that the rule or its named test exists only for that provider.
- **None** means that no store is involved.

## Visibility

### INV-1: A session allowlist shows only messages, summaries and explicit conclusions of the listed sessions, and an empty allowlist shows nothing.

Derived conclusions and peer cards mix sessions, so an allowlist hides them. A request can narrow the caller's access but
never widen it.

- **Enforced by**
  - `src/Nachos.Core/Memory/VisibilityPolicy.cs`: `Create`, `Narrow`, `Restrict`, `RestrictMessages`, `Allows`, `AllowsSession`, `IncludesPeerCard`
  - `src/Nachos.Core/Search/HybridSearchService.cs`: checks each message again after the store returns it
- **Proved by**
  - `test/Nachos.Core.Tests/Memory/VisibilityNegativeTests.cs`: `Representation_AllowlistedSession_ExcludesOthers`, `Representation_EmptyAllowlist_FailsClosed`, `Card_OmittedUnderAllowlist`, `Context_RequestNarrowing_NeverWidensAccess`
  - `test/Nachos.Core.Tests/Search/SearchVisibilityNegativeTests.cs`: `EmptyAllowlist_FailsClosed`, `Allowlist_NarrowsWorkspaceSearch`
  - `test/Nachos.Core.Tests/Dialectic/MessageToolVisibilityNegativeTests.cs`: `MessageTools_ConfinedToAllowlist`, `EmptyAllowlist_ReadsNothing`
  - `test/Nachos.Core.Tests/Dialectic/DialecticVisibilityNegativeTests.cs`: `Allowlist_NoHigherLevelPrefetch`, `Allowlist_NoCard`, `Allowlist_NoReasoningChainTool`, `EmptyAllowlist_ContentNull_NoModelCall`
  - `test/Nachos.Core.Tests/Dreaming/DreamToolsVisibilityTests.cs`: `EveryReadToolFiltersThroughPolicy`
- **Providers:** In-memory.
- **Limit:** on the session context route, an empty `sessions` value means that no list was given. A list there narrows the
  representation and the peer card, not the session's own messages and summary.

### INV-2: A message's `Seq`, not its date, decides whether another peer was a member when it arrived, both for observing the message and for a search from that peer's perspective.

The `observe_me` and `observe_others` settings then decide which members observe the message. A peer that leaves and
rejoins keeps its earlier windows. Messages that others sent in the gaps stay hidden from its perspective; its own do not.

- **Enforced by**
  - `src/Nachos.Abstractions/Observation/MemberWindow.cs`: `IsActiveAt`
  - `src/Nachos.Abstractions/Observation/ObserverRule.cs`: `Resolve`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Storage/MembershipWindows.cs`: `MembershipWindows`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/Membership.cs`: `Membership`
- **Proved by**
  - `test/Nachos.Testing/SearchContractTests.cs`: `Search_PeerPerspective_RespectsMembershipWindows`, `Search_PeerPerspective_Rejoining_KeepsEveryEarlierWindowAndHidesTheGaps`, `Search_PeerPerspective_AMessageArrivingInsideTheWindow_IsVisibleWhateverItsDate`
  - `test/Nachos.Testing/WorkQueueContractTests.cs`: `Append_ResolvesObserversAtMessageSeq_AndSnapshotsThem`, `Append_LeaveAndRejoin_ObserversAndPerspectiveSearchFollowTheSameWindows`
- **Providers:** Both.
- **Limit:** in a SQL Server database, dates still decide for messages stored by a build that did not record windows.

### INV-26: An observer never receives a fact that the deriver extracted from a model input holding a message that the observer could not read.

For this rule, an observer can read its own messages, the messages that arrived while it was a member (INV-2), and the target
messages that were stored with it as an observer. A model can word a fact with details from any message in its input. So
observers that can read the same messages share one model call, and the others get calls of their own. When that would take too
many calls, each target message gets one call, which shows only earlier messages that all its observers could read.

- **Enforced by**
  - `src/Nachos.Core/Deriver/ExtractionPlan.cs`: `Create`
  - `src/Nachos.Core/Deriver/DeriverService.cs`: `PlanAsync`, `ReadVisibleAsync`, `Validate`
- **Proved by**
  - `test/Nachos.Testing/DeriverVisibilityContractTests.cs`: `LateJoiner_GetsNoDetailSaidBeforeItJoined`, `RejoinedMember_GetsNothingFromItsGap_ButKeepsItsEarlierWindow`, `SameNamedObserverElsewhere_LendsNothing`, `MoreViewsThanTheBound_ServeEachObserverEachOfItsTargetsOnce_FromWhatItCouldRead`
  - `test/Nachos.Core.Tests/Deriver/DeriverVisibilityTests.cs`: `ManyViews_StayWithinTheBound_AndLeakNothing`, `FactCitingATargetOfAnotherCall_IsDropped`
- **Providers:** Both for the contract tests. In-memory for the others.
- **Limit:** conclusions stored before this rule existed are not checked again.

## Isolation

### INV-3: A read for one observer and observed pair returns only that pair's conclusions, and a dream reads, cites, replaces and writes only the conclusions and card of its own pair in its own workspace.

This covers representations, the chat tools and the dream tools. The message tools show a chat or a dream only what its
observer could have seen (INV-2). When a dream is limited to one session, its `search_messages` and
`get_recent_conclusions` tools show only that session.

Tombstones follow support, not pairs (INV-11). When a dream deletes a conclusion of its pair, a conclusion of another pair
that rested only on it would be tombstoned too.

- **Enforced by**
  - `src/Nachos.Core/Memory/ConclusionCollection.cs`: `Filter`
  - `src/Nachos.Core/Dialectic/Tools/GetReasoningChainTool.cs`: `InvokeAsync`
  - `src/Nachos.Core/Dialectic/Tools/GetConclusionContextTool.cs`: `InvokeAsync`
  - `src/Nachos.Core/Dreaming/Tools/DeleteConclusionsTool.cs`: `FindAsync`
  - `src/Nachos.Core/Dreaming/Tools/UpdatePeerCardTool.cs`: `FindAsync`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`: `TombstoneAsync`, `CreateAsync`, `LockLiveSourcesAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `Apply`, `IsSupported`
- **Proved by**
  - `test/Nachos.Testing/DreamIsolationContractTests.cs`: `ReadToolsReturnOnlyThePairsConclusions`, `ASessionScopeOrARestrictedPolicyNeverShowsAnotherSession`, `NoMutationToolAcceptsAnotherPairsOrWorkspacesConclusion`, `SearchMessagesShowsOnlyWhatTheObserverSawWhileAMember`, `CommitRefusesEveryForeignTargetAndSource`, `CommitRefusesAForeignReplacementAndCardSource`, `CommitWritesOnlyThePairsRowsAndCard`, `CommitRefusesARequestThatIsNotItsLeases`
  - `test/Nachos.Core.Tests/Dreaming/DreamToolsScopeTests.cs`: `SearchMessagesAndRecentConclusionsFilterBySession`
  - `test/Nachos.Core.Tests/Dialectic/GetReasoningChainToolTests.cs`: `ConclusionOfAnotherPair_IsUnavailableToBothTools`
  - `test/Nachos.Testing/ConclusionChainContractTests.cs`: `DerivedFromIsCollectionScoped`
  - `test/Nachos.Testing/MemoryContractTests.cs`: `FindNearest_RespectsThresholdAndSession`, `FindExact_MatchesLevelContentAndSession`
  - `test/Nachos.Testing/DreamStoreContractTests.cs`: `CommitDropsCreatedRowWithSourceFromAnotherCollection`
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `Chat_PeerKey_TargetOtherPeer_ObserverPerspectiveOnly`
- **Providers:** Both for the tests in `test/Nachos.Testing`. In-memory for the others.

### INV-4: An id from another workspace behaves like an id that does not exist, for reads and for writes.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlConclusionStore.cs`: `GetAsync`, `TombstoneAsync`, `CommitDerivationAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`: `GetAsync`, `TombstoneAsync`, `CommitDerivationAsync`
- **Proved by**
  - `test/Nachos.Testing/MemoryContractTests.cs`: `GetAndTombstone_ThroughAnotherWorkspace_SeeNothingAndChangeNothing`, `CommitDerivation_ChangesForAnotherWorkspace_ThrowAndChangeNothing`, `SourceIds_KeepOnlyTheWorkspacesConclusions_InOrder`
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `ConclusionIdFromAnotherWorkspace_IsUnreachable`
- **Providers:** Both for the store tests. In-memory for the HTTP test.
- **Limit:** these tests use conclusion ids.

## HTTP access

### INV-5: While authentication is on, a `/v3` or `/mcp` request without a verified principal gets 401, and only a Development host can start with it off.

- **Enforced by**
  - `src/Nachos.Api/Program.cs`: the startup check of `Nachos:Auth:Enabled`, and the middleware that covers every `/v3` path
  - `src/Nachos.Api/Mcp/McpGate.cs`: `UseMcpGate`, for `/mcp`
  - `src/Nachos.Api/Auth/AuthenticationRegistration.cs`: `AddNachosAuthentication`
- **Proved by**
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `AnonymousUnknownCaseAndEncodedRoutes_FailClosed`, `ActualRouteAndVerifiedPrincipal_EnforceNarrowestScope`
  - `test/Nachos.Api.Tests/TransportBoundaryTests.cs`: `DefaultAuth_IsClosedWithoutInventedCredentials`
  - `test/Nachos.Api.Tests/Auth/StartupTests.cs`: `DisabledAuthOutsideDevelopment_FailsStartup`
  - `test/Nachos.Api.Tests/Mcp/McpMatrixTests.cs`: `WithoutAValidCredential_EveryRequestIsTheRest401`
- **Providers:** In-memory.

### INV-6: A key reaches only what its scope names, and a route with no listed scope requires an admin key.

On the chat and session context routes, a peer key may ask only from its own perspective, and may name only sessions
where it is an active member. On the context route, a session key may name only its own session.
A peer key may also use the read routes in `MemberReadRoutes` for a session where its peer is an active member. Of
these, the `peers/{peer_id}/config` route is allowed only for the key's own peer.

- **Enforced by**
  - `src/Nachos.Api/Auth/RouteRequirements.cs`: `For`
  - `src/Nachos.Api/Auth/MemberReadRoutes.cs`: `All`
  - `src/Nachos.Api/Auth/NachosAuthorizationHandler.cs`: `SessionKeyMayReadContext`, `PeerKeyMayReadContextAsync`, `PeerKeyMayChatAsync`, `IsActiveMemberAsync`
- **Proved by**
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `ActualRouteAndVerifiedPrincipal_EnforceNarrowestScope`, `MatrixExactlyCoversEveryV3EndpointAndAuthorizationMetadata`, `MemberRead_UsesCurrentMembershipAndConfigPeerEquality`, `Chat_PeerKey_OtherPeer_401`, `Chat_PeerKey_NonMemberSessionId_401`, `Chat_PeerKey_NonMemberAllowlist_401`
  - `test/Nachos.Api.Tests/SessionContextEndpointTests.cs`: `Context_PeerKey_NonMemberSessionsParam_401`, `Context_PeerKey_OtherPerspective_401`, `Context_SessionKey_NamesOnlyItsOwnSession`
- **Providers:** In-memory.
- **Limit:** the matrix test fails when a route is added without a row in it, so a new route needs its own row.

### INV-27: A call to an MCP tool can do only what the caller's own credential may do over REST.

The tools have no other way to the data than the REST API, which authorizes every call. At `/mcp`, the API sends a tool's
requests through its own `/v3` pipeline, with the `Authorization` header of that MCP request. `nachos mcp` sends them over HTTP,
with the key from `NACHOS_API_KEY`.

- **Enforced by**
  - `src/Nachos.Api/Mcp/InProcessHandler.cs`: `SendAsync`
  - `src/Nachos.Api/Mcp/McpCaller.cs`: `Capture`
  - `src/Nachos.Cli/McpCommands.cs`: `AddServer`
  - `src/Nachos.Mcp/ToolClient.cs`: `ToolClient`
- **Proved by**
  - `test/Nachos.Api.Tests/Mcp/McpMatrixTests.cs`: `EveryCall_MatchesRest_UnderAKey`, `EveryCall_MatchesRest_UnderAnEntraToken`
  - `test/Nachos.Api.Tests/Mcp/McpMatrixTests.Writes.cs`: `EveryWrite_MatchesRest_AndStoresTheSame_UnderAKey`
  - `test/Nachos.Api.Tests/Mcp/McpDispatchTests.cs`: `ParallelCalls_KeepTheirOwnCredentialContextAndScope`
  - `test/Nachos.Api.Tests/Mcp/McpStdioTests.cs`: `Calls_GoToTheRestApiWithTheCallersKey_AndLeaveNoTextOutsideTheirResults`
  - `test/Nachos.Architecture.Tests/DependencyRuleTests.cs`: `Mcp_DependsOnly_OnAbstractionsAndTheMcpSdk`
- **Providers:** In-memory. None for the architecture test.

### INV-28: The MCP tools that delete data or ask for a dream are offered only after the operator turns them on.

The tools are `session_delete`, `conclusion_delete` and `workspace_schedule_dream`. Both hosts, `/mcp` and `nachos mcp`, have
the same two switches, and both are off by default. A call to a tool that is off is answered like a call to an unknown tool.

- **Enforced by**
  - `src/Nachos.Mcp/NachosMcpOptions.cs`: `EnableDeletes`, `EnableDreams`, `Offers`
  - `src/Nachos.Mcp/OffByDefaultAttribute.cs`: `OffByDefaultAttribute`, which marks these tools
  - `src/Nachos.Mcp/NachosMcpServiceCollectionExtensions.cs`: `AddNachosMcp`
- **Proved by**
  - `test/Nachos.Api.Tests/Mcp/McpSwitchTests.cs`: `EachSwitch_AddsItsToolsAndNoOthers`
  - `test/Nachos.Api.Tests/Mcp/McpStdioTests.cs`: `TheTools_AreThoseOfTheHttpEndpoint_WithTheSameSwitches`
- **Providers:** In-memory.
- **Limit:** the switches decide which tools a model is offered, not what a key may do. The REST routes stay as they are.

## Messages and background work

### INV-7: An append gives its messages the next `Seq` values of the session, without gaps, and commits them with their work items and idempotency record, or commits nothing.

Order by `Seq`. The caller sets `created_at`, which can be in the past.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlMessageStore.cs`: `AppendAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryMessageStore.cs`: `AppendAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/StagedAppend.cs`: `StagedAppend`
- **Proved by**
  - `test/Nachos.Testing/StoreContractTests.cs`: `Append_AllocatesContiguousSeqAndJoinsSender`, `ListMessages_OrdersBySeqNotTimestamp`, `Append_WithIdempotency_StoresRecordAtomically`
  - `test/Nachos.Testing/WorkQueueContractTests.cs`: `Append_EnqueuesRepresentationWork_Atomically`, `Append_IntentCountMismatch_ThrowsAndStoresNothing`
  - `test/Nachos.DataLayer.SqlServer.Tests/SqlConcurrencyTests.cs`: `Append_InParallel_AllocatesGapFreeUniqueSeq`
- **Providers:** Both. The parallel test is SQL Server only.

### INV-8: While the session exists and the idempotency record has not expired, a repeated key returns the first response unchanged and writes nothing, and the same key with a different body or session is refused.

Authorization runs first, so a denied caller never sees a stored response. Keys are separate for each workspace.
Bodies are compared as canonical JSON. A session that was deleted and created again under the same name counts as a
different session. A record expires after 24 hours.

- **Enforced by**
  - `src/Nachos.Core/NachosService.Messages.cs`: `CreateMessagesResponseAsync`
  - `src/Nachos.Core/Idempotency/RequestHasher.cs`: `RequestHasher`
- **Proved by**
  - `test/Nachos.Api.Tests/IdempotencyTests.cs`: `SameKey_ReplaysExactCapturedStatusAndUtf8_AfterLiveMetadataUpdate`, `DifferentBodyOrSession_ReturnsReusedProblem_WithoutMutation`, `SameKey_InDifferentWorkspace_IsAnIndependentNamespace`
  - `test/Nachos.Api.Tests/Auth/AdmissionReplayTests.cs`: `PopulatedRealReplay_DenialDoesNotReadRecord`
  - `test/Nachos.Core.Tests/Deletion/NachosServiceDeletionTests.cs`: `IdempotentAppend_ReplayedAfterTheSessionIsDeletedAndRecreated_IsAReusedKey`
  - `test/Nachos.Testing/StoreContractTests.cs`: `Append_ConcurrentSameFreshKey_OneWinner`
- **Providers:** Both for the store test. In-memory for the others.

### INV-9: A worker whose lease on a work unit was released, or taken over by another worker, cannot commit results for that unit.

A commit checks the lease's fencing token. A work unit has at most one lease holder at a time. The results of a
derivation commit together with the completion of its work items. A dream whose work item was purged meanwhile cannot commit
either.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlWorkQueue.cs`: `RequireHeldAsync`, `TakeLeaseAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/WorkQueueState.cs`: `RequireHeld`
- **Proved by**
  - `test/Nachos.Testing/WorkQueueContractTests.cs`: `StaleFencingToken_WriteRejected`, `ExpiredLease_IsReclaimedWithNewFencingToken`, `ReleasedLease_RejectsFurtherWrites`, `Acquire_Concurrent_OneOwnerPerUnit`
  - `test/Nachos.Testing/MemoryContractTests.cs`: `CommitDerivation_IsAtomicWithCompletion`
  - `test/Nachos.Testing/DeletionPurgeContractTests.cs`: `Purge_StaleFencingToken_Rejected`
  - `test/Nachos.Testing/DreamStoreContractTests.cs`: `CommitWithLostLeaseWritesNothing`, `CommitOfItemPurgedUnderHeldLeaseThrowsLeaseLost`
- **Providers:** Both.

### INV-25: An omni dream commits its two phases separately: a committed phase is not run again after a retry, and one failing specialist does not undo the other.

The phases are deduction and induction. A phase whose specialist fails commits nothing. When only one fails, the dream
completes and reports which one. When both fail, the queue retries the dream.

- **Enforced by**
  - `src/Nachos.Core/Dreaming/OmniDream.cs`: `RunAsync`
- **Proved by**
  - `test/Nachos.Core.Tests/Dreaming/OmniHandlerTests.cs`: `OneSpecialistFailingIsPartiallySucceeded`, `BothSpecialistsFailingFailsTheItem`, `RetryAfterLeaseLossSkipsCommittedDeduction`, `TransientFailureInInductionDoesNotRerunDeduction`, `FinalAnswerIncompleteRecordsThePhaseFailure`
- **Providers:** In-memory.

## Deletion

### INV-10: Once a session or workspace is marked for deletion, new API writes to it are refused, and late derivation, summary and session-scoped dream results are discarded.

When the workspace is marked, the results of every dream are discarded.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Storage/WriteAdmission.cs`: `AdmitWorkspaceAsync`, `AdmitSessionAsync`, `AdmitWorkerAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/WorkspaceEntry.cs`: `RequireNotDeleting`, `RequireWritableSession`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`: `IsUnderDeletion`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemorySummaryStore.cs`: `SaveAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `IsUnderDeletion`
- **Proved by**
  - `test/Nachos.Testing/DeletionContractTests.cs`: `WritesUnderDeleting_Throw`, `WritesUnderDeletingWorkspace_Throw`, `WorkerCommitsUnderDeleting_AreDiscardedAndCompleted`
  - `test/Nachos.Testing/DreamStoreContractTests.cs`: `CommitUnderDeletingResourceIsDiscarded`
  - `test/Nachos.Core.Tests/Dreaming/OmniHandlerTests.cs`: `DeletionMidRunEndsBeforeInduction`
- **Providers:** Both for the store tests. In-memory for the omni dream test.
- **Limit:** a dream that is not limited to one session belongs to the workspace, so it can still commit while a session
  is being deleted. Deleting one conclusion of that session is also still allowed.

### INV-11: When a deletion tombstones or removes a conclusion, it also tombstones every derived conclusion that has no live source left, at any depth.

In a scope's collection, one lost source is enough (INV-29). No read returns a tombstoned conclusion. Its id can stay in the `source_ids` of a live conclusion until it is purged.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/ConclusionSupportCascade.cs`: `ConclusionSupportCascade`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/ConclusionSupportCascade.cs`: `ConclusionSupportCascade`
- **Proved by**
  - `test/Nachos.Testing/DeletionContractTests.cs`: `DerivedOfDerivedChainTombstonesToFixpoint`, `DirectTombstoneCascadesAndEnqueuesRefresh`
  - `test/Nachos.Testing/DeletionPurgeContractTests.cs`: `Purge_TombstonesUnsupportedConclusions`
  - `test/Nachos.Testing/MemoryContractTests.cs`: `Tombstoned_IsInvisibleToEveryRead`
- **Providers:** Both.

### INV-12: An interrupted deletion job continues from its last committed batch, and repeating the delete request before the job finishes returns the same job.

The exception is a session whose workspace is also being deleted: repeating the session delete is then refused with a
conflict.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDeletionStore.cs`: `BeginDeleteSessionAsync`, `BeginDeleteWorkspaceAsync`, `PurgeBatchAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDeletionStore.cs`: `BeginDeleteSessionAsync`, `BeginDeleteWorkspaceAsync`, `PurgeBatchAsync`
- **Proved by**
  - `test/Nachos.Testing/DeletionPurgeContractTests.cs`: `Purge_IsResumableFromCheckpoint`
  - `test/Nachos.Testing/DeletionContractTests.cs`: `DeleteSession_Repeat_ReturnsSameJob`, `DeleteWorkspace_ActiveSessions_Conflicts`
- **Providers:** Both.

### INV-13: Deleting a session or a conclusion does not itself edit a peer card; it queues a card refresh for each observer and observed pair that lost a conclusion.

Do not tell users that deletion removes what a card learned. The card stays as it was until that
refresh, a later dream or a card update writes it. The refresh is cancelled when `peer_card.create` is `false`, or when
dreams or reasoning are disabled. Deleting the workspace does remove its cards. See the
[deletion guide](site/src/content/docs/guides/delete-data.mdx).

The card write of that refresh is refused when the card changed meanwhile, or when a conclusion it cites is gone. The
refresh is then queued again, at most three times (`DreamCommit.MaxCardConflictRequeues`). When the write of the last one is
refused too, the store removes, without the model, only the entries whose recorded sources include a deleted conclusion. It
keeps the others, queues one new refresh and reports the reason `card_cleared`. If no entry lost a source, the card stays as
it is and nothing is queued. An entry that the API added or changed has no recorded source, so this never removes it. An API
write keeps the sources of the entries it leaves unchanged.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDeletionStore.cs`: `PurgeBatchAsync`, whose only step on `PeerCards` is in the workspace purge
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDeletionStore.cs`: `PurgeBatchAsync`, in the same way
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlConclusionStore.cs`: `TombstoneAsync`, `CascadeAndRefreshAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`: `TombstoneAsync`, `CascadeAndRefresh`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`: `EnqueueDeletionRefreshAsync`, `DropLostEntriesAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `EnqueueDeletionRefresh`, `DropLostEntries`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlPeerCardStore.cs`: `SetAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryPeerCardStore.cs`: `SetAsync`
  - `src/Nachos.Abstractions/Domain/CardProvenance.cs`: `Lost`, `Merge`, `Supersede`, `Retain`
- **Proved by**
  - `test/Nachos.Testing/DeletionContractTests.cs`: `PurgeEnqueuesOneDelayedCardRefreshPerPair`, `DirectTombstoneCascadesAndEnqueuesRefresh`
  - `test/Nachos.Core.Tests/Dreaming/PeerCardCreateTests.cs`: `CardRefreshWithoutCreateIsCancelledDisabled`
  - `test/Nachos.Testing/DreamStoreContractTests.cs`: `DeletionRefreshWithCardConflictIsRequeuedUpToTheLimit`, `ExhaustedDeletionRefreshDropsOnlyTheEntriesThatLostEvidence`, `ExhaustedDeletionRefreshKeepsACardTheApiWrote`, `PutKeepsTheSourcesOfTheEntriesItLeavesUnchanged`, `ASupersededSourceMovesToItsReplacement`
- **Providers:** Both for the queued refresh and the refused card write. In-memory for the cancelled refresh.
- **Limit:** the tests do not check the card right after a session purge or a conclusion delete. No test covers this
  directly.

## Dream history

### INV-31: What a dream deletes is hidden from every read at once, and its row is kept no longer than the dream history retention or, when that is longer, the tombstone retention.

The retention is `Reconciler:DreamHistoryRetention`, 30 days by default. At `0` nothing is kept and no run keeps a card copy.
No tombstone is purged before `Reconciler:TombstoneRetention` (24 hours by default) has passed, so with a shorter dream history
retention, or `0`, that ordinary rule decides how long the hidden row stays.
A run is pruned, with its marks, once it is older than the retention and none of its deletions is still kept. Nothing restores
a kept row.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamHistory.cs`: `PurgeExpiredAsync`, `PruneRunsAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`: `PurgeTombstonesAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `PruneRunsAsync`
  - `src/Nachos.Core/Worker/ReconcilerService.cs`: the purge and pruning steps
- **Proved by**
  - `test/Nachos.Testing/DreamHistoryContractTests.cs`: `WhatADreamDeletesIsRestorableForTheRetentionAndLosesItsEmbedding`, `ARestorableRowIsNotRead`, `ARestorableRowIsPurgedWhenItsWindowEnds`, `AShortWindowDoesNotPurgeBeforeTheTombstoneRetention`, `WithoutARetentionNothingIsRestorableAndTheRunKeepsNoCard`, `ARunIsPrunedWithItsMarksOnceItIsOldEnough`
- **Providers:** Both.

### INV-32: A user's deletion ends the keeping of everything derived from what it deletes and of every kept conclusion of the same pair with the same text, and removes the card copies of the runs it touches.

"Derived" means through any source, at any distance and in any pair of the workspace. It happens in the deletion's own
transaction. Removing a session from a scope counts as a deletion of what the scope holds from it, in the transaction of each
batch of the removal. A purge at the end of a row's keeping does the same for what derives from it, and a dream never starts to keep a row
that derives from a deleted one. A run's card copy cites only conclusions that are live or kept: when a dream deletes one that may
not be kept, the copies of its pair go, and the purge of a kept row removes the copies that cite it or a row it ended the keeping of.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamHistory.cs`: `RevokeAsync`, `KeepAsync`, `ForgetCardsAsync`, `ForgetStaleCardsSql`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/DreamHistory.cs`: `Revoke`, `Keep`, `ForgetCards`, `Purge`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlScopeStore.Jobs.cs`: `PurgeRemovedAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryScopeStore.Jobs.cs`: `PurgeRemovedAsync`
- **Proved by**
  - `test/Nachos.Testing/DreamHistoryContractTests.cs`: `AUserDeletionRevokesEverythingDerivedFromItsRow`, `AUserDeletionRevokesTheSameTextOfItsPairAndWhatDerivesFromIt`, `PurgingARestorableRowRevokesWhatDerivesFromIt`, `ADreamCannotMakeRestorableWhatDerivesFromADeletedRow`, `AUserChangeRemovesTheCardCopiesOfEveryRunOfThePair`, `ADreamThatDeletesForGoodRemovesTheCopiesOfThePair`, `ADreamThatDeletesForGoodRemovesTheCopiesOfEachPairItReaches`, `PurgingARowRemovesTheCopiesThatCiteIt`, `PurgingARowRemovesTheCopiesThatCiteWhatDerivesFromIt`, `ADreamAndAUserDeletionAtTheSameTimeLeaveNothingRestorable`
  - The same file, for a session that leaves a scope: `ACorroboratedScopeCopyKeepsItsPlace_AndItsRemovalRevokesWhatDerivesFromIt`, `ADerivationDoesNotCorroborateARestorableScopeRow_AndARemovalRevokesTheSameText`
- **Providers:** Both.
- **Limit:** only the same text is matched. The same memory in other words stays kept until its retention ends.

## Schema

### INV-14: Only the SQL database projects define the tables; EF Core never creates or migrates the schema.

The full-text catalog and index are the exception to "schema in the projects": `FullTextIndexMaintenance` creates them at
run time, because a database project that contains them does not deploy to a server without Full-Text Search. See
[ADR-0001](adr/adr-0001-database-project-owns-the-schema.md).

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer.Database/Nachos.DataLayer.SqlServer.Database.sqlproj`: the schema
  - `src/DataLayer/Nachos.DataLayer.SqlServer.Database.Sql2025/Nachos.DataLayer.SqlServer.Database.Sql2025.sqlproj`: the SQL Server 2025 target
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Schema/SchemaDeployer.cs`: `SchemaDeployer`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Search/FullTextIndexMaintenance.cs`: `FullTextIndexMaintenance`, the exception
- **Proved by**
  - `test/Nachos.DataLayer.SqlServer.Tests/NoEfMigrationsTests.cs`: `NoEfMigrations_Exist`
- **Providers:** SQL Server. The test needs no database.
- **Limit:** the test finds EF Core migrations and schema calls, not other DDL in raw SQL. No test covers this directly.

### INV-15: An automatic upgrade of an existing database applies only changes classified as safe; anything else needs an operator's review.

Safe means additive or replaceable, for example a new table, a new nullable column at the end of a table, or a changed
procedure or view. Drops, table rebuilds,
database option changes and anything the classifier does not recognise are refused. So are a database that Nachos did not
create and one with a newer schema version. Data loss needs a separate, explicit permission. A deployment leaves an index
that the schema does not define in place.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Schema/SchemaGate.cs`: `EnsureAsync`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Schema/SchemaDeployer.cs`: `DeployAsync`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Schema/DeployReportClassifier.cs`: `Classify`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Schema/DeployScriptAnalysis.cs`: `DeployScriptAnalysis`
- **Proved by, without a database**
  - `test/Nachos.DataLayer.SqlServer.Tests/SchemaGateTests.cs`: `UnstampedAndAhead_AreNeverChanged_EvenWhenEnabled`, `Behind_Enabled_NotAutoSafe_Refuses_AndSaysWhy`
  - `test/Nachos.DataLayer.SqlServer.Tests/DeployReportClassifierTests.cs`: `DropOrRebuildWithoutAlerts_IsUnsafe`, `DataIssueAlert_IsUnsafe`, `UnknownOperationWithoutAlerts_IsUnclassifiable`
- **Proved by, with a database**
  - `test/Nachos.DataLayer.SqlServer.Tests/SchemaDeployerTests.cs`: `UnsafeDiff_Refused`, `AddNullableColumn_IsAutoSafe_AndApplied`, `OperatorReviewed_UnsafeDiff_StillBlocksDataLoss_UnlessAllowed`, `AheadDatabase_NeverDowngraded`
  - `test/Nachos.DataLayer.SqlServer.Tests/SchemaDeployerFullTextTests.cs`: `OperatorReviewedDeploy_KeepsTheFullTextIndex`, `AdditiveUpgrade_WithTheFullTextIndex_IsAutoSafeAndKeepsIt`, `ReviewedDeploy_RepairsDrift_AndLeavesIndexesTheSchemaDoesNotDefine`
- **Providers:** SQL Server.

## Budgets and limits

### INV-16: A session context never holds more content tokens than requested, a chat request that cannot fit its input budget fails before any model call, and each specialist of a dream charges what it sends to an input budget of its own.

- **Enforced by**
  - `src/Nachos.Core/Context/SessionContextService.cs`: `GetContextAsync`, `Enforce`
  - `src/Nachos.Core/Context/ContextBudget.cs`: `TryReserve`
  - `src/Nachos.Core/Dialectic/InputBudget.cs`: `TryCharge`
  - `src/Nachos.Core/Dreaming/DreamAgentLoop.cs`: `RunAsync`, `RunRoundAsync`
  - `src/Nachos.Core/Dreaming/DeductionSpecialist.cs`: `RunAsync`
  - `src/Nachos.Core/Dreaming/InductionSpecialist.cs`: `RunAsync`
  - `src/Nachos.Core/Dreaming/CardRefreshSpecialist.cs`: `RunAsync`
- **Proved by**
  - `test/Nachos.Core.Tests/Context/SessionContextBudgetTests.cs`: `NeverExceedsBudget`, `NeverExceedsBudget_RegisteredCounter`, `FinalGuard_CounterThatDisagreesWithItself_StillWithinBudget_AndLogs`
  - `test/Nachos.Core.Tests/Dialectic/DialecticBudgetTests.cs`: `FixedPartTooLarge_422_NoModelCall`, `BudgetExhaustion_EndsLoop`
  - `test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs`: `ChargesInputBudget`
- **Providers:** In-memory.
- **Limit:** the tests do not check that the specialists of one dream have separate budgets. No test covers this directly.

### INV-17: The size limits on messages, queries, peer cards, custom instructions and chat allowlists are checked before the costly work that follows them.

| Input | Limit | Checked before |
|---|---|---|
| Messages in one request | 1 to 100 | Counting content tokens, writing |
| Content of one message | 25,000 characters | Counting its tokens, writing |
| Chat query | 10,000 characters | Building the model request |
| Sessions in a chat allowlist | 100 | Membership lookups |
| Query of a message search or a semantic read | 10,000 characters | Tokenizing, embedding |
| Peer card set through the API | 100 entries, 2,000 characters in each, 40,000 in all | Counting tokens, writing |
| One custom instruction | 8 characters for each token of `Deriver:MaxCustomInstructionsTokens` | Counting its tokens |
| Distinct custom instructions of one request | 100,000 characters in all | Counting their tokens |

A session context and chat also take only the leading entries of a stored card that fit the card limits, because a card stored
before the limits, or by another writer, can be larger.

- **Enforced by**
  - `src/Nachos.Core/Validation/InputLimits.cs`: `InputLimits`, the values for queries, cards and instructions, and `LeadingCardEntries`
  - `src/Nachos.Core/Validation/RequestValidator.cs`: `ValidateMessages`, `ValidateInstructions`
  - `src/Nachos.Core/NachosService.Memory.cs`: `CheckQueryLength`, `ValidateCardSize`
  - `src/Nachos.Core/Dialectic/DialecticRequestReader.cs`: `CheckQuery`
  - `src/Nachos.Core/Dialectic/SessionAllowlist.cs`: `CheckRaw`
- **Proved by**
  - `test/Nachos.Core.Tests/MessageServiceTests.cs`: `BatchAndContentAndInstructionBudgets_AreCheckedBeforeAppend`, `InvalidEnvelopeShape_HasNoAppend`
  - `test/Nachos.Core.Tests/InputLimitTests.cs`: `QueryOverTheLimit_IsRefusedUntokenized`, `CardOverALimit_IsRefused`, `SessionContext_UsesOnlyTheLeadingEntriesThatFit_AndCountsNoOther`, `Instructions_AreRefusedOverTheCharacterLimit_Uncounted`, `DistinctInstructions_OfARequest_HaveATotalLimit`
  - `test/Nachos.Core.Tests/Dialectic/DialecticBudgetTests.cs`: `StoredCardOverTheLimits_OnlyItsLeadingEntriesAreSentOrCounted`
  - `test/Nachos.Core.Tests/Dialectic/DialecticRequestReaderTests.cs`: `QueryBounds_422`
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `Chat_PeerKey_Over100DuplicateEntries_422BeforeMembership`
- **Providers:** In-memory for the allowlist test, `DialecticBudgetTests` and `InputLimitTests`. None for the others, which
  use test doubles or no store.
- **Limit:** the tests do not check that the message count and content limits run before token counting, or the chat query
  limit before the model request. No test covers this directly.

## Text from users and models

### INV-18: Message, conclusion, summary and card text never goes into the system prompt.

It reaches a model in user or tool messages, or inside the model's own earlier replies.

Custom instructions are different. The deriver, the summarizer and chat put the ones set in the deployment defaults, on a
workspace or on a session in the system message. The deriver sends the ones set on a single message as data in the user
message. Dreams use none.

- **Enforced by**
  - `src/Nachos.Core/Deriver/DeriverService.cs`: `Transcript`
  - `src/Nachos.Core/Summarizer/SummarizerService.cs`: `SummarizerService`
  - `src/Nachos.Core/Dialectic/DialecticService.cs`: `SystemPrompt`
  - `src/Nachos.Core/Dreaming/DreamAgentContext.cs`: `ToUserMessage`
- **Proved by**
  - `test/Nachos.Core.Tests/Dialectic/DialecticPromptTests.cs`: `MemoryTextIsData`
  - `test/Nachos.Core.Tests/Deriver/DeriverTests.cs`: `ContextContentThatLooksLikeATarget_StaysEscapedContext`, `MessageCustomInstructions_AreSentAsDataInTheUserMessage_OncePerDistinctText`
  - `test/Nachos.Core.Tests/Summarizer/SummarizerTests.cs`: `CustomInstructions_GoInSystemPrompt_AndMessageTextStaysInTheUserMessage`
  - `test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs`: `StopsOnFinalAnswer`
- **Providers:** In-memory.
- **Limit:** for the deriver, the tests check that message instructions stay out of the system prompt, but not message
  content. No test covers this directly.

### INV-19: Ids and tool calls that a model proposes are checked by code before they change memory.

The deriver drops a fact unless all its sources are target messages of the model call that proposed it. A dream can cite or delete only live
conclusions of its own pair that its visibility policy shows, and can call only the tools its agent was offered.

A dream can delete a conclusion only when all of this holds:

- A read tool of the same specialist showed the whole conclusion to the model in an earlier round, and its text has not
  changed since. A read in the same reply as the deletion does not count.
- Another conclusion replaces it. That one is live, explicit, has no sources of its own, is newer, and is not itself being
  deleted in the run.
- The run does not cite the conclusion in any other role.

A new or changed card entry also needs a live, explicit conclusion without sources of its own as evidence, and so does the
removal of an entry. Two removals need none: a card refresh that follows a deletion may drop the entries that lost their
evidence, and a rebuild starts from an empty card. An omni dream cannot empty a card that has entries. An omni dream gets
no card tool when `peer_card.create` is `false`.

These caps limit what one run can undo. A retry of the dream is a new run and starts counting again, so one dream can remove
at most twice the card total:

| Option | Default | Limits |
|---|---|---|
| `Dream:MaxDeletionsPerSpecialist` | 25 | Conclusions one specialist may delete |
| `Dream:MaxTargetsPerReplacement` | 3 | Conclusions one replacement may replace, and card entries one conclusion may justify removing |
| `Dream:MaxCardRemovalsPerRun` | 10 | Card entries one run may remove or change; the two specialists of an omni dream share it |

The card caps do not count the two removals that need no evidence. The commit checks again, in its own transaction, that
each replacement and each cited card source is still live and that each target's text is unchanged. It skips a deletion
that fails this check, and it writes the card whole or not at all.

A dream never overwrites a card that changed after the dream read it. The commit writes the card only when the stored
`UpdatedAt` is the one the dream read, and otherwise reports the reason `card_conflict`. Every card write moves `UpdatedAt`
forward, even when the clock has not advanced.

- **Enforced by**
  - `src/Nachos.Core/Deriver/DeriverService.cs`: `Validate`, `BuildChangesAsync`
  - `src/Nachos.Core/Dreaming/DreamToolset.cs`: `For`
  - `src/Nachos.Core/Dreaming/DreamAgentLoop.cs`: `RunRoundAsync`
  - `src/Nachos.Core/Dreaming/OmniDream.cs`: `RunAsync`
  - `src/Nachos.Core/Dreaming/Tools/CreateDeductiveConclusionsTool.cs`: `CreateDeductiveConclusionsTool`
  - `src/Nachos.Core/Dreaming/Tools/CreateInductiveConclusionsTool.cs`: `CreateInductiveConclusionsTool`
  - `src/Nachos.Core/Dreaming/Tools/DeleteConclusionsTool.cs`: `DeleteConclusionsTool`
  - `src/Nachos.Core/Dreaming/Tools/UpdatePeerCardTool.cs`: `UpdatePeerCardTool`
  - `src/Nachos.Core/Dreaming/DreamStagedChanges.cs`: `Tombstone`, `SetCard`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`: `TombstoneAsync`, `AreLiveAsync`, `TrySetCardAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `Apply`
  - `src/Nachos.Abstractions/Domain/PeerCardRecord.cs`: `NextUpdatedAt`
- **Proved by**
  - `test/Nachos.Core.Tests/Deriver/DeriverTests.cs`: `InvalidSourceIds_FactDropped`, `FactReachesOnlyObserversOfEverySourceMessage`
  - `test/Nachos.Core.Tests/Dreaming/DreamMutationToolTests.cs`: `DeductiveRequiresExistingSource`, `SourcesFromAnotherCollectionAreRejected`, `TombstonedSourcesAreRejected`, `EachAgentIsOfferedExactlyItsTools`, `DeleteOverCapIsRejected`
  - `test/Nachos.Core.Tests/Dreaming/DreamEvidenceToolTests.cs`: `DeletingAConclusionTheRunNeverReadIsRejected`, `AConclusionReadOnlyInPartCannotBeDeleted`, `DeletionWithoutValidReplacementIsRejected`, `OneReplacementSupersedesAtMostTheConfiguredTargetsAcrossTheRun`, `RemovingACardEntryNeedsTheConclusionThatReplacesIt`, `OneConclusionJustifiesAtMostTheConfiguredCardRemovals`, `OneRunRemovesAtMostTheConfiguredNumberOfCardEntries`, `OmniDreamCannotEmptyACardThatHasEntries`, `SourceOfAStagedConclusionCannotBeDeletedNorADeletedOneCited`
  - `test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs`: `AReadAndADeleteInOneReplyDoNotCountAsRead`
  - `test/Nachos.Core.Tests/Dreaming/OmniHandlerTests.cs`: `CardConflictIsPartiallySucceeded`
  - `test/Nachos.Core.Tests/Dreaming/DreamEvidenceHandlerTests.cs`: `TheRemovalCapCoversBothOmniSpecialists`, `TheTotalRemovalCapCoversBothOmniSpecialists`, `ACoveringRefreshDropsAnyNumberOfEntriesThatLostEvidence`
  - `test/Nachos.Core.Tests/Dreaming/CardRefreshHandlerTests.cs`: `AConclusionChangedSinceTheModelReadItCannotBeDeleted`, `RebuildStartsFromAnEmptyCard`
  - `test/Nachos.Testing/DreamStoreContractTests.cs`: `CommitKeepsATargetEnrichedSinceItsDeletionWasStaged`, `CommitSkipsATombstoneWhoseReplacementIsGone`, `CommitLeavesTheCardWhenASourceIsGone`, `CardWriteWithStaleExpectedTimestampIsDropped`, `EveryCardWriteMovesUpdatedAtForward`, `CardWrittenWithoutTheClockAdvancingIsNotOverwrittenByADream`, `ClearingLostEntriesMovesUpdatedAtForward`
  - `test/Nachos.Core.Tests/Dreaming/PeerCardCreateTests.cs`: `OmniWithoutCreateOffersNoCardToolAndSucceeds`
- **Providers:** Both for the commit checks. In-memory for the others.

### INV-23: One model reply runs at most the configured number of tool calls, none after a tool result was cut for the input budget, and none when the provider's content filter stopped the reply.

A call over the limit or after a cut result gets a fixed error, so a dream stages nothing for it. A filtered reply that asks
for tools ends the chat request or the dream specialist. The limits are `Dialectic:MaxToolCallsPerRound` and
`Dream:MaxToolCallsPerRound`, both 16 by default. See [ADR-0005](adr/adr-0005-nachos-owns-the-tool-loops.md).

- **Enforced by**
  - `src/Nachos.Core/Dialectic/DialecticService.cs`: `RunToolLoopAsync`, `RunRoundAsync`
  - `src/Nachos.Core/Dreaming/DreamAgentLoop.cs`: `RunAsync`, `RunRoundAsync`
- **Proved by**
  - `test/Nachos.Core.Tests/Dialectic/DialecticToolLoopTests.cs`: `CallsOverTheRoundLimit_AreAnsweredWithAnErrorAndNotRun`
  - `test/Nachos.Core.Tests/Dialectic/DialecticBudgetTests.cs`: `AfterTheBudgetCutsAResult_NoFurtherCallOfTheRoundRuns`
  - `test/Nachos.Core.Tests/Dialectic/DialecticServiceTests.cs`: `AToolCallReplyTheProviderFiltered_IsAModelFailure`
  - `test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs`: `CallsPastTheRoundLimitAreAnsweredWithoutRunning`, `AStagingCallPastTheRoundLimitStagesNothing`, `CallsAfterACutResultAreAnsweredWithoutRunning`, `ToolCallsOfAFilteredReplyRunNothingAndFailTheSpecialist`
- **Providers:** In-memory.

### INV-24: The evidence of a chat answer lists only conclusions and messages that were sent to the model.

A row that a budget cut left out is not evidence. A round of tool calls that did not fit is dropped whole: its rows are left
out, but the calls that ran are still listed. A chat that sent the model no conclusion, message or card answers with `null`
content and makes no synthesis call.

- **Enforced by**
  - `src/Nachos.Core/Dialectic/DialecticService.cs`: `CountWhole`, `AnswerAsync`, `StreamAsync`
  - `src/Nachos.Core/Dialectic/EvidenceCollector.cs`: `CommitRound`, `DiscardRound`, `ReadNothing`
  - `src/Nachos.Core/Dialectic/Tools/BoundDialecticTool.cs`: `BoundDialecticTool`
- **Proved by**
  - `test/Nachos.Core.Tests/Dialectic/EvidenceCollectorTests.cs`: `DiscardedRound_KeepsExecutedCalls_DropsRows`
  - `test/Nachos.Core.Tests/Dialectic/DialecticBudgetTests.cs`: `Evidence_ExcludesUnsuppliedRows`, `RoundNotFitting_DroppedWhole`
  - `test/Nachos.Core.Tests/Dialectic/SessionHistoryTests.cs`: `History_TrimmedWhole_OldestRemovedFirst`
  - `test/Nachos.Core.Tests/Dialectic/DialecticVisibilityNegativeTests.cs`: `NothingRead_ContentNull_NoSynthesis`
- **Providers:** In-memory.

## Errors and secrets

### INV-20: Unexpected errors and failed jobs do not show exception text to API callers, and the client and CLI remove the credentials they were given from the errors they show.

A 500 response has a fixed text. A failed job stores and lists a fixed text, with at most the exception's type name. When the
chat model is unreachable (503) or gives no usable answer (502), the response does not repeat the provider's error text.

- **Enforced by**
  - `src/Nachos.Api/Errors/NachosExceptionHandler.cs`: `TryHandleAsync`
  - `src/Nachos.Core/Worker/QueueConsumerService.cs`: `Describe`
  - `src/Nachos.Client/SecretRedaction.cs`: `SecretRedaction`
  - `src/Nachos.Cli/Redaction.cs`: `Scrub`, `ConnectionStringTokens`
- **Proved by**
  - `test/Nachos.Api.Tests/TransportBoundaryTests.cs`: `ExceptionMapping_PreservesExpectedStatusAndHidesServerDetails`
  - `test/Nachos.Api.Tests/ChatEndpointTests.cs`: `ModelFailure_Status`
  - `test/Nachos.Core.Tests/Deletion/DeletionServiceTests.cs`: `DeadLettered_LeavesDeleting`
  - `test/Nachos.Client.Tests/TransportRedactionTests.cs`: `EchoedBearer_InAMalformedResponse_NeverReachesExceptionsOrLogs`
  - `test/Nachos.Cli.Tests/ConnectionStringDisclosureTests.cs`: `ConnectionStringTokens_AreRedactedFromAnyRuntimeMessage_AnyCase`, `PasswordWithUnescapedSemicolon_IsNotEchoed_RealProcess`, `UnreachableWellFormedConnection_GivesAUsefulNetworkError_WithoutTheStringsContents_RealProcess`
- **Providers:** In-memory for the job and chat tests. None for the others.

## Scopes and embedding models

### INV-21: A memory read that names a scope shows only that scope's view, and is refused rather than answered without it.

This covers representations, workspace search, session context, chat and the session list. Only a workspace or admin key may
name a scope, and a scope that does not exist is not found. A scope's view holds the messages and explicit conclusions of
its member sessions, and what the scope's observer derived from them. A scope with no sessions shows nothing.

- **Enforced by**
  - `src/Nachos.Core/Memory/ScopeViewResolver.cs`: `ResolveAsync`
  - `src/Nachos.Core/Memory/VisibilityPolicy.cs`: `ForScope`, `Restrict`, `RestrictMessages`, `Allows`
  - `src/Nachos.Api/Auth/NachosAuthorizationHandler.cs`: `NachosAuthorizationHandler`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Filtering/FilterWriter.cs`: `WriteScopeView`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/ScopeEntry.cs`: `ScopeEntry`
- **Proved by**
  - `test/Nachos.Testing/ScopeViewContractTests.cs`: `OneScope_ShowsWhatItsObserverHoldsOfItsSessions_ToEveryConclusionReader`, `OneScope_ShowsOnlyItsSessionsMessages`, `AScopeWithNoSessions_ShowsNothing`, `AScopeThatDoesNotExist_IsNotFound`
  - `test/Nachos.Api.Tests/Auth/ScopeReadTests.cs`: `OnlyAWorkspaceOrAdminKeyMayNameAScope`, `NoOtherKeyLearnsWhetherAScopeExists`, `EachReaderShowsTheScopesSessions_AndNoOther`
  - `test/Nachos.Core.Tests/Memory/VisibilityNegativeTests.cs`: `Policy_ForScope_AsksTheStore_AndShowsNoSessionAsAWhole`
- **Providers:** Both for the view. In-memory for the others.

### INV-29: A session removed from a scope leaves the scope's view at once, and the scope's derived conclusions that cite it are tombstoned.

Until the purge is done, the view hides every derived conclusion of the scope. The purge tombstones the
scope's conclusions from the session and every conclusion of the scope derived from one of them, even when it has other
sources. Deleting a member session counts as a removal.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlScopeStore.Jobs.cs`: `PurgeRemovedAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryScopeStore.Jobs.cs`: `PurgeRemovedAsync`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/ConclusionSupportCascade.cs`: `ConclusionSupportCascade`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/ConclusionSupportCascade.cs`: `ConclusionSupportCascade`
- **Proved by**
  - `test/Nachos.Testing/ScopeViewContractTests.cs`: `DuringARemoval_DerivedConclusionsAndTheCardAreHidden_AndTheRemovedSessionIsGone`
  - `test/Nachos.Testing/ScopeWorkContractTests.cs`: `Removal_TakesWhatCameFromTheSession_AndEverythingDerivedFromIt`, `ARemovalStaysOutstanding_WhileAnotherIsUnfinished`, `RemovedMidBatch_EndsWithNothing`, `DeletingAMember_IsAnOutstandingRemovalUntilItsPurge`
- **Providers:** Both.

### INV-30: No dream runs over a scope's collections, so a scope has no peer card and no dream conclusions.

Neither the idle scan, a direct request, a removal or deletion cascade nor a deletion job queues a dream whose observer is
a scope's. The idle scan leaves those collections out before it takes a page. An item that exists anyway ends as
`cancelled_scope`, with no model call, and records no dream run.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Storage/DreamEnqueue.cs`: `ApplyAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/WorkQueueState.cs`: `EnqueueDream`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`: `ListCandidatesAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `ListCandidatesAsync`
  - `src/Nachos.Core/Dreaming/DreamHandler.cs`: `DreamHandler`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`: `BeginAsync`, `CommitAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `BeginAsync`, `CommitAsync`
- **Proved by**
  - `test/Nachos.Testing/ScopeWorkContractTests.cs`: `ADreamItemOfAScope_EndsAtBeginOrCommit_AndWritesNothing`, `NoDreamIsQueuedOrListedForAScope`, `AfterARemoval_TheScopeShowsNothingOfTheSession_AndNothingDerivedAndNoCard`
  - `test/Nachos.Core.Tests/Dreaming/DreamHandlerTests.cs`: `ADreamOfAScopeThatExistsAnyway_EndsWithoutAModelCall`
- **Providers:** Both for the queue. In-memory for the handler.

### INV-22: A host checks at startup that its embedding model is the one the database records, and does not keep running after a mismatch.

Vectors of different models must not be compared. A mismatch fails startup. If the database cannot be reached at startup,
no stored text or query is embedded until the check has passed, and a mismatch then stops the host. Until then, background work waits, and a
request that needs an embedding of its query gets 503. See
[ADR-0009](adr/adr-0009-one-embedding-model-per-database.md).

- **Enforced by**
  - `src/Nachos.Core/Llm/EmbeddingSpaceCheck.cs`: `StartAsync`, `RecheckAsync`
  - `src/Nachos.Core/Llm/GatedEmbeddingGenerator.cs`: `GatedEmbeddingGenerator`
  - `src/Nachos.Core/Memory/QueryEmbedding.cs`: `EmbedAsync`
- **Proved by**
  - `test/Nachos.Core.Tests/Llm/EmbeddingSpaceCheckTests.cs`: `Mismatch_FailsWithResetCommand`, `Unstamped_OtherRecordedModel_Fails`, `StoreUnavailableAtStartup_RecheckMismatch_KeepsEmbeddingsHeldAndStopsTheHostWithExitCode1`
  - `test/Nachos.Core.Tests/Llm/ClosedEmbeddingGateTests.cs`: `AReadThatNeedsAnEmbedding_IsServiceUnavailableAtOnce`
  - `test/Nachos.Testing/EmbeddingSpaceContractTests.cs`: `EmbeddingSpace_Unstamped_IsNull_AndTheFirstStampWins`
- **Providers:** Both for the recorded model. In-memory for the check.
- **Limit:** a host that is already running is not checked again. Stop every API and worker before
  `nachos embeddings reset`, because the command does not detect a running host.
