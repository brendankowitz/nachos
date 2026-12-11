namespace Nachos.Abstractions.Observation;

/// <summary>
/// One session membership by the timestamp interval an earlier build used: the member's session-level
/// <c>observe_others</c> (null means "not set", the default, false) and the interval it is active,
/// <c>JoinedAt &lt;= t &lt; LeftAt</c>. The stores resolve observers over <see cref="MemberWindow"/>s instead.
/// </summary>
public sealed record MemberObservation(
    string PeerName, bool? ObserveOthers, DateTimeOffset JoinedAt, DateTimeOffset? LeftAt)
{
    public bool IsActiveAt(DateTimeOffset at) => JoinedAt <= at && (LeftAt is null || at < LeftAt);
}
