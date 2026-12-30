-- A session's membership of a scope. A removed membership keeps its row, so the generation goes on counting when the
-- session joins again. JoinSeq is the session's next message Seq at the last join: earlier messages are the backfill's.
CREATE TABLE [dbo].[ScopeSessions]
(
    [WorkspaceId]       BIGINT  NOT NULL,
    [ScopeId]           BIGINT  NOT NULL,
    [SessionId]         BIGINT  NOT NULL,
    [Generation]        INT     NOT NULL,
    [JoinSeq]           BIGINT  NOT NULL,
    [AddedAt]           DATETIMEOFFSET (7) NOT NULL, -- application clock; no DB default
    [RemovedAt]         DATETIMEOFFSET (7) NULL,
    [BackfillState]     TINYINT NOT NULL, -- 0 = pending, 1 = completed, 2 = failed
    [BackfillCursor]    BIGINT  NOT NULL CONSTRAINT [DF_ScopeSessions_BackfillCursor] DEFAULT 0,
    [DocsCopied]        INT     NOT NULL CONSTRAINT [DF_ScopeSessions_DocsCopied] DEFAULT 0,
    [BackfillUpdatedAt] DATETIMEOFFSET (7) NOT NULL, -- application clock; no DB default
    CONSTRAINT [PK_ScopeSessions] PRIMARY KEY CLUSTERED ([ScopeId], [SessionId]),
    CONSTRAINT [FK_ScopeSessions_Scopes] FOREIGN KEY ([WorkspaceId], [ScopeId]) REFERENCES [dbo].[Scopes] ([WorkspaceId], [Id]),
    CONSTRAINT [FK_ScopeSessions_Sessions] FOREIGN KEY ([WorkspaceId], [SessionId]) REFERENCES [dbo].[Sessions] ([WorkspaceId], [Id]),
    CONSTRAINT [CK_ScopeSessions_BackfillState] CHECK (([BackfillState]=(2) OR [BackfillState]=(1) OR [BackfillState]=(0)))
);
GO

-- A scope's current members, by how long each has been one.
CREATE NONCLUSTERED INDEX [IX_ScopeSessions_Scope_AddedAt]
    ON [dbo].[ScopeSessions] ([ScopeId], [RemovedAt], [AddedAt], [SessionId]);
GO

-- A session's scopes, and its purge.
CREATE NONCLUSTERED INDEX [IX_ScopeSessions_Workspace_Session]
    ON [dbo].[ScopeSessions] ([WorkspaceId], [SessionId])
    INCLUDE ([RemovedAt], [Generation]);
