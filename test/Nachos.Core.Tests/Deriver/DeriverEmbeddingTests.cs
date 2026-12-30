using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Deriver;
using Nachos.Core.Llm;
using Nachos.Testing;
using Shouldly;
using static Nachos.Core.Tests.Deriver.DeriverFixture;

namespace Nachos.Core.Tests.Deriver;

/// <summary>What the Deriver stores when the embedding provider refuses a fact or fails (spec §11.2).</summary>
public sealed class DeriverEmbeddingTests : IDisposable
{
    private const string Refused = "Alice said something the model refuses.";
    private const string Tea = "Alice likes tea.";
    private const string Paris = "Alice lives in Paris.";

    private static readonly string[] Observers = ["alice", "bob"];

    private static CancellationToken Ct => CancellationToken.None;

    private readonly PickyEmbeddings _embeddings = new();
    private readonly ScriptedChatClient _chat = new();
    private readonly DeriverFixture _fixture;

    public DeriverEmbeddingTests()
    {
        _fixture = new DeriverFixture(builder => builder
            .UseChatClient((_, _) => _chat)
            .UseEmbeddingGenerator(_ => _embeddings, _ => EmbeddingChunking.Cl100kBase()));
    }

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ARefusedFact_IsStoredWithoutAVector_AndCostsNoOtherFactOrObserverAnything(HttpStatusCode status)
    {
        _embeddings.Fail = texts => texts.Contains(Refused) ? Http(status) : null;
        var lease = await SayAndAnswerAsync(Tea, Refused, Paris);

        await _fixture.HandleAsync(lease);

        _embeddings.Calls.ShouldBe([[Tea, Refused, Paris], [EmbeddingRequests.ProbeText], [Tea], [Refused, Paris], [Refused], [Paris]]);
        foreach (var observer in Observers)
        {
            (await _fixture.ConclusionsAsync(observer)).Select(c => c.Content).ShouldBe([Tea, Refused, Paris], ignoreOrder: true, observer);
        }

        (await PendingAsync()).ShouldBe([Refused, Refused]);
        (await SearchableAsync("bob")).ShouldBe([Tea, Paris], ignoreOrder: true);
        (await _fixture.QueueAsync()).Completed.ShouldBe(1);
    }

    /// <summary>A stored model name means "this vector came from that model"; the reconciler records it with the vector.</summary>
    [Fact]
    public async Task OnlyAFactWithAVector_NamesTheEmbeddingModel()
    {
        _embeddings.Fail = texts => texts.Contains(Refused) ? Http(HttpStatusCode.BadRequest) : null;
        await _fixture.HandleAsync(await SayAndAnswerAsync(Tea, Refused));

        var metadata = (await _fixture.ConclusionsAsync("bob")).ToDictionary(c => c.Content, c => c.InternalMetadata);
        metadata[Tea].ContainsKey(VectorSpace.ModelMetadataKey).ShouldBeTrue();
        metadata[Refused].ContainsKey(VectorSpace.ModelMetadataKey).ShouldBeFalse();
    }

    /// <summary>The provider may refuse only the whole request, for its total size.</summary>
    [Fact]
    public async Task ARefusedRequestWhoseFactsAreAcceptedAlone_LeavesNothingWithoutAVector()
    {
        _embeddings.Fail = texts => texts.Length > 1 ? Http(HttpStatusCode.RequestEntityTooLarge) : null;

        await _fixture.HandleAsync(await SayAndAnswerAsync(Tea, Paris));

        (await PendingAsync()).ShouldBeEmpty();
        (await SearchableAsync("alice")).ShouldBe([Tea, Paris], ignoreOrder: true);
    }

    [Fact]
    public async Task ABatchOfOnlyRefusedFacts_IsStoredOnceTheModelEmbedsAProbe()
    {
        _embeddings.Fail = texts => texts.Contains(Refused) ? Http(HttpStatusCode.BadRequest) : null;

        await _fixture.HandleAsync(await SayAndAnswerAsync(Refused));

        // One fact cannot be split, so it is not sent again, but the probe must show that the fact is at fault.
        _embeddings.Calls.ShouldBe([[Refused], [EmbeddingRequests.ProbeText]]);
        (await PendingAsync()).ShouldBe([Refused, Refused]);
    }

    /// <summary>
    /// 64 facts in one request. Each refused request of more than one fact adds two, its halves, to the refused request and the
    /// probe: 1 + 1 + 2 x (such requests). One refused fact makes six (64, 32, 16, 8, 4, 2), so 14; all refused make all 63.
    /// </summary>
    [Theory]
    [InlineData(new[] { 0 }, 14)]
    [InlineData(new[] { 37 }, 14)]
    [InlineData(new[] { 63 }, 14)]
    [InlineData(new[] { 10, 11 }, 14)]
    [InlineData(new[] { 0, 21, 42, 63 }, 40)]
    public async Task ARefusedRequest_IsHalvedUntilTheRefusedFactsStandAlone(int[] refused, int requests)
    {
        var facts = Books(64);
        var bad = refused.Select(i => facts[i]).ToHashSet();
        _embeddings.Fail = texts => texts.Any(bad.Contains) ? Http(HttpStatusCode.BadRequest) : null;

        await _fixture.HandleAsync(await SayAndAnswerAsync(facts));

        _embeddings.Calls.Count.ShouldBe(requests);
        _embeddings.Calls[1].ShouldBe([EmbeddingRequests.ProbeText]);
        (await PendingAsync()).Order().ShouldBe(bad.Concat(bad).Order());
        using var generator = new DeterministicEmbeddingGenerator();
        foreach (var fact in facts)
        {
            // Every fact has the vector of its own text, whichever request embedded it.
            var own = await _fixture.Store.Conclusions.QueryAsync(
                WorkspaceId, await generator.GenerateVectorAsync(fact), 10, 0.0001, null, Ct);
            own.Select(match => (match.Conclusion.ObserverName, match.Conclusion.Content))
                .ShouldBe(bad.Contains(fact) ? [] : Observers.Select(observer => (observer, fact)), ignoreOrder: true);
        }
    }

    /// <summary>Case can carry meaning, so such facts are two texts to embed; only their vectors decide whether they are one fact.</summary>
    [Fact]
    public async Task FactsThatDifferOnlyInCase_AreEmbeddedAndStoredWithTheirOwnVectors()
    {
        string[] facts = ["Alice joined IT.", "Alice joined it."];

        await _fixture.HandleAsync(await SayAndAnswerAsync(facts));

        _embeddings.Calls.ShouldBe([facts]);
        using var generator = new DeterministicEmbeddingGenerator();
        foreach (var fact in facts)
        {
            var own = await _fixture.Store.Conclusions.QueryAsync(
                WorkspaceId, await generator.GenerateVectorAsync(fact), 10, 0.0001, null, Ct);
            own.Select(match => (match.Conclusion.ObserverName, match.Conclusion.Content))
                .ShouldBe(Observers.Select(observer => (observer, fact)), ignoreOrder: true);
        }
    }

    [Fact]
    public async Task ARequestOfOnlyRefusedFacts_CostsAtMostTwoRequestsAFact()
    {
        _embeddings.Fail = texts => texts is [EmbeddingRequests.ProbeText] ? null : Http(HttpStatusCode.BadRequest);

        await _fixture.HandleAsync(await SayAndAnswerAsync(Books(64)));

        _embeddings.Calls.Count.ShouldBe(128);
        (await PendingAsync()).Count.ShouldBe(2 * 64);
    }

    /// <summary>70 facts go out as 64 and 6. The other request is sent once and keeps its vectors.</summary>
    [Theory]
    [InlineData(5, 2 + 1 + 12)]
    [InlineData(66, 2 + 1 + 6)]
    public async Task OnlyTheRefusedRequest_IsSplit(int refused, int requests)
    {
        var facts = Books(70);
        _embeddings.Fail = texts => texts.Contains(facts[refused]) ? Http(HttpStatusCode.BadRequest) : null;

        await _fixture.HandleAsync(await SayAndAnswerAsync(facts));

        _embeddings.Calls.Count.ShouldBe(requests);
        _embeddings.Calls.Count(texts => texts.SequenceEqual(refused < 64 ? facts[64..] : facts[..64])).ShouldBe(1);
        (await PendingAsync()).ShouldBe([facts[refused], facts[refused]]);
        (await SearchableAsync("bob")).ShouldBe(facts.Where(fact => fact != facts[refused]), ignoreOrder: true);
    }

    [Fact]
    public async Task RefusedFactsInTwoRequestsOfABatch_SendTheProbeOnce()
    {
        var facts = Books(70);
        string[] bad = [facts[5], facts[66]];
        _embeddings.Fail = texts => texts.Any(bad.Contains) ? Http(HttpStatusCode.BadRequest) : null;

        await _fixture.HandleAsync(await SayAndAnswerAsync(facts));

        _embeddings.Calls.Count(texts => texts is [EmbeddingRequests.ProbeText]).ShouldBe(1);
        _embeddings.Calls.Count.ShouldBe(2 + 1 + 12 + 6);
        (await PendingAsync()).Order().ShouldBe(bad.Concat(bad).Order());
    }

    /// <summary>A model that refuses everything has a configuration problem, or fails; the facts are not at fault.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task AModelThatDoesNotEmbedTheProbeEither_FailsTheAttempt_AndStoresNothing(HttpStatusCode probeStatus, bool transient)
    {
        _embeddings.Fail = texts => Http(texts.Contains(EmbeddingRequests.ProbeText) ? probeStatus : HttpStatusCode.BadRequest);
        var lease = await SayAndAnswerAsync(Tea, Paris);

        var failure = await Should.ThrowAsync<HttpRequestException>(() => _fixture.HandleAsync(lease));

        _embeddings.Calls.ShouldBe([[Tea, Paris], [EmbeddingRequests.ProbeText]], "nothing is split");
        ProviderFailure.IsTransient(failure, Ct).ShouldBe(transient);
        await ShouldHaveStoredNothingAsync();
    }

    public static TheoryData<string> OtherFailures =>
        ["401", "403", "404", "408", "409", "429", "500", "503", "connection", "timeout", "count", "size", "NaN", "infinity", "400 and 503"];

    /// <summary>Nothing is split: the failure would meet any input, or is not known to be of one.</summary>
    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task AnyOtherFailure_FailsTheAttempt_AndStoresNothing(string failure)
    {
        Misbehave(failure, _ => true);
        var lease = await SayAndAnswerAsync(Tea, Paris);

        await Should.ThrowAsync<Exception>(() => _fixture.HandleAsync(lease));

        _embeddings.Calls.Count.ShouldBe(1);
        await ShouldHaveStoredNothingAsync();
    }

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task AnyOtherFailureOfTheProbe_FailsTheAttempt_BeforeAnythingIsSplit(string failure)
    {
        Misbehave(failure, texts => texts is [EmbeddingRequests.ProbeText]);
        var lease = await SayAndAnswerAsync(Tea, Refused);

        var thrown = await Should.ThrowAsync<Exception>(() => _fixture.HandleAsync(lease));

        FailureReasons.Of(thrown).ShouldBe(failure switch
        {
            "count" or "size" => FailureReasons.WrongVectors,
            "NaN" or "infinity" => FailureReasons.VectorNotFinite,
            _ => "none",
        });
        _embeddings.Calls.Count.ShouldBe(2);
        await ShouldHaveStoredNothingAsync();
    }

    [Fact]
    public async Task ACancelledSplit_StoresNothing()
    {
        using var stopping = new CancellationTokenSource();
        _embeddings.Fail = texts =>
        {
            if (texts is [Refused])
            {
                stopping.Cancel();
                return new OperationCanceledException(stopping.Token);
            }

            return texts.Contains(Refused) ? Http(HttpStatusCode.BadRequest) : null;
        };
        var lease = await SayAndAnswerAsync(Tea, Refused, Paris);

        await Should.ThrowAsync<OperationCanceledException>(() => _fixture.HandleAsync(lease, stopping.Token));

        _embeddings.Calls[^1].ShouldBe([Refused]);
        await ShouldHaveStoredNothingAsync();
    }

    /// <summary>The same failures after a refusal, once one fact is embedded and another refused.</summary>
    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task AnyOtherFailureOfOneFactAlone_FailsTheAttempt_AndStoresNothing(string failure)
    {
        Misbehave(failure, texts => texts is [Paris]);
        var lease = await SayAndAnswerAsync(Tea, Refused, Paris);

        await Should.ThrowAsync<Exception>(() => _fixture.HandleAsync(lease));

        _embeddings.Calls[^1].ShouldBe([Paris]);
        _embeddings.Calls.Count.ShouldBe(6);
        await ShouldHaveStoredNothingAsync();
    }

    [Fact]
    public async Task ARefusedFact_IsCountedOncePerBatch_WhateverTheRetriesAndRepeats()
    {
        _embeddings.Fail = texts => texts.Contains(Refused) ? Http(HttpStatusCode.BadRequest) : null;
        await _fixture.SeedAsync();
        var message = await _fixture.SayAsync("alice", "A message.");
        var stale = await _fixture.AcquireAsync("first");
        _fixture.Clock.Advance(TimeSpan.FromMinutes(6));
        var current = await _fixture.AcquireAsync("second");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Answer(message.PublicId, Refused, Refused, Tea);
        }

        await Should.ThrowAsync<LeaseLostException>(() => _fixture.HandleAsync(stale));
        await ShouldHaveStoredNothingAsync();
        await _fixture.HandleAsync(current);
        await ShouldHoldAsync(times: 1);

        // The next batch states it again, still without a vector.
        var again = await _fixture.SayAsync("alice", "Another message.");
        Answer(again.PublicId, Refused, Tea);
        await _fixture.HandleAsync(await _fixture.AcquireAsync());
        await ShouldHoldAsync(times: 2);
    }

    /// <summary>The text may be accepted later, when the stored copy still has no vector or was given up on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFactStoredWithoutAVector_IsRecognisedWhenItComesBackWithOne(bool givenUp)
    {
        _embeddings.Fail = texts => texts.Contains(Refused) ? Http(HttpStatusCode.BadRequest) : null;
        await _fixture.HandleAsync(await SayAndAnswerAsync(Refused, Tea));
        if (givenUp)
        {
            foreach (var pending in await _fixture.Store.Embeddings.ListPendingAsync(10, Ct))
            {
                await _fixture.Store.Embeddings.MarkFailedAsync(pending, Ct);
            }
        }

        _embeddings.Fail = null;
        var again = await _fixture.SayAsync("alice", "Another message.");
        Answer(again.PublicId, Refused, Tea);
        await _fixture.HandleAsync(await _fixture.AcquireAsync());

        await ShouldHoldAsync(times: 2);
        (await PendingAsync()).Count.ShouldBe(givenUp ? 0 : 2, "a fact that was given up on is not queued again");
    }

    private async Task ShouldHoldAsync(int times)
    {
        foreach (var observer in Observers)
        {
            (await _fixture.ConclusionsAsync(observer)).Select(c => (c.Content, c.TimesDerived))
                .ShouldBe([(Refused, times), (Tea, times)], ignoreOrder: true, observer);
        }
    }

    private async Task ShouldHaveStoredNothingAsync()
    {
        foreach (var observer in Observers)
        {
            (await _fixture.ConclusionsAsync(observer)).ShouldBeEmpty(observer);
        }

        (await _fixture.QueueAsync()).Completed.ShouldBe(0);
    }

    /// <summary>
    /// Refuses every request that holds <see cref="Refused"/>, except that requests matching <paramref name="when"/> meet
    /// <paramref name="failure"/>.
    /// </summary>
    private void Misbehave(string failure, Func<string[], bool> when)
    {
        _embeddings.Fail = texts => when(texts)
            ? failure switch
            {
                "connection" => new HttpRequestException("refused"),
                "timeout" => new TimeoutException(),
                "400 and 503" => new AggregateException(Http(HttpStatusCode.BadRequest), Http(HttpStatusCode.ServiceUnavailable)),
                "count" or "size" or "NaN" or "infinity" => null,
                _ => Http(Enum.Parse<HttpStatusCode>(failure)),
            }
            : texts.Contains(Refused) ? Http(HttpStatusCode.BadRequest) : null;
        _embeddings.Reshape = (texts, vectors) => !when(texts)
            ? vectors
            : failure switch
            {
                "count" => [.. vectors, .. vectors],
                "size" => [.. vectors.Select(_ => new Embedding<float>(new float[3]))],
                "NaN" => [.. vectors.Select(_ => new Embedding<float>(FlakyEmbeddingGenerator.Axis(0, tilt: float.NaN)))],
                "infinity" => [.. vectors.Select(_ => new Embedding<float>(FlakyEmbeddingGenerator.Axis(0, tilt: float.PositiveInfinity)))],
                _ => vectors,
            };
    }

    private static string[] Books(int count) => [.. Enumerable.Range(0, count).Select(i => $"Alice owns book {i}.")];

    private static HttpRequestException Http(HttpStatusCode status) => new("the provider's text", null, status);

    private async Task<WorkLease> SayAndAnswerAsync(params string[] facts)
    {
        await _fixture.SeedAsync();
        var message = await _fixture.SayAsync("alice", "A message.");
        Answer(message.PublicId, facts);
        return await _fixture.AcquireAsync();
    }

    private void Answer(string source, params string[] facts) =>
        _chat.EnqueueJson(new ExtractionResult(
            [.. facts.Select(fact => new ExtractedFact(fact, [source]))]));

    private async Task<IReadOnlyList<string>> PendingAsync() =>
        [.. (await _fixture.Store.Embeddings.ListPendingAsync(1000, Ct)).Select(pending => pending.Content)];

    /// <summary>The contents of <paramref name="observer"/>'s conclusions that a vector read finds, whatever their distance.</summary>
    private async Task<IReadOnlyList<string>> SearchableAsync(string observer) =>
        [.. (await _fixture.Store.Conclusions.QueryAsync(WorkspaceId, FlakyEmbeddingGenerator.Axis(0), 1000, null, null, Ct))
            .Where(match => match.Conclusion.ObserverName == observer)
            .Select(match => match.Conclusion.Content)];

    /// <summary>Deterministic embeddings that fail or misshape chosen requests, and record every request.</summary>
    private sealed class PickyEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly DeterministicEmbeddingGenerator _inner = new();

        public List<string[]> Calls { get; } = [];

        public Func<string[], Exception?>? Fail { get; set; }

        public Func<string[], IReadOnlyList<Embedding<float>>, IReadOnlyList<Embedding<float>>>? Reshape { get; set; }

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var texts = values.ToArray();
            Calls.Add(texts);
            if (Fail?.Invoke(texts) is { } failure)
            {
                throw failure;
            }

            var vectors = await _inner.GenerateAsync(texts, options, cancellationToken);
            return Reshape is null ? vectors : new GeneratedEmbeddings<Embedding<float>>(Reshape(texts, vectors));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

        public void Dispose() => _inner.Dispose();
    }
}
