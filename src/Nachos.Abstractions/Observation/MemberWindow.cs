namespace Nachos.Abstractions.Observation;

/// <summary>
/// One membership window as the observer rule sees it: the member's session-level <c>observe_others</c> (null means "not
/// set", the default, false) and the half-open range of message <c>Seq</c> it covers, <c>FromSeq &lt;= seq &lt; ToSeq</c>
/// (open-ended while the member is active). A peer has one window per join, so a rejoining peer has several.
/// </summary>
/// <remarks>
/// Windows are bounded by <c>Seq</c>, the session's arrival order, never by a message's <c>CreatedAt</c>: a caller can
/// backdate a message but cannot place it inside a window that was closed when it arrived (spec §9.4).
/// </remarks>
public sealed record MemberWindow
{
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromSeq"/> is below 1, or <paramref name="toSeq"/> does not exceed it.</exception>
    public MemberWindow(string peerName, bool? observeOthers, long fromSeq, long? toSeq)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSeq, 1);
        if (toSeq is { } end)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(end, fromSeq, nameof(toSeq));
        }

        PeerName = peerName;
        ObserveOthers = observeOthers;
        FromSeq = fromSeq;
        ToSeq = toSeq;
    }

    public string PeerName { get; }

    public bool? ObserveOthers { get; }

    /// <summary>The <c>Seq</c> of the first message the window covers.</summary>
    public long FromSeq { get; }

    /// <summary>The <c>Seq</c> of the first message after the window, or null while it is open.</summary>
    public long? ToSeq { get; }

    public bool IsActiveAt(long seq) => FromSeq <= seq && (ToSeq is null || seq < ToSeq);
}
