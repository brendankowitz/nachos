using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

namespace Nachos.Mcp;

// The entries of the lists that the write tools take. Their schema is all a model has to write one, and it accepts nothing else,
// so that a misspelled member is refused and not ignored.

/// <summary>A member of a session. REST takes a map from ids to settings, whose shape a schema can only describe in words.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SessionPeerInput(
    [property: JsonPropertyName("peer_id"), Description("The peer id. A peer that does not exist is created.")] string PeerId,
    [property: JsonPropertyName("observe_me"), Description("Whether conclusions are drawn about this peer from what it says in the session; true when omitted, but always off if the peer's own configuration turns it off.")] bool? ObserveMe = null,
    [property: JsonPropertyName("observe_others"), Description("Whether this peer draws conclusions about the other peers of the session; false when omitted.")] bool? ObserveOthers = null)
{
    /// <exception cref="NachosValidationException">An entry is null, or two name the same peer; REST refuses both.</exception>
    public static Dictionary<string, SessionPeerConfig> Map(IReadOnlyList<SessionPeerInput> peers)
    {
        Dictionary<string, SessionPeerConfig> map = new(StringComparer.Ordinal);
        foreach (var peer in ToolInputs.Entries(peers, "peers"))
        {
            if (!map.TryAdd(peer.PeerId, new(peer.ObserveMe, peer.ObserveOthers)))
            {
                throw new NachosValidationException("peers names the same peer twice.");
            }
        }

        return map;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MessageInput(
    [property: JsonPropertyName("peer_id"), Description("The peer who said it. A peer that does not exist is created, and it becomes a member of the session.")] string PeerId,
    [property: JsonPropertyName("content"), Description("The text, at most 25,000 characters.")] string Content,
    [property: JsonPropertyName("metadata"), Description("An object to store with the message.")] JsonObject? Metadata = null,
    [property: JsonPropertyName("created_at"), Description("When it was said, as an ISO 8601 time such as 2026-01-01T12:00:00Z; now when omitted. A time without an offset is UTC.")] DateTime? CreatedAt = null)
{
    /// <summary>
    /// The moment that <see cref="CreatedAt"/> names. A DateTime still knows whether its text had an offset; a DateTimeOffset
    /// would have taken the time zone of this process, which over stdio is the user's and over HTTP the server's.
    /// </summary>
    public DateTimeOffset? Moment() => CreatedAt is { } time
        ? new(time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime())
        : null;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ConclusionInput(
    [property: JsonPropertyName("content"), Description("The statement, 1 to 65,535 characters.")] string Content,
    [property: JsonPropertyName("observer_id"), Description("The peer who holds it.")] string ObserverId,
    [property: JsonPropertyName("observed_id"), Description("The peer it is about; the same as observer_id for what a peer holds about itself.")] string ObservedId,
    [property: JsonPropertyName("session_id"), Description("The session it was stated in, if any.")] string? SessionId = null);

internal static class ToolInputs
{
    public static IEnumerable<T> Entries<T>(IReadOnlyList<T> list, string name) where T : class =>
        list.Any(entry => entry is null) ? throw new NachosValidationException($"{name} must not hold null.") : list;
}
