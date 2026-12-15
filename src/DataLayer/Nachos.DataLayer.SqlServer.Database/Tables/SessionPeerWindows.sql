-- A membership's windows of message Seq (spec entry 18): the peer is a member of the session for every Seq in
-- [FromSeq, ToSeq). ToSeq NULL is the open window of a membership; a membership has at most one, and it may hold no
-- message yet. Windows are disjoint. A closed window holds at least one Seq: a leave at the open window's own FromSeq
-- deletes the window instead of closing it. An open window counts only while its membership is active; one left
-- behind an inactive membership by an earlier build's leave is stale, ignored by readers and discarded by the peer's
-- next native leave or rejoin. Rows are otherwise never rewritten except to close the open window, and go with the
-- session (deletion purge).
CREATE TABLE [dbo].[SessionPeerWindows]
(
    [WorkspaceId] BIGINT NOT NULL,
    [SessionId]   BIGINT NOT NULL,
    [PeerId]      BIGINT NOT NULL,
    [FromSeq]     BIGINT NOT NULL,
    [ToSeq]       BIGINT NULL,

    CONSTRAINT [PK_SessionPeerWindows] PRIMARY KEY CLUSTERED ([WorkspaceId], [SessionId], [PeerId], [FromSeq]),
    CONSTRAINT [FK_SessionPeerWindows_SessionPeers] FOREIGN KEY ([WorkspaceId], [SessionId], [PeerId])
        REFERENCES [dbo].[SessionPeers] ([WorkspaceId], [SessionId], [PeerId]),
    -- Each CHECK is written in the form SQL Server stores. Seq starts at 1; a closed window is never empty.
    CONSTRAINT [CK_SessionPeerWindows_FromSeq] CHECK (([FromSeq]>(0))),
    CONSTRAINT [CK_SessionPeerWindows_Range] CHECK (([ToSeq] IS NULL OR [ToSeq]>[FromSeq]))
);
GO

-- At most one open window per membership, and no two windows closing at the same ToSeq. A unique index admits a
-- single NULL per member tuple, so this unfiltered index on (membership, ToSeq) bounds the open window to one. It is
-- deliberately not filtered (WHERE [ToSeq] IS NULL): both SQL projects default ANSI_NULLS OFF, which a filtered
-- index cannot be created under (SQL1935), as the other tables document; the ANSI options are left unchanged.
CREATE UNIQUE NONCLUSTERED INDEX [UX_SessionPeerWindows_Open]
    ON [dbo].[SessionPeerWindows] ([WorkspaceId], [SessionId], [PeerId], [ToSeq]);
