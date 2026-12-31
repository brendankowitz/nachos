CREATE TABLE [dbo].[Conclusions]
(
    [Id]               BIGINT         IDENTITY (1, 1) NOT NULL,
    [WorkspaceId]      BIGINT         NOT NULL,
    [PublicId]         NVARCHAR (32)  COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [CollectionId]     BIGINT         NOT NULL,
    [SessionId]        BIGINT         NULL,
    [Level]            TINYINT        NOT NULL, -- 0 = explicit, 1 = deductive, 2 = inductive, 3 = contradiction
    [Content]          NVARCHAR (MAX) NOT NULL,
    -- SHA-256 of the content's UTF-16 bytes, filled by the provider (not computed: the project's ANSI_NULLS OFF blocks indexing a
    -- computed column). It is the exact-dedup lookup, since a MAX column cannot be indexed and Content uses the database collation,
    -- which would merge case and accent variants. The provider must match on hash first, then confirm with
    -- Content = @content COLLATE Latin1_General_100_BIN2_UTF8.
    [ContentHash]      BINARY (32)    NOT NULL,
    -- The dimension is fixed in DDL (text-embedding-3-small); startup validates the configured embedding model against it.
    [Embedding]        VECTOR (1536)  NULL,
    [EmbeddingState]   TINYINT        NOT NULL, -- 0 = pending, 1 = synced, 2 = failed
    [TimesDerived]     INT            NOT NULL CONSTRAINT [DF_Conclusions_TimesDerived] DEFAULT 1,
    [PatternType]      NVARCHAR (64)  NULL,
    [Confidence]       FLOAT (53)     NULL,
    [InternalMetadata] NVARCHAR (MAX) NOT NULL CONSTRAINT [DF_Conclusions_InternalMetadata] DEFAULT N'{}',
    [CreatedAt]        DATETIMEOFFSET (7) NOT NULL, -- application clock; no DB default
    [DeletedAt]        DATETIMEOFFSET (7) NULL,     -- tombstone; the reconciler hard-deletes later
    -- What dreams did to the row. Nullable and last, so adding them is a metadata-only, auto-safe change. No FK and no CHECK:
    -- a constraint added to an existing table makes the upgrade need review.
    [DreamCreatedRunId]   BIGINT  NULL, -- the dbo.DreamRuns row whose commit inserted it
    [DreamDeletedRunId]   BIGINT  NULL, -- the run that tombstoned it, directly or by its support cascade; NULL for any other deletion
    [DreamReplacedById]   BIGINT  NULL, -- the conclusion the run named as its replacement; NULL for a cascaded one
    [DreamDeleteCause]    TINYINT NULL, -- 0 = outdated, 1 = superseded, 2 = unsupported (cascade)
    [RestorableUntil]     DATETIMEOFFSET (7) NULL, -- a tombstone a dream left restorable, until then; NULL for every other row
    [PinnedAt]            DATETIMEOFFSET (7) NULL, -- reserved; nothing writes it yet

    CONSTRAINT [PK_Conclusions] PRIMARY KEY CLUSTERED ([Id]),
    -- JSON columns hold a JSON object; each CHECK is written in the form SQL Server stores
    -- (sys.check_constraints.definition), so DacFx sees no drift.
    CONSTRAINT [CK_Conclusions_InternalMetadata_IsJsonObject] CHECK ((isjson([InternalMetadata],OBJECT)=(1))),
    -- An IN list is stored as a reversed OR chain.
    CONSTRAINT [CK_Conclusions_Level] CHECK (([Level]=(3) OR [Level]=(2) OR [Level]=(1) OR [Level]=(0))),
    CONSTRAINT [CK_Conclusions_EmbeddingState] CHECK (([EmbeddingState]=(2) OR [EmbeddingState]=(1) OR [EmbeddingState]=(0))),
    -- Composite FKs include WorkspaceId: a conclusion cannot reference another workspace's collection or session.
    CONSTRAINT [FK_Conclusions_Collections] FOREIGN KEY ([WorkspaceId], [CollectionId]) REFERENCES [dbo].[Collections] ([WorkspaceId], [Id]),
    CONSTRAINT [FK_Conclusions_Sessions] FOREIGN KEY ([WorkspaceId], [SessionId]) REFERENCES [dbo].[Sessions] ([WorkspaceId], [Id]),
    CONSTRAINT [UQ_Conclusions_PublicId] UNIQUE NONCLUSTERED ([PublicId])
);
GO

CREATE NONCLUSTERED INDEX [IX_Conclusions_Collection_DeletedAt_CreatedAt]
    ON [dbo].[Conclusions] ([CollectionId], [DeletedAt], [CreatedAt])
    INCLUDE ([Level]);
GO

-- Serves workspace-level lists by time.
CREATE NONCLUSTERED INDEX [IX_Conclusions_Workspace_DeletedAt_CreatedAt]
    ON [dbo].[Conclusions] ([WorkspaceId], [DeletedAt], [CreatedAt]);
GO

-- Serves session filters and the composite (WorkspaceId, SessionId) FK.
CREATE NONCLUSTERED INDEX [IX_Conclusions_Workspace_Session]
    ON [dbo].[Conclusions] ([WorkspaceId], [SessionId]);
GO

-- Serves exact dedup.
CREATE NONCLUSTERED INDEX [IX_Conclusions_Collection_Level_ContentHash]
    ON [dbo].[Conclusions] ([CollectionId], [Level], [ContentHash]);
GO

-- Serves the reconciler's pending-embedding scan. Not filtered (WHERE EmbeddingState = 0): the project declares
-- ANSI_NULLS OFF (the box defaults), and SQL Server refuses to create a filtered index on a table created that way.
CREATE NONCLUSTERED INDEX [IX_Conclusions_EmbeddingState]
    ON [dbo].[Conclusions] ([EmbeddingState]);
GO

-- Serves the same scan while tombstones are kept: they are pending too, and there can be far more of them than live ones.
CREATE NONCLUSTERED INDEX [IX_Conclusions_EmbeddingState_DeletedAt]
    ON [dbo].[Conclusions] ([EmbeddingState], [DeletedAt]);
GO

-- Served the tombstone purge before tombstones could be kept. No statement needs it any more; it stays so that the upgrade only
-- adds to the schema. Older builds are stopped before the upgrade, so none relies on it.
CREATE NONCLUSTERED INDEX [IX_Conclusions_DeletedAt]
    ON [dbo].[Conclusions] ([DeletedAt]);
GO

-- Serves the reconciler's two tombstone purges: by age (RestorableUntil IS NULL AND DeletedAt <= cutoff) and by the end of the
-- restore window (RestorableUntil <= now). Neither reads a row that is still restorable.
CREATE NONCLUSTERED INDEX [IX_Conclusions_RestorableUntil_DeletedAt]
    ON [dbo].[Conclusions] ([RestorableUntil], [DeletedAt])
    INCLUDE ([WorkspaceId], [CollectionId]);
GO

-- Serve reading what one dream run created and deleted.
CREATE NONCLUSTERED INDEX [IX_Conclusions_DreamCreatedRunId]
    ON [dbo].[Conclusions] ([DreamCreatedRunId]);
GO

CREATE NONCLUSTERED INDEX [IX_Conclusions_DreamDeletedRunId]
    ON [dbo].[Conclusions] ([DreamDeletedRunId]);
