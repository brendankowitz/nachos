using System.Text.Json.Nodes;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>The arguments of the dream mutation tools, as the model sends them.</summary>
internal static class DreamArgs
{
    /// <summary><c>update_peer_card</c> with <paramref name="entries"/>, each built by <see cref="Entry"/> or <see cref="Unsourced"/>.</summary>
    public static JsonObject Card(params JsonObject[] entries) => new() { ["entries"] = new JsonArray(entries) };

    /// <summary><c>update_peer_card</c> whose every entry of <paramref name="texts"/> cites <paramref name="source"/> alone.</summary>
    public static JsonObject CardCiting(string source, params string[] texts) =>
        Card([.. texts.Select(text => Entry(text, source))]);

    /// <summary><paramref name="card"/> with <c>removed</c>: each of <paramref name="entries"/>, citing <paramref name="source"/>.</summary>
    public static JsonObject Removing(this JsonObject card, string source, params string[] entries)
    {
        card["removed"] = new JsonArray([.. entries.Select(text => Entry(text, source))]);
        return card;
    }

    /// <summary>A card entry with <c>source_ids</c> <paramref name="sources"/>, an empty array when there are none.</summary>
    public static JsonObject Entry(string text, params string[] sources) =>
        new() { ["text"] = text, ["source_ids"] = Ids(sources) };

    /// <summary>A card entry without the <c>source_ids</c> property.</summary>
    public static JsonObject Unsourced(string text) => new() { ["text"] = text };

    /// <summary><c>delete_conclusions</c> with <paramref name="items"/>, each built by <see cref="Deletion"/>.</summary>
    public static JsonObject Deletions(params JsonObject[] items) => new() { ["items"] = new JsonArray(items) };

    public static JsonObject Deletion(string id, string replacedBy, string reason = "outdated") =>
        new() { ["id"] = id, ["reason"] = reason, ["replaced_by"] = replacedBy };

    public static JsonArray Ids(IEnumerable<string> ids) => new([.. ids.Select(id => JsonValue.Create(id))]);
}
