using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary>What a chat that names a scope lets the model see, as JSON and as a stream.</summary>
public sealed class ScopedChatTests : ChatApiTest
{
    private const string Sessions = W + "/sessions";

    // One scope reads what the scope's observer holds; a list keeps the request's peer and narrows its own memory.
    [Theory]
    [InlineData("\"team\"", false, "scope holds", "alice holds")]
    [InlineData("\"team\"", true, "scope holds", "alice holds")]
    [InlineData("[\"team\"]", false, "alice holds", "scope holds")]
    [InlineData("[\"team\"]", true, "alice holds", "scope holds")]
    public async Task TheModelSeesOnlyWhatTheScopeShows(string scope, bool stream, string shown, string other)
    {
        Model = new ScriptedChatClient().CallWhileToolsOffered(
            DialecticToolNames.SearchConclusions, new JsonObject { ["query"] = "holds" }, "done");
        await Post("/v3/workspaces", """{"id":"w"}""");
        await Post(Sessions, """{"id":"in","peers":{"alice":{}}}""");
        await Post(Sessions, """{"id":"out","peers":{"alice":{}}}""");
        await Post(W + "/scopes", """{"id":"team"}""", 201);
        await Post(W + "/scopes/team/sessions", """{"session_ids":["in"]}""", 204);
        // Inserted through the store: no request can write as a scope's observer.
        var store = Host!.Services.GetRequiredService<IMemoryStore>();
        using var embeddings = new DeterministicEmbeddingGenerator();
        foreach (var (observer, holder) in new[] { ("scope.team", "scope"), ("alice", "alice") })
        {
            foreach (var (session, place) in new[] { ("in", "inside"), ("out", "outside") })
            {
                var content = $"{holder} holds {place}";
                var vector = (await embeddings.GenerateAsync([content]))[0].Vector;
                await store.Conclusions.InsertAsync(
                    "w", [new NewConclusion(observer, "alice", session, ConclusionLevel.Explicit, content, vector, [], null)],
                    CancellationToken.None);
            }
        }

        var body = $$"""{"query":"what holds?","include_evidence":true,"scope":{{scope}},"stream":{{(stream ? "true" : "false")}}}""";
        var response = await ChatRaw(body);

        response.Status.ShouldBe(HttpStatusCode.OK, response.Text);
        var evidence = stream
            ? Frames(response.Text)[^1]["evidence"]!.ToJsonString()
            : JsonDocument.Parse(response.Text).RootElement.GetProperty("evidence").GetRawText();
        foreach (var seen in new[] { Sent(Model), evidence })
        {
            seen.ShouldContain($"{shown} inside");
            seen.ShouldNotContain($"{shown} outside");
            seen.ShouldNotContain($"{other} inside");
            seen.ShouldNotContain($"{other} outside");
        }
    }
}
