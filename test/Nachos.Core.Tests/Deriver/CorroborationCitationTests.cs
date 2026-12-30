using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Shouldly;
using static Nachos.Core.Tests.Deriver.DeriverFixture;

namespace Nachos.Core.Tests.Deriver;

/// <summary>
/// A conclusion the Deriver derives again cites every message that states it, not only the messages that first produced it
/// (spec §9.4 item 14), through the Deriver and the in-memory store.
/// </summary>
public sealed class CorroborationCitationTests : IDisposable
{
    private static CancellationToken Ct => CancellationToken.None;

    private readonly DeriverFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    /// <summary>Alice's explicit conclusion that already cites <paramref name="cited"/>, as an earlier batch left it.</summary>
    private async Task<ConclusionRecord> ExistingAsync(string content, ReadOnlyMemory<float> embedding, params string[] cited) =>
        (await _fixture.Store.Conclusions.InsertAsync(
            WorkspaceId,
            [
                new NewConclusion(
                    "alice",
                    "alice",
                    SessionId,
                    ConclusionLevel.Explicit,
                    content,
                    embedding,
                    [],
                    new JsonObject { ["source_message_ids"] = new JsonArray([.. cited.Select(id => JsonValue.Create(id))]) }),
            ],
            Ct)).Single();

    private async Task<ConclusionRecord> AliceConclusionAsync(string content) =>
        (await _fixture.ConclusionsAsync("alice")).Single(c => c.Content == content);

    private static string[] Cited(ConclusionRecord conclusion) =>
        [.. conclusion.InternalMetadata["source_message_ids"]!.AsArray().Select(n => n!.GetValue<string>())];

    [Fact]
    public async Task CorroboratedFactCitesAllItsSourceMessages()
    {
        await _fixture.SeedAsync();
        var first = await _fixture.SayAsync("alice", "I like tea.", DeriveIntent.Skip);
        var existing = await ExistingAsync("Alice likes tea.", FlakyEmbeddingGenerator.Axis(0), first.PublicId);
        var second = await _fixture.SayAsync("alice", "Tea is my favourite drink.");
        var third = await _fixture.SayAsync("alice", "I had tea again today.");
        _fixture.Facts(("Alice likes tea.", [second.PublicId, third.PublicId]));

        await _fixture.HandleAsync(await _fixture.AcquireAsync());

        var corroborated = (await _fixture.ConclusionsAsync("alice")).ShouldHaveSingleItem();
        corroborated.PublicId.ShouldBe(existing.PublicId);
        Cited(corroborated).ShouldBe([first.PublicId, second.PublicId, third.PublicId]);
        corroborated.TimesDerived.ShouldBe(existing.TimesDerived + 1);
    }

    [Fact]
    public async Task UnionKeepsExistingCitationsFirst()
    {
        // Guard (M5 Task 9): mutation — putting a fact's sources before earlier facts' sources in the deduplicator reorders the batch part.
        await _fixture.SeedAsync();
        var oldest = await _fixture.SayAsync("alice", "I like tea.", DeriveIntent.Skip);
        var older = await _fixture.SayAsync("alice", "Tea is great.", DeriveIntent.Skip);
        var existing = await ExistingAsync("Alice likes tea.", FlakyEmbeddingGenerator.Axis(0), older.PublicId, oldest.PublicId);
        var second = await _fixture.SayAsync("alice", "Tea is my favourite drink.");
        var third = await _fixture.SayAsync("alice", "I had tea again today.");
        // Batch order is the order of the facts, not message order: the later message is stated first.
        _fixture.Facts(("Alice likes tea.", [third.PublicId]), ("Alice likes tea.", [second.PublicId]));

        await _fixture.HandleAsync(await _fixture.AcquireAsync());

        var corroborated = (await _fixture.ConclusionsAsync("alice")).ShouldHaveSingleItem();
        Cited(corroborated).ShouldBe([older.PublicId, oldest.PublicId, third.PublicId, second.PublicId]);
        // Two facts of one batch are one re-derivation.
        corroborated.TimesDerived.ShouldBe(existing.TimesDerived + 1);
    }

    [Fact]
    public async Task DuplicateCitationsAreNotRepeated()
    {
        await _fixture.SeedAsync();
        var first = await _fixture.SayAsync("alice", "I like tea.", DeriveIntent.Skip);
        var second = await _fixture.SayAsync("alice", "Tea is my favourite drink.");
        var third = await _fixture.SayAsync("alice", "I had tea again today.");
        // The existing conclusion already cites a message of this batch, and two facts of the batch share a source.
        await ExistingAsync("Alice likes tea.", FlakyEmbeddingGenerator.Axis(0), first.PublicId, second.PublicId);
        _fixture.Facts(
            ("Alice likes tea.", [second.PublicId, third.PublicId]),
            ("Alice likes tea.", [third.PublicId]));

        await _fixture.HandleAsync(await _fixture.AcquireAsync());

        var corroborated = (await _fixture.ConclusionsAsync("alice")).ShouldHaveSingleItem();
        Cited(corroborated).ShouldBe([first.PublicId, second.PublicId, third.PublicId]);
    }

    [Fact]
    public async Task ExactAndSemanticCorroborationBothCarrySources()
    {
        _fixture.Embeddings.Vectors["Alice enjoys green tea."] = FlakyEmbeddingGenerator.Axis(2);
        _fixture.Embeddings.Vectors["Alice likes green tea."] = FlakyEmbeddingGenerator.Axis(2, tilt: 0.1f);
        await _fixture.SeedAsync();
        var first = await _fixture.SayAsync("alice", "I live in Paris. I like green tea.", DeriveIntent.Skip);
        // Different vectors prove the exact match decides on content alone.
        await ExistingAsync("Alice lives in Paris.", FlakyEmbeddingGenerator.Axis(0), first.PublicId);
        await ExistingAsync("Alice enjoys green tea.", FlakyEmbeddingGenerator.Axis(2), first.PublicId);
        var second = await _fixture.SayAsync("alice", "Paris is home.");
        var third = await _fixture.SayAsync("alice", "Green tea, please.");
        _fixture.Facts(("Alice lives in Paris.", [second.PublicId]), ("Alice likes green tea.", [third.PublicId]));

        await _fixture.HandleAsync(await _fixture.AcquireAsync());

        var conclusions = await _fixture.ConclusionsAsync("alice");
        conclusions.Count.ShouldBe(2);
        Cited(await AliceConclusionAsync("Alice lives in Paris.")).ShouldBe([first.PublicId, second.PublicId]);
        Cited(await AliceConclusionAsync("Alice enjoys green tea.")).ShouldBe([first.PublicId, third.PublicId]);
        conclusions.ShouldAllBe(c => c.TimesDerived == 2);
    }
}
