using System.Text.Json;
using Nachos.Abstractions.Domain;

namespace Nachos.DataLayer.SqlServer.Storage;

/// <summary>The stored form of a dream run's card snapshots: <c>{"entries": [...], "entry_sources": {...}}</c>.</summary>
internal static class DreamCardJson
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static string? Write(DreamCardSnapshot? snapshot) =>
        snapshot is null ? null : JsonSerializer.Serialize(snapshot, Options);

    public static DreamCardHistory Read(string? before, string? after, DateTimeOffset? afterUpdatedAt) =>
        new(ReadSnapshot(before), ReadSnapshot(after), afterUpdatedAt);

    private static DreamCardSnapshot? ReadSnapshot(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<DreamCardSnapshot>(json, Options);
}
