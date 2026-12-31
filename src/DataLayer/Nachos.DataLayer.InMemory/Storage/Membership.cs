using System.Collections.Immutable;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Observation;

namespace Nachos.DataLayer.InMemory.Storage;

/// <summary>
/// A peer's membership history of one session: its config and every window of message <c>Seq</c> it has been a member
/// for. A member who left keeps the row, with its windows, and is active again from the next message when it rejoins.
/// </summary>
/// <param name="ClosedWindows">Earlier windows, half-open <c>[FromSeq, ToSeq)</c>, ascending and disjoint; none is empty.</param>
/// <param name="OpenFromSeq">Where the current window opened, or null when the peer is not an active member.</param>
internal sealed record Membership(
    SessionPeerConfig Config, ImmutableList<(long FromSeq, long ToSeq)> ClosedWindows, long? OpenFromSeq)
{
    /// <summary>A new member whose first window opens at <paramref name="seq"/>.</summary>
    public static Membership From(SessionPeerConfig config, long seq) => new(config, [], seq);

    /// <summary>A former member with no window: one that joined and left before any message arrived.</summary>
    public static Membership Former(SessionPeerConfig config) => new(config, [], null);

    public bool IsActive => OpenFromSeq is not null;

    /// <summary>Opens a window at <paramref name="seq"/>; an active member keeps its open window.</summary>
    public Membership Join(long seq) => IsActive ? this : this with { OpenFromSeq = seq };

    /// <summary>Closes the open window before <paramref name="seq"/>, dropping it when it covers nothing; a no-op when not active.</summary>
    public Membership Leave(long seq) => OpenFromSeq is not { } from
        ? this
        : this with { ClosedWindows = from < seq ? ClosedWindows.Add((from, seq)) : ClosedWindows, OpenFromSeq = null };

    /// <summary>
    /// The membership as a session that ends before <paramref name="next"/> holds it: no window reaches past it, and an
    /// active member whose window opened later is a member from it.
    /// </summary>
    public Membership CutAt(long next) => this with
    {
        ClosedWindows =
        [
            .. ClosedWindows
                .Where(window => window.FromSeq < next)
                .Select(window => (window.FromSeq, Math.Min(window.ToSeq, next))),
        ],
        OpenFromSeq = OpenFromSeq is { } from ? Math.Min(from, next) : null,
    };

    /// <summary>True when a window holds <paramref name="seq"/>.</summary>
    public bool Covers(long seq) =>
        OpenFromSeq <= seq || ClosedWindows.Exists(window => window.FromSeq <= seq && seq < window.ToSeq);

    /// <summary>The windows as the observer rule sees them.</summary>
    public IEnumerable<MemberWindow> Windows(string peerName) =>
        ClosedWindows
            .Select(window => new MemberWindow(peerName, Config.ObserveOthers, window.FromSeq, window.ToSeq))
            .Concat(OpenFromSeq is { } from ? [new MemberWindow(peerName, Config.ObserveOthers, from, null)] : []);
}
