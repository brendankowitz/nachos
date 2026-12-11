using Nachos.Abstractions.Domain;

namespace Nachos.Abstractions.Observation;

/// <summary>When a peer that joins a session by appending messages joins it. Both providers apply it.</summary>
public static class SenderJoin
{
    /// <summary>
    /// The <c>Seq</c> of <paramref name="sender"/>'s first message in a batch whose first message is at
    /// <paramref name="firstSeq"/>: where its membership window opens (spec §9.4). Earlier messages of the batch arrived
    /// before the sender joined, whatever their <c>CreatedAt</c>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="sender"/> sent none of <paramref name="messages"/> (names compare ordinally).</exception>
    public static long JoinSeq(IEnumerable<NewMessage> messages, string sender, long firstSeq)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var index = 0;
        foreach (var message in messages)
        {
            if (string.Equals(message.PeerName, sender, StringComparison.Ordinal))
            {
                return firstSeq + index;
            }

            index++;
        }

        throw new ArgumentException($"Peer '{sender}' sent no message in the batch.", nameof(sender));
    }

    /// <summary>
    /// <paramref name="now"/>, or the earliest <c>CreatedAt</c> among <paramref name="sender"/>'s messages in the batch when
    /// that is earlier. A null <c>CreatedAt</c> counts as <paramref name="now"/>. This is the <c>JoinedAt</c> an earlier
    /// build recorded; the SQL Server provider still maintains it as a compatibility projection, but no visibility or
    /// observation decision reads it (see <see cref="JoinSeq"/>).
    /// </summary>
    public static DateTimeOffset JoinedAt(IEnumerable<NewMessage> messages, string sender, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return messages
            .Where(message => string.Equals(message.PeerName, sender, StringComparison.Ordinal))
            .Select(message => message.CreatedAt ?? now)
            .Append(now)
            .Min();
    }
}
