using Microsoft.Extensions.AI;
using Nachos.Abstractions;
using Nachos.Core.Deriver;
using Nachos.Core.Llm;
using Shouldly;
using static Nachos.Core.Tests.Deriver.DeriverFixture;

namespace Nachos.Core.Tests.Deriver;

/// <summary>What the Deriver does with an answer, by how the provider says the model ended it (spec §11.2).</summary>
public sealed class DeriverAnswerTests : IDisposable
{
    private static CancellationToken Ct => CancellationToken.None;

    private readonly DeriverFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData("content_filter", true)]
    [InlineData("content_filter", false)]
    [InlineData("length", true)]
    [InlineData("length", false)]
    public async Task IncompleteAnswer_FailsTheAttemptWithoutItsText_WhetherOrNotItParses(string finishReason, bool parses)
    {
        await _fixture.SeedAsync();
        var message = await _fixture.SayAsync("alice", "I live in Paris.");
        var facts = Facts("Alice lives in canary-town.", message.PublicId);
        Answer(parses ? facts : facts[..^5], finishReason);
        var lease = await _fixture.AcquireAsync();

        var failure = await Should.ThrowAsync<ModelAnswerException>(() => _fixture.HandleAsync(lease));

        failure.Message.ShouldContain($"finish reason: {finishReason}");
        failure.ToString().ShouldNotContain("canary");
        ProviderFailure.IsTransient(failure, Ct).ShouldBeFalse("it must use up an attempt, or the unit would retry for ever");
        _fixture.Embeddings.Calls.ShouldBe(0);
        (await _fixture.ConclusionsAsync("alice")).ShouldBeEmpty();
        (await _fixture.QueueAsync()).Completed.ShouldBe(0);
    }

    /// <summary>carol joins late, so she has a call of her own; the complete answer of the other call is not kept either.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task OneIncompleteAnswerOfABatch_StoresNothingOfTheOther(int incomplete)
    {
        await _fixture.SeedAsync();
        await _fixture.SayAsync("bob", "Do you still live in Lisbon?");
        await _fixture.JoinAsync("carol");
        var message = await _fixture.SayAsync("alice", "Yes.");
        for (var call = 0; call < 2; call++)
        {
            Answer(Facts("Alice said yes.", message.PublicId), call == incomplete ? "length" : "stop");
        }

        var lease = await _fixture.AcquireAsync();
        await Should.ThrowAsync<ModelAnswerException>(() => _fixture.HandleAsync(lease));

        _fixture.Chat.Requests.Count.ShouldBe(incomplete + 1);
        foreach (var observer in new[] { "alice", "bob", "carol" })
        {
            (await _fixture.ConclusionsAsync(observer)).ShouldBeEmpty(observer);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData(null)]
    public async Task CompleteAnswer_OrOneWithoutAReason_IsStored(string? finishReason)
    {
        await _fixture.SeedAsync();
        var message = await _fixture.SayAsync("alice", "I live in Paris.");
        Answer(Facts("Alice lives in Paris.", message.PublicId), finishReason);

        await _fixture.HandleAsync(await _fixture.AcquireAsync());

        (await _fixture.ConclusionsAsync("bob")).ShouldHaveSingleItem().Content.ShouldBe("Alice lives in Paris.");
    }

    [Fact]
    public async Task AnswerThatIsAlwaysCut_DeadLettersTheBatchAfterTheAllowedAttempts()
    {
        const int MaxAttempts = 5;
        await _fixture.SeedAsync();
        var message = await _fixture.SayAsync("alice", "I live in Paris.");
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            Answer(Facts("Alice lives in Paris.", message.PublicId), "length");
            var lease = await _fixture.AcquireAsync();
            lease.Items.Single().Attempts.ShouldBe(attempt);
            await Should.ThrowAsync<ModelAnswerException>(() => _fixture.HandleAsync(lease));
            await _fixture.Store.WorkQueue.FailAsync(lease, "cut", TimeSpan.Zero, MaxAttempts, Ct);
        }

        (await _fixture.QueueAsync()).DeadLettered.ShouldBe(1);
        (await _fixture.ConclusionsAsync("alice")).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUnitWithTwoSenders_FailsWithItsReason()
    {
        await _fixture.SeedAsync();
        var other = await _fixture.SayAsync("bob", "Hello.");
        await _fixture.SayAsync("alice", "Hi.");
        var lease = await _fixture.AcquireAsync();
        while (lease.Items.Any(item => item.MessageId == other.PublicId))
        {
            lease = await _fixture.AcquireAsync();
        }

        var mixed = lease with { Items = [.. lease.Items, lease.Items[0] with { MessageId = other.PublicId }] };

        var failure = await Should.ThrowAsync<InvalidOperationException>(() => _fixture.HandleAsync(mixed));

        FailureReasons.Of(failure).ShouldBe(FailureReasons.MalformedWorkItem);
    }

    private static string Facts(string content, string source) =>
        System.Text.Json.JsonSerializer.Serialize(
            new ExtractionResult([new ExtractedFact(content, [source])]), AIJsonUtilities.DefaultOptions);

    private void Answer(string text, string? finishReason) =>
        _fixture.Chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        {
            FinishReason = finishReason is null ? null : new ChatFinishReason(finishReason),
        });
}
