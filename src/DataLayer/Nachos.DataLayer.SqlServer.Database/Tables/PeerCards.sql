CREATE TABLE [dbo].[PeerCards]
(
    [Id]             BIGINT         IDENTITY (1, 1) NOT NULL,
    [WorkspaceId]    BIGINT         NOT NULL,
    [ObserverPeerId] BIGINT         NOT NULL,
    [ObservedPeerId] BIGINT         NOT NULL,
    [Entries]        NVARCHAR (MAX) NOT NULL,
    [UpdatedAt]      DATETIMEOFFSET (7) NOT NULL, -- application clock; no DB default
    [UpdatedBy]      TINYINT        NOT NULL,     -- 0 = api, 1 = dream
    -- A JSON object, entry text to source conclusion ids; NULL or an unknown text is an entry written through the API.
    -- Nullable and last, so adding it is a metadata-only, auto-safe change.
    -- No ISJSON CHECK, unlike the other JSON columns (ADR-0011): a constraint added to an existing table makes the upgrade
    -- need review. The reader takes any value of another shape to mean that no sources are known.
    [EntrySources]   NVARCHAR (MAX) NULL,

    CONSTRAINT [PK_PeerCards] PRIMARY KEY CLUSTERED ([Id]),
    -- Entries is a JSON array; written in the form SQL Server stores (sys.check_constraints.definition), so DacFx sees no drift.
    CONSTRAINT [CK_PeerCards_Entries_IsJsonArray] CHECK ((isjson([Entries],ARRAY)=(1))),
    CONSTRAINT [CK_PeerCards_UpdatedBy] CHECK (([UpdatedBy]=(1) OR [UpdatedBy]=(0))),
    CONSTRAINT [FK_PeerCards_Observer] FOREIGN KEY ([WorkspaceId], [ObserverPeerId]) REFERENCES [dbo].[Peers] ([WorkspaceId], [Id]),
    CONSTRAINT [FK_PeerCards_Observed] FOREIGN KEY ([WorkspaceId], [ObservedPeerId]) REFERENCES [dbo].[Peers] ([WorkspaceId], [Id]),
    CONSTRAINT [UQ_PeerCards_Workspace_Observer_Observed] UNIQUE NONCLUSTERED ([WorkspaceId], [ObserverPeerId], [ObservedPeerId])
);
