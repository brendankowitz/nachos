-- One row per dream work item that changed something, written by the item's commits. dbo.Conclusions points back at it by
-- DreamCreatedRunId and DreamDeletedRunId.
CREATE TABLE [dbo].[DreamRuns]
(
    [Id]                 BIGINT         IDENTITY (1, 1) NOT NULL,
    [PublicId]           NVARCHAR (32)  COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [WorkspaceId]        BIGINT         NOT NULL,
    [CollectionId]       BIGINT         NOT NULL,
    -- No FK: queue rows are transient, and a run outlives its item.
    [WorkItemId]         BIGINT         NOT NULL,
    [Type]               TINYINT        NOT NULL, -- 0 = omni, 1 = card refresh
    [Trigger]            TINYINT        NOT NULL, -- 0 = manual, 1 = idle, 2 = deletion
    [StartedAt]          DATETIMEOFFSET (7) NOT NULL, -- when the dream began, not its first change; application clock
    -- Both set by the completing commit; NULL for a run still going, cancelled or dead-lettered.
    [CompletedAt]        DATETIMEOFFSET (7) NULL,
    [Outcome]            TINYINT        NULL,     -- 0 = succeeded, 1 = partially succeeded
    -- The card before the run's first change of it and after its latest: {"entries": [...], "entry_sources": {...}}.
    -- CardAfterUpdatedAt NULL: the run did not change the card. Set with CardAfter NULL: it did, and no copy may be kept.
    [CardBefore]         NVARCHAR (MAX) NULL,
    [CardAfter]          NVARCHAR (MAX) NULL,
    [CardAfterUpdatedAt] DATETIMEOFFSET (7) NULL,
    [UndoneAt]           DATETIMEOFFSET (7) NULL, -- reserved; nothing writes it yet

    CONSTRAINT [PK_DreamRuns] PRIMARY KEY CLUSTERED ([Id]),
    -- Each CHECK is written in the form SQL Server stores (sys.check_constraints.definition), so DacFx sees no drift.
    CONSTRAINT [CK_DreamRuns_Type] CHECK (([Type]=(1) OR [Type]=(0))),
    CONSTRAINT [CK_DreamRuns_Trigger] CHECK (([Trigger]=(2) OR [Trigger]=(1) OR [Trigger]=(0))),
    CONSTRAINT [CK_DreamRuns_Outcome] CHECK (([Outcome]=(1) OR [Outcome]=(0))),
    CONSTRAINT [CK_DreamRuns_CardBefore_IsJsonObject] CHECK ((isjson([CardBefore],OBJECT)=(1))),
    CONSTRAINT [CK_DreamRuns_CardAfter_IsJsonObject] CHECK ((isjson([CardAfter],OBJECT)=(1))),
    -- The composite FK includes WorkspaceId: a run cannot reference another workspace's collection.
    CONSTRAINT [FK_DreamRuns_Collections] FOREIGN KEY ([WorkspaceId], [CollectionId]) REFERENCES [dbo].[Collections] ([WorkspaceId], [Id]),
    CONSTRAINT [UQ_DreamRuns_PublicId] UNIQUE NONCLUSTERED ([PublicId]),
    -- One run per work item, whatever the number of its commits; also how a commit finds it.
    CONSTRAINT [UQ_DreamRuns_WorkItemId] UNIQUE NONCLUSTERED ([WorkItemId])
);
GO

-- Serves a pair's runs by time, the composite FK, and the workspace purge.
CREATE NONCLUSTERED INDEX [IX_DreamRuns_Workspace_Collection_StartedAt]
    ON [dbo].[DreamRuns] ([WorkspaceId], [CollectionId], [StartedAt]);
GO

-- Serves the reconciler's pruning by age: by CompletedAt, and by StartedAt for runs that never completed.
CREATE NONCLUSTERED INDEX [IX_DreamRuns_CompletedAt_StartedAt]
    ON [dbo].[DreamRuns] ([CompletedAt], [StartedAt])
    INCLUDE ([WorkItemId]);
