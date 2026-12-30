CREATE TABLE [dbo].[Collections]
(
    [Id]               BIGINT         IDENTITY (1, 1) NOT NULL,
    [WorkspaceId]      BIGINT         NOT NULL,
    [ObserverPeerId]   BIGINT         NOT NULL,
    [ObservedPeerId]   BIGINT         NOT NULL,
    -- The three dream columns are the M5 seam: the Deriver maintains the first two, LastDreamAt is written by dreaming (M5); dream candidate listing and the idle gate read all three.
    [NewExplicitCount] INT            NOT NULL CONSTRAINT [DF_Collections_NewExplicitCount] DEFAULT 0,
    [LastActivityAt]   DATETIMEOFFSET (7) NULL,
    [LastDreamAt]      DATETIMEOFFSET (7) NULL,
    [CreatedAt]        DATETIMEOFFSET (7) NOT NULL, -- application clock; no DB default

    CONSTRAINT [PK_Collections] PRIMARY KEY CLUSTERED ([Id]),
    -- Composite FKs include WorkspaceId: a collection cannot reference another workspace's peers.
    CONSTRAINT [FK_Collections_Observer] FOREIGN KEY ([WorkspaceId], [ObserverPeerId]) REFERENCES [dbo].[Peers] ([WorkspaceId], [Id]),
    CONSTRAINT [FK_Collections_Observed] FOREIGN KEY ([WorkspaceId], [ObservedPeerId]) REFERENCES [dbo].[Peers] ([WorkspaceId], [Id]),
    CONSTRAINT [UQ_Collections_Workspace_Observer_Observed] UNIQUE NONCLUSTERED ([WorkspaceId], [ObserverPeerId], [ObservedPeerId]),
    -- Alternate key: lets child tables use a composite FK that carries WorkspaceId.
    CONSTRAINT [UQ_Collections_Workspace_Id] UNIQUE NONCLUSTERED ([WorkspaceId], [Id])
);
GO

-- Serves the dream scheduler's candidate scan (D1), paged by Id with the dream columns covered. Not filtered
-- (WHERE NewExplicitCount > 0): the project declares ANSI_NULLS OFF, and SQL Server refuses to create a filtered index on a
-- table created that way.
CREATE NONCLUSTERED INDEX [IX_Collections_DreamDue]
    ON [dbo].[Collections] ([Id])
    INCLUDE ([WorkspaceId], [ObserverPeerId], [ObservedPeerId], [NewExplicitCount], [LastActivityAt], [LastDreamAt]);
