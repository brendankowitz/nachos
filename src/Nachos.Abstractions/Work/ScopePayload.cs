using System.Text.Json.Nodes;

namespace Nachos.Abstractions.Work;

/// <summary>The payload of a scope backfill or removal item: which membership, and of which generation.</summary>
public static class ScopePayload
{
    public const string ScopeKey = "scope";
    public const string SessionKey = "session";
    public const string GenerationKey = "generation";

    public static JsonObject Create(string scopeName, string sessionName, int generation) => new()
    {
        [ScopeKey] = scopeName,
        [SessionKey] = sessionName,
        [GenerationKey] = generation,
    };
}
