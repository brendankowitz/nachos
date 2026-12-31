-- A scope: a named set of sessions and the internal peer that observes them. Revision counts membership changes and
-- RemovalRevision the ones that removed a session; PurgedRevision is the last RemovalRevision whose copies are gone.
CREATE TABLE [dbo].[Scopes]
(
    [Id]              BIGINT         IDENTITY (1, 1) NOT NULL,
    [WorkspaceId]     BIGINT         NOT NULL,
    [Name]            NVARCHAR (506) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [ObserverPeerId]  BIGINT         NOT NULL,
    [Metadata]        NVARCHAR (MAX) NOT NULL CONSTRAINT [DF_Scopes_Metadata] DEFAULT N'{}',
    [Revision]        BIGINT         NOT NULL CONSTRAINT [DF_Scopes_Revision] DEFAULT 0,
    [RemovalRevision] BIGINT         NOT NULL CONSTRAINT [DF_Scopes_RemovalRevision] DEFAULT 0,
    [PurgedRevision]  BIGINT         NOT NULL CONSTRAINT [DF_Scopes_PurgedRevision] DEFAULT 0,
    [CreatedAt]       DATETIMEOFFSET (7) NOT NULL, -- application clock; no DB default
    CONSTRAINT [PK_Scopes] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_Scopes_Metadata_IsJsonObject] CHECK ((isjson([Metadata],OBJECT)=(1))),
    CONSTRAINT [FK_Scopes_Workspaces] FOREIGN KEY ([WorkspaceId]) REFERENCES [dbo].[Workspaces] ([Id]),
    CONSTRAINT [FK_Scopes_Peers] FOREIGN KEY ([WorkspaceId], [ObserverPeerId]) REFERENCES [dbo].[Peers] ([WorkspaceId], [Id]),
    CONSTRAINT [UQ_Scopes_Workspace_Name] UNIQUE NONCLUSTERED ([WorkspaceId], [Name]),
    CONSTRAINT [UQ_Scopes_Workspace_Observer] UNIQUE NONCLUSTERED ([WorkspaceId], [ObserverPeerId]),
    CONSTRAINT [UQ_Scopes_Workspace_Id] UNIQUE NONCLUSTERED ([WorkspaceId], [Id])
);
