-- A membership's windows of message Seq (spec entry 18): the peer is a member of the session for every Seq in
-- [FromSeq, ToSeq). ToSeq NULL is the open window of an active member; a membership has at most one. Windows are
-- disjoint, and none is empty (a leave at its own FromSeq deletes the window instead of closing it). Rows are never
-- rewritten except to close the open window; they go only with the session (deletion purge).
CREATE TABLE [dbo].[SessionPeerWindows]
(
    [WorkspaceId] BIGINT NOT NULL,
    [SessionId]   BIGINT NOT NULL,
    [PeerId]      BIGINT NOT NULL,
    [FromSeq]     BIGINT NOT NULL,
    [ToSeq]       BIGINT NULL,

    CONSTRAINT [PK_SessionPeerWindows] PRIMARY KEY CLUSTERED ([WorkspaceId], [SessionId], [PeerId], [FromSeq]),
    CONSTRAINT [FK_SessionPeerWindows_SessionPeers] FOREIGN KEY ([WorkspaceId], [SessionId], [PeerId])
        REFERENCES [dbo].[SessionPeers] ([WorkspaceId], [SessionId], [PeerId])
);
