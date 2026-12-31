namespace Nachos.Abstractions.Observation;

/// <summary>
/// Decides which peers form memories of a message. Both providers apply it once, when the message is appended, and the
/// result is stored with the work; nothing re-resolves it later.
/// </summary>
/// <remarks>
/// Defaults follow Honcho's public documentation: <c>observe_me</c> is true and <c>observe_others</c> false unless set.
/// </remarks>
public static class ObserverRule
{
    /// <summary>
    /// The observers of a message <paramref name="sender"/> sent at <c>Seq</c> <paramref name="seq"/>, ordinal-sorted and
    /// distinct. Nobody observes a sender whose peer-level or session-level <c>observe_me</c> is false. Otherwise the
    /// sender observes itself, and so does every other member with a window holding <paramref name="seq"/> and a
    /// session-level <c>observe_others</c> of true. This is the rule both providers apply (spec §10.2).
    /// </summary>
    /// <param name="sender">The sender's settings.</param>
    /// <param name="windows">The session's membership windows, current and former; the sender's own are ignored.</param>
    /// <param name="seq">The message's <c>Seq</c>.</param>
    public static IReadOnlyList<string> Resolve(PeerObservation sender, IReadOnlyList<MemberWindow> windows, long seq)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(windows);
        return Observers(sender, windows.Where(window => window.IsActiveAt(seq)).Select(window => (window.PeerName, window.ObserveOthers)));
    }

    /// <summary>
    /// The observers of a message <paramref name="sender"/> sent at <paramref name="at"/>, by the timestamp windows an
    /// earlier build used. Kept for callers outside the stores; the stores resolve by <c>Seq</c> (see the other overload),
    /// because a timestamp window lets a backdated message reach a peer that was not a member when it arrived.
    /// </summary>
    /// <param name="sender">The sender's settings.</param>
    /// <param name="members">The session's memberships, current and former; the sender's own is ignored.</param>
    /// <param name="at">The message's <c>CreatedAt</c>.</param>
    public static IReadOnlyList<string> Resolve(
        PeerObservation sender, IReadOnlyList<MemberObservation> members, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(members);
        return Observers(sender, members.Where(member => member.IsActiveAt(at)).Select(member => (member.PeerName, member.ObserveOthers)));
    }

    /// <summary>
    /// A message's observers with the observers of the scopes that hold its session, ordinal-sorted and distinct. A scope
    /// is no member, so no window applies to it: it observes each message a peer observes, and none that none does.
    /// </summary>
    /// <param name="observers">What <see cref="Resolve(PeerObservation, IReadOnlyList{MemberWindow}, long)"/> gave.</param>
    /// <param name="scopeObservers">The observer of each scope that holds the session.</param>
    public static IReadOnlyList<string> WithScopes(IReadOnlyList<string> observers, IReadOnlyCollection<string> scopeObservers)
    {
        ArgumentNullException.ThrowIfNull(observers);
        ArgumentNullException.ThrowIfNull(scopeObservers);
        return observers.Count == 0 || scopeObservers.Count == 0
            ? observers
            : [.. observers.Union(scopeObservers, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static IReadOnlyList<string> Observers(PeerObservation sender, IEnumerable<(string PeerName, bool? ObserveOthers)> activeMembers)
    {
        if (sender.PeerObserveMe == false || sender.SessionObserveMe == false)
        {
            return [];
        }

        var observers = activeMembers
            .Where(member => member.ObserveOthers == true
                && !string.Equals(member.PeerName, sender.PeerName, StringComparison.Ordinal))
            .Select(member => member.PeerName)
            .Append(sender.PeerName)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return [.. observers];
    }
}
