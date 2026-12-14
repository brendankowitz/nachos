using Microsoft.EntityFrameworkCore;
using Nachos.DataLayer.SqlServer.Entities;

namespace Nachos.DataLayer.SqlServer.Storage;

/// <summary>
/// The membership windows of <c>dbo.SessionPeerWindows</c> (spec entry 18): every window of message <c>Seq</c> a peer
/// has been a member of a session for. They, not <c>SessionPeers.JoinedAt</c>/<c>LeftAt</c>, decide a fenced session's
/// visibility and observers, except that an open window counts only while its membership is active: an earlier build's
/// leave can leave one open behind an inactive row (see <see cref="DiscardStaleAsync"/>). Every step runs under the
/// caller's session lock (see <see cref="Upserts"/>), in its transaction, so the fence, the roster, the windows and the
/// messages commit or roll back together.
/// </summary>
internal static class MembershipWindows
{
    /// <summary>
    /// Fences a session written only by an earlier build, before its first membership change or append: the fence
    /// <c>F</c> is <paramref name="at"/>, or the session's next <c>Seq</c> when null. Each membership's
    /// <c>JoinedAt</c>/<c>LeftAt</c> is copied, once and for all, to <c>LegacyJoinedAt</c>/<c>LegacyLeftAt</c>, which
    /// keep deciding the messages below <c>F</c>; an active member gets an open window from <c>F</c>, a former member none.
    /// A session already fenced is untouched.
    /// </summary>
    public static Task FenceAsync(NachosDbContext db, SessionKey session, long? at, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            """
            DECLARE @fenced TABLE (Seq BIGINT NOT NULL);
            UPDATE dbo.Sessions SET MembershipFenceSeq = COALESCE(@at, NextMessageSeq)
            OUTPUT inserted.MembershipFenceSeq INTO @fenced
            WHERE WorkspaceId = @workspace AND Id = @session AND MembershipFenceSeq IS NULL;
            IF EXISTS (SELECT 1 FROM @fenced)
            BEGIN
                UPDATE dbo.SessionPeers SET LegacyJoinedAt = JoinedAt, LegacyLeftAt = LeftAt
                WHERE WorkspaceId = @workspace AND SessionId = @session;
                INSERT dbo.SessionPeerWindows (WorkspaceId, SessionId, PeerId, FromSeq)
                SELECT sp.WorkspaceId, sp.SessionId, sp.PeerId, f.Seq
                FROM dbo.SessionPeers AS sp CROSS JOIN @fenced AS f
                WHERE sp.WorkspaceId = @workspace AND sp.SessionId = @session AND sp.LeftAt IS NULL;
            END
            """,
            [
                SqlParameters.OptionalLong("@at", at),
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
            ],
            ct);

    /// <summary>
    /// Opens a window for the member at <paramref name="fromSeq"/>, or at the session's next <c>Seq</c> when null, unless
    /// it has an open one. The membership row must exist.
    /// </summary>
    public static Task OpenAsync(NachosDbContext db, SessionKey session, long peerId, long? fromSeq, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            """
            IF NOT EXISTS (
                SELECT 1 FROM dbo.SessionPeerWindows
                WHERE WorkspaceId = @workspace AND SessionId = @session AND PeerId = @peer AND ToSeq IS NULL)
                INSERT dbo.SessionPeerWindows (WorkspaceId, SessionId, PeerId, FromSeq)
                SELECT WorkspaceId, Id, @peer, COALESCE(@from, NextMessageSeq)
                FROM dbo.Sessions WHERE WorkspaceId = @workspace AND Id = @session;
            """,
            [
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.Long("@peer", peerId),
                SqlParameters.OptionalLong("@from", fromSeq),
            ],
            ct);

    /// <summary>
    /// Closes the open windows before the session's next <c>Seq</c>: of the members named in
    /// <paramref name="namesJson"/> (a JSON array), or, when <paramref name="exceptNamed"/>, of every member not named.
    /// A window that would close at its own <c>FromSeq</c> holds no message and is deleted instead. So is a stale window
    /// (see <see cref="DiscardStaleAsync"/>): closing it here would date its end to this write, not to the earlier
    /// build's leave, and turn messages the peer never saw as a member into its history. Call it before the memberships'
    /// <c>LeftAt</c> is stamped: it tells an active member (to be closed) from an inactive one (stale) by that column.
    /// </summary>
    public static Task CloseAsync(
        NachosDbContext db, SessionKey session, string namesJson, bool exceptNamed, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            """
            DECLARE @next BIGINT = (SELECT NextMessageSeq FROM dbo.Sessions WHERE WorkspaceId = @workspace AND Id = @session);
            DECLARE @targeted TABLE (PeerId BIGINT NOT NULL PRIMARY KEY, IsStale BIT NOT NULL);
            INSERT @targeted (PeerId, IsStale)
            SELECT w.PeerId, CASE WHEN sp.LeftAt IS NULL THEN 0 ELSE 1 END
            FROM dbo.SessionPeerWindows AS w
            JOIN dbo.SessionPeers AS sp ON sp.WorkspaceId = w.WorkspaceId AND sp.SessionId = w.SessionId AND sp.PeerId = w.PeerId
            JOIN dbo.Peers AS p ON p.WorkspaceId = w.WorkspaceId AND p.Id = w.PeerId
            WHERE w.WorkspaceId = @workspace AND w.SessionId = @session AND w.ToSeq IS NULL
              AND @named = CASE WHEN EXISTS (
                    SELECT 1 FROM OPENJSON(@names) AS n
                    WHERE n.[value] COLLATE Latin1_General_100_BIN2 = p.Name AND DATALENGTH(n.[value]) = DATALENGTH(p.Name))
                  THEN 1 ELSE 0 END;
            UPDATE w SET ToSeq = @next
            FROM dbo.SessionPeerWindows AS w JOIN @targeted AS t ON t.PeerId = w.PeerId
            WHERE w.WorkspaceId = @workspace AND w.SessionId = @session AND w.ToSeq IS NULL
              AND t.IsStale = 0 AND w.FromSeq < @next;
            DELETE w
            FROM dbo.SessionPeerWindows AS w JOIN @targeted AS t ON t.PeerId = w.PeerId
            WHERE w.WorkspaceId = @workspace AND w.SessionId = @session AND w.ToSeq IS NULL;
            """,
            [
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.LongText("@names", namesJson),
                SqlParameters.Bit("@named", !exceptNamed),
            ],
            ct);

    /// <summary>
    /// Deletes the peer's stale window: an open window whose membership is inactive, which only an earlier build's leave
    /// leaves behind (it stamps <c>LeftAt</c> and knows nothing of windows). Readers already ignore it; a native rejoin
    /// calls this before reactivating the membership, so the stale window can neither come back into force nor block the
    /// fresh one, and a native leave discards it (see <see cref="CloseAsync"/>). Its true end is unknown, so its messages
    /// are given up rather than guessed at; the peer's closed windows and frozen legacy interval are kept. Call it before
    /// the membership is reactivated.
    /// </summary>
    public static Task DiscardStaleAsync(NachosDbContext db, SessionKey session, long peerId, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            """
            DELETE w
            FROM dbo.SessionPeerWindows AS w
            JOIN dbo.SessionPeers AS sp ON sp.WorkspaceId = w.WorkspaceId AND sp.SessionId = w.SessionId AND sp.PeerId = w.PeerId
            WHERE w.WorkspaceId = @workspace AND w.SessionId = @session AND w.PeerId = @peer
              AND w.ToSeq IS NULL AND sp.LeftAt IS NOT NULL;
            """,
            [
                SqlParameters.Long("@workspace", session.WorkspaceId),
                SqlParameters.Long("@session", session.SessionId),
                SqlParameters.Long("@peer", peerId),
            ],
            ct);
}
