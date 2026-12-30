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

## Isolation

### INV-3: A read for one observer and observed pair returns only that pair's conclusions, and a dream neither cites nor directly deletes a conclusion of another pair.

- **Enforced by**
  - `src/Nachos.Core/Memory/ConclusionCollection.cs`: `Filter`
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDreamStore.cs`: `LockLiveSourcesAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDreamStore.cs`: `IsSupported`
- **Proved by**
  - `test/Nachos.Testing/ConclusionChainContractTests.cs`: `DerivedFromIsCollectionScoped`
  - `test/Nachos.Testing/MemoryContractTests.cs`: `FindNearest_RespectsThresholdAndSession`, `FindExact_MatchesLevelContentAndSession`
  - `test/Nachos.Testing/DreamStoreContractTests.cs`: `CommitDropsCreatedRowWithSourceFromAnotherCollection`, `CommitIgnoresTombstoneIdFromAnotherCollection`
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `Chat_PeerKey_TargetOtherPeer_ObserverPerspectiveOnly`
- **Providers:** Both for the store tests. In-memory for the HTTP test.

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

### INV-5: While authentication is on, a `/v3` request without a verified principal gets 401, and only a Development host can start with it off.

- **Enforced by**
  - `src/Nachos.Api/Program.cs`: the startup check of `Nachos:Auth:Enabled`, and the middleware that covers every `/v3` path
  - `src/Nachos.Api/Auth/AuthenticationRegistration.cs`: `AddNachosAuthentication`
- **Proved by**
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `AnonymousUnknownCaseAndEncodedRoutes_FailClosed`, `ActualRouteAndVerifiedPrincipal_EnforceNarrowestScope`
  - `test/Nachos.Api.Tests/TransportBoundaryTests.cs`: `DefaultAuth_IsClosedWithoutInventedCredentials`
  - `test/Nachos.Api.Tests/Auth/StartupTests.cs`: `DisabledAuthOutsideDevelopment_FailsStartup`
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
derivation commit together with the completion of its work items.

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlWorkQueue.cs`: `RequireHeldAsync`, `TakeLeaseAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Storage/WorkQueueState.cs`: `RequireHeld`
- **Proved by**
  - `test/Nachos.Testing/WorkQueueContractTests.cs`: `StaleFencingToken_WriteRejected`, `ExpiredLease_IsReclaimedWithNewFencingToken`, `ReleasedLease_RejectsFurtherWrites`, `Acquire_Concurrent_OneOwnerPerUnit`
  - `test/Nachos.Testing/MemoryContractTests.cs`: `CommitDerivation_IsAtomicWithCompletion`
  - `test/Nachos.Testing/DeletionPurgeContractTests.cs`: `Purge_StaleFencingToken_Rejected`
- **Providers:** Both.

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

No read returns a tombstoned conclusion. Its id can stay in the `source_ids` of a live conclusion until it is purged.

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

### INV-13: Deleting a session or a conclusion never edits a peer card; it queues a card refresh for each observer and observed pair that lost a conclusion.

Do not tell users that deletion removes what a card learned. The card stays as it was until that
refresh, a later dream or a card update writes it. The refresh is cancelled when `peer_card.create` is `false`, or when
dreams or reasoning are disabled. Deleting the workspace does remove its cards. See the
[deletion guide](site/src/content/docs/guides/delete-data.mdx).

- **Enforced by**
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlDeletionStore.cs`: `PurgeBatchAsync`, whose only step on `PeerCards` is in the workspace purge
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryDeletionStore.cs`: `PurgeBatchAsync`, in the same way
  - `src/DataLayer/Nachos.DataLayer.SqlServer/Stores/SqlConclusionStore.cs`: `TombstoneAsync`, `CascadeAndRefreshAsync`
  - `src/DataLayer/Nachos.DataLayer.InMemory/Stores/InMemoryConclusionStore.cs`: `TombstoneAsync`, `CascadeAndRefresh`
- **Proved by**
  - `test/Nachos.Testing/DeletionContractTests.cs`: `PurgeEnqueuesOneDelayedCardRefreshPerPair`, `DirectTombstoneCascadesAndEnqueuesRefresh`
  - `test/Nachos.Core.Tests/Dreaming/PeerCardCreateTests.cs`: `CardRefreshWithoutCreateIsCancelledDisabled`
- **Providers:** Both for the queued refresh. In-memory for the cancelled refresh.
- **Limit:** the tests do not check the card right after a session purge or a conclusion delete. No test covers this
  directly.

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
create and one with a newer schema version. Data loss needs a separate, explicit permission.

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
- **Providers:** SQL Server.

## Budgets and limits

### INV-16: A session context never holds more content tokens than requested, and a chat request that cannot fit its input budget fails before any model call.

- **Enforced by**
  - `src/Nachos.Core/Context/SessionContextService.cs`: `GetContextAsync`, `Enforce`
  - `src/Nachos.Core/Context/ContextBudget.cs`: `TryReserve`
  - `src/Nachos.Core/Dialectic/InputBudget.cs`: `TryCharge`
- **Proved by**
  - `test/Nachos.Core.Tests/Context/SessionContextBudgetTests.cs`: `NeverExceedsBudget`, `NeverExceedsBudget_RegisteredCounter`, `FinalGuard_CounterThatDisagreesWithItself_StillWithinBudget_AndLogs`
  - `test/Nachos.Core.Tests/Dialectic/DialecticBudgetTests.cs`: `FixedPartTooLarge_422_NoModelCall`, `BudgetExhaustion_EndsLoop`
- **Providers:** In-memory.

### INV-17: The size limits on message batches, message content, chat queries and chat allowlists are checked before the costly work that follows them.

| Input | Limit | Checked before |
|---|---|---|
| Messages in one request | 1 to 100 | Counting content tokens, writing |
| Content of one message | 25,000 characters | Counting its tokens, writing |
| Chat query | 10,000 characters | Building the model request |
| Sessions in a chat allowlist | 100 | Membership lookups |

- **Enforced by**
  - `src/Nachos.Core/Validation/RequestValidator.cs`: `ValidateMessages`
  - `src/Nachos.Core/Dialectic/DialecticRequestReader.cs`: `CheckQuery`
  - `src/Nachos.Core/Dialectic/SessionAllowlist.cs`: `CheckRaw`
- **Proved by**
  - `test/Nachos.Core.Tests/MessageServiceTests.cs`: `BatchAndContentAndInstructionBudgets_AreCheckedBeforeAppend`, `InvalidEnvelopeShape_HasNoAppend`
  - `test/Nachos.Core.Tests/Dialectic/DialecticRequestReaderTests.cs`: `QueryBounds_422`
  - `test/Nachos.Api.Tests/Auth/ScopeMatrixTests.cs`: `Chat_PeerKey_Over100DuplicateEntries_422BeforeMembership`
- **Providers:** In-memory for the allowlist test. None for the others, which use test doubles or no store.
- **Limit:** the tests do not check that the message limits run before token counting, or the query limit before the model
  request. No test covers this directly.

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

The deriver drops a fact unless all its sources are target messages of the batch. A dream can cite or delete only live
conclusions of its own pair that its visibility policy shows, and can call only the tools its agent was offered.

- **Enforced by**
  - `src/Nachos.Core/Deriver/DeriverService.cs`: `Validate`, `BuildChangesAsync`
  - `src/Nachos.Core/Dreaming/DreamToolset.cs`: `For`
  - `src/Nachos.Core/Dreaming/DreamAgentLoop.cs`: `RunRoundAsync`
  - `src/Nachos.Core/Dreaming/Tools/CreateDeductiveConclusionsTool.cs`: `CreateDeductiveConclusionsTool`
  - `src/Nachos.Core/Dreaming/Tools/CreateInductiveConclusionsTool.cs`: `CreateInductiveConclusionsTool`
  - `src/Nachos.Core/Dreaming/Tools/DeleteConclusionsTool.cs`: `DeleteConclusionsTool`
  - `src/Nachos.Core/Dreaming/Tools/UpdatePeerCardTool.cs`: `UpdatePeerCardTool`
- **Proved by**
  - `test/Nachos.Core.Tests/Deriver/DeriverTests.cs`: `InvalidSourceIds_FactDropped`, `FactReachesOnlyObserversOfEverySourceMessage`
  - `test/Nachos.Core.Tests/Dreaming/DreamMutationToolTests.cs`: `DeductiveRequiresExistingSource`, `SourcesFromAnotherCollectionAreRejected`, `TombstonedSourcesAreRejected`, `EachAgentIsOfferedExactlyItsTools`
  - `test/Nachos.Core.Tests/Dreaming/PeerCardCreateTests.cs`: `OmniWithoutCreateOffersNoCardToolAndSucceeds`
- **Providers:** In-memory.

## Errors and secrets

### INV-20: Unexpected errors and failed jobs do not show exception text to API callers, and the client and CLI remove the credentials they were given from the errors they show.

A 500 response has a fixed text. A failed job stores and lists a fixed text, with at most the exception's type name.

- **Enforced by**
  - `src/Nachos.Api/Errors/NachosExceptionHandler.cs`: `TryHandleAsync`
  - `src/Nachos.Core/Worker/QueueConsumerService.cs`: `Describe`
  - `src/Nachos.Client/SecretRedaction.cs`: `SecretRedaction`
  - `src/Nachos.Cli/Redaction.cs`: `Scrub`, `ConnectionStringTokens`
- **Proved by**
  - `test/Nachos.Api.Tests/TransportBoundaryTests.cs`: `ExceptionMapping_PreservesExpectedStatusAndHidesServerDetails`
  - `test/Nachos.Core.Tests/Deletion/DeletionServiceTests.cs`: `DeadLettered_LeavesDeleting`
  - `test/Nachos.Client.Tests/TransportRedactionTests.cs`: `EchoedBearer_InAMalformedResponse_NeverReachesExceptionsOrLogs`
  - `test/Nachos.Cli.Tests/ConnectionStringDisclosureTests.cs`: `ConnectionStringTokens_AreRedactedFromAnyRuntimeMessage_AnyCase`, `PasswordWithUnescapedSemicolon_IsNotEchoed_RealProcess`, `UnreachableWellFormedConnection_GivesAUsefulNetworkError_WithoutTheStringsContents_RealProcess`
- **Providers:** In-memory for the job test. None for the others.

## Unsupported scopes and embedding models

### INV-21: A memory read that names a scope is refused, never answered as if no scope was given.

Scopes are not built yet. This covers representations, workspace search, session context and chat.

- **Enforced by**
  - `src/Nachos.Core/Memory/VisibilityPolicy.cs`: `Create`
- **Proved by**
  - `test/Nachos.Core.Tests/Memory/VisibilityNegativeTests.cs`: `Policy_AnyScope_FailsClosed`
  - `test/Nachos.Core.Tests/Search/HybridSearchTests.cs`: `WorkspaceScope_422`
  - `test/Nachos.Core.Tests/Context/SessionContextValidationTests.cs`: `Scope_422NotSupported`
  - `test/Nachos.Core.Tests/Dialectic/DialecticRequestReaderTests.cs`: `Scope_NonNull_422NotSupported`
  - `test/Nachos.Core.Tests/Memory/PeerContextServiceTests.cs`: `Scope_Is422_NotSupported`
- **Providers:** In-memory.

### INV-22: A host checks at startup that its embedding model is the one the database records, and does not keep running after a mismatch.

Vectors of different models must not be compared. A mismatch fails startup. If the database cannot be reached at startup,
embeddings wait for the check, and a mismatch then stops the host. See
[ADR-0009](adr/adr-0009-one-embedding-model-per-database.md).

- **Enforced by**
  - `src/Nachos.Core/Llm/EmbeddingSpaceCheck.cs`: `StartAsync`, `RecheckAsync`
  - `src/Nachos.Core/Llm/GatedEmbeddingGenerator.cs`: `GatedEmbeddingGenerator`
- **Proved by**
  - `test/Nachos.Core.Tests/Llm/EmbeddingSpaceCheckTests.cs`: `Mismatch_FailsWithResetCommand`, `Unstamped_OtherRecordedModel_Fails`, `StoreUnavailableAtStartup_RecheckMismatch_KeepsEmbeddingsHeldAndStopsTheHostWithExitCode1`
  - `test/Nachos.Testing/EmbeddingSpaceContractTests.cs`: `EmbeddingSpace_Unstamped_IsNull_AndTheFirstStampWins`
- **Providers:** Both for the recorded model. In-memory for the check.
- **Limit:** a host that is already running is not checked again. Stop every API and worker before
  `nachos embeddings reset`, because the command does not detect a running host.
