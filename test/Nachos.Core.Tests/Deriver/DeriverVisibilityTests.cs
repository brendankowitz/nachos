using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Deriver;
using Nachos.Core.Llm;
using Nachos.Core.Tests.Dialectic;
using Nachos.Core.Tests.Worker;
using Nachos.Core.Tokens;
using Nachos.Core.Worker;
using Nachos.Testing;
using NSubstitute;
using Shouldly;
using static Nachos.Core.Tests.Deriver.DeriverFixture;

namespace Nachos.Core.Tests.Deriver;

/// <summary>
/// An observer never receives a fact extracted from a model input that held a message it could not read, and the batch still
/// counts each fact once per collection. Alice is always the sender whose messages are derived.
/// </summary>
public sealed class DeriverVisibilityTests
{
    private const string Detail = "Do you still live in Lisbon?";
    private const string Assent = "Yes, that's right.";
    private const string DetailFact = "Alice lives in Lisbon.";
    private const string PlainFact = "Alice confirmed something.";
    private const string Tea = "Alice likes tea.";

    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>Cites the last target only: <see cref="PlainFact"/>, and <see cref="DetailFact"/> if a message mentions Lisbon.</summary>
    private static TranscriptChatClient LisbonModel() => new(transcript =>
        transcript.Contents.Any(content => content.Contains("Lisbon", StringComparison.Ordinal))
            ? [Fact(PlainFact, transcript.TargetIds[^1]), Fact(DetailFact, transcript.TargetIds[^1])]
            : [Fact(PlainFact, transcript.TargetIds[^1])]);

    private static ExtractedFact Fact(string content, params string[] sources) => new(content, sources);

    private static async Task DeriveAsync(DeriverFixture fixture) => await fixture.HandleAsync(await fixture.AcquireAsync());

    private static async Task<IReadOnlyList<string>> FactsAsync(DeriverFixture fixture, string observer) =>
        [.. (await fixture.ConclusionsAsync(observer)).Select(conclusion => conclusion.Content)];

    // ---------------------------------------------------------------- what each observer's extraction holds

    [Fact]
    public async Task LateJoiner_GetsNoDetailFromContextSaidBeforeItJoined()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await fixture.SayAsync("bob", Detail);
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        (await FactsAsync(fixture, "alice")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        (await FactsAsync(fixture, "bob")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        (await FactsAsync(fixture, "carol")).ShouldBe([PlainFact]);
        model.Transcripts.Select(t => t.Contents).ShouldBe([[Detail, Assent], [Assent]]);
    }

    /// <summary>The model may word a fact with an earlier target and cite only the later one, so the citation filter cannot help.</summary>
    [Fact]
    public async Task LateJoiner_GetsNothingFromATargetBeforeItJoined_NorItsInstructions()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await fixture.SayAsync("alice", "I live in Lisbon.", new DeriveIntent(true, null, "Focus on the home town."));
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("alice", "I like it there.", new DeriveIntent(true, null, "Focus on feelings."));

        await DeriveAsync(fixture);

        (await FactsAsync(fixture, "bob")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        (await FactsAsync(fixture, "carol")).ShouldBe([PlainFact]);
        model.Transcripts.Select(t => t.Contents).ShouldBe([["I live in Lisbon.", "I like it there."], ["I like it there."]]);
        model.Transcripts.Select(t => t.Instructions)
            .ShouldBe([["Focus on feelings.", "Focus on the home town."], ["Focus on feelings."]]);
    }

    [Fact]
    public async Task RejoinedMember_GetsNothingFromItsGap()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("bob", "Hello Alice.");
        await fixture.LeaveAsync("carol");
        await fixture.SayAsync("bob", Detail);
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        (await FactsAsync(fixture, "bob")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        (await FactsAsync(fixture, "carol")).ShouldBe([PlainFact]);
        model.Transcripts.Select(t => t.Contents).ShouldBe([["Hello Alice.", Detail, Assent], ["Hello Alice.", Assent]]);
    }

    /// <summary>The sender observes itself under the same rule: it joined with its own message, after bob's.</summary>
    [Fact]
    public async Task SenderThatJoinedByItsOwnMessage_GetsNothingSaidBefore()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.Store.Workspaces.GetOrCreateAsync(WorkspaceId, null, null, Ct);
        await fixture.Store.Sessions.GetOrCreateAsync(WorkspaceId, SessionId, null, null, null, Ct);
        await fixture.JoinAsync("bob");
        await fixture.SayAsync("bob", Detail);
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        (await FactsAsync(fixture, "alice")).ShouldBe([PlainFact]);
        (await FactsAsync(fixture, "bob")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        model.Transcripts.Select(t => t.Contents).ShouldBe([[Assent], [Detail, Assent]]);
    }

    [Fact]
    public async Task ObserversThatSawEverything_ShareOneRequest()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await fixture.JoinAsync("carol", "dave");
        await fixture.SayAsync("bob", Detail);
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        model.Transcripts.ShouldHaveSingleItem();
        foreach (var observer in new[] { "alice", "bob", "carol", "dave" })
        {
            (await FactsAsync(fixture, observer)).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        }
    }

    /// <summary>
    /// The read hides everything from bob (a stale membership). His snapshot still gives him the target and its facts, but
    /// not the context.
    /// </summary>
    [Fact]
    public async Task SnapshotObserverTheReadHidesFrom_KeepsItsTargetWithoutContext()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(decorateStore: inner => HidingFrom(inner, "bob"), chat: model);
        await fixture.SeedAsync();
        await fixture.SayAsync("bob", Detail);
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        (await FactsAsync(fixture, "alice")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        (await FactsAsync(fixture, "bob")).ShouldBe([PlainFact]);
        model.Transcripts.Select(t => t.Contents).ShouldBe([[Detail, Assent], [Assent]]);
        model.Transcripts[1].TargetIds.ShouldHaveSingleItem();
    }

    private static IMemoryStore HidingFrom(IMemoryStore inner, string peer)
    {
        var search = Substitute.For<IMessageSearch>();
        search.ListAsync(default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<MessageSearchRequest>().Scope == new MessageSearchScope.PeerPerspective(peer)
                ? Task.FromResult<IReadOnlyList<MessageRecord>>([])
                : inner.Search.ListAsync(
                    call.Arg<MessageSearchRequest>(), call.Arg<MessageWindow>(), call.Arg<int>(), call.Arg<CancellationToken>()));
        var store = Substitute.For<IMemoryStore>();
        store.Workspaces.Returns(inner.Workspaces);
        store.Sessions.Returns(inner.Sessions);
        store.Messages.Returns(inner.Messages);
        store.Conclusions.Returns(inner.Conclusions);
        store.Search.Returns(search);
        return store;
    }

    /// <summary>
    /// Visibility is read 100 messages at a time. The detail and dave's join fall in the second hundred, so a read that
    /// stopped at the first would take the detail from everyone.
    /// </summary>
    [Fact]
    public async Task MoreThanOneHundredCandidates_AreAllChecked()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        for (var i = 0; i < 60; i++)
        {
            await fixture.SayAsync("alice", $"early {i}");
        }

        await fixture.JoinAsync("carol");
        for (var i = 0; i < 60; i++)
        {
            await fixture.SayAsync("alice", $"late {i}");
        }

        await fixture.SayAsync("bob", Detail);
        await fixture.JoinAsync("dave");
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        model.Transcripts.Select(t => (t.Messages.Count, t.TargetIds.Count, t.Contents[0], t.Holds(Detail)))
            .ShouldBe([(122, 121, "early 0", true), (62, 61, "late 0", true), (1, 1, Assent, false)]);
        foreach (var observer in new[] { "alice", "bob", "carol" })
        {
            (await FactsAsync(fixture, observer)).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
        }

        (await FactsAsync(fixture, "dave")).ShouldBe([PlainFact]);
    }

    [Fact]
    public async Task EveryRequest_KeepsToMaxInputTokens()
    {
        const int Budget = 2500;
        using var model = LisbonModel();
        using var recorder = new RequestRecorder(model);
        using var fixture = new DeriverFixture(configureOptions: o => o.Deriver.MaxInputTokens = Budget, chat: recorder);
        await fixture.SeedAsync();
        var large = string.Join(' ', Enumerable.Repeat("old", 3000));
        await fixture.SayAsync("bob", large);
        await fixture.SayAsync("bob", "before carol");
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("bob", large);
        await fixture.SayAsync("bob", "after carol");
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        model.Transcripts.Select(t => t.Contents).ShouldBe([["after carol", Assent], ["after carol", Assent]]);
        var counter = fixture.Services.GetRequiredService<ITokenCounter>();
        recorder.Requests.ShouldAllBe(texts => texts.Sum(counter.Count) <= Budget);
    }

    /// <summary>The lower bound is within one context message of the budget, so the instructions are not counted twice either.</summary>
    [Fact]
    public async Task MessageInstructions_CountAgainstMaxInputTokens()
    {
        const int Budget = 4000;
        using var model = LisbonModel();
        using var recorder = new RequestRecorder(model);
        using var fixture = new DeriverFixture(configureOptions: o => o.Deriver.MaxInputTokens = Budget, chat: recorder);
        await fixture.SeedAsync();
        for (var i = 0; i < 10; i++)
        {
            await fixture.SayAsync("bob", $"{i} " + string.Join(' ', Enumerable.Repeat("old", 300)));
        }

        foreach (var topic in new[] { "home", "work" })
        {
            await fixture.SayAsync("alice", Assent, new DeriveIntent(
                true, null, $"[{topic} {string.Join(' ', Enumerable.Repeat("only", 500))}]"));
        }

        await DeriveAsync(fixture);

        model.Transcripts.ShouldHaveSingleItem().Messages.Count.ShouldBeInRange(3, 11);
        var counter = fixture.Services.GetRequiredService<ITokenCounter>();
        recorder.Requests.ShouldHaveSingleItem().Sum(counter.Count).ShouldBeInRange(Budget - 400, Budget);
    }

    /// <summary>
    /// With one token per character, the oldest context message fits exactly when the budget holds the whole request, commas
    /// included, so a budget one token below its rendered size must leave that message out, and one just above must not.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 5)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(40, 40)]
    public async Task TheRequest_IsNeverCountedBelowItsRenderedSize(int instructions, int targets)
    {
        var rendered = await SendAsync(100_000);
        using var user = JsonDocument.Parse(rendered[1]);
        user.RootElement.GetProperty("messages").GetArrayLength().ShouldBe(targets + 3);
        user.RootElement.TryGetProperty("message_instructions", out var sent).ShouldBe(instructions > 0);
        (instructions > 0 ? sent.GetArrayLength() : 0).ShouldBe(instructions);
        var size = rendered.Sum(text => text.Length);

        var below = await SendAsync(size - 1);
        below[1].ShouldNotContain("context line 0");
        below[1].ShouldContain("context line 1");
        // The estimate may hold the quotes of one empty instruction more than is sent.
        (await SendAsync(size + (instructions > 0 ? 2 : 0)))[1].ShouldContain("context line 0");

        async Task<IReadOnlyList<string>> SendAsync(int budget)
        {
            using var model = LisbonModel();
            using var recorder = new RequestRecorder(model);
            using var fixture = new DeriverFixture(
                configureOptions: o => o.Deriver.MaxInputTokens = budget, chat: recorder, counter: new CharTokenCounter());
            await fixture.SeedAsync();
            for (var i = 0; i < 3; i++)
            {
                await fixture.SayAsync("bob", $"context line {i}");
            }

            for (var i = 0; i < targets; i++)
            {
                await fixture.SayAsync("alice", Assent, new DeriveIntent(true, null, i < instructions ? $"note \"{i}\"" : null));
            }

            await DeriveAsync(fixture);
            return recorder.Requests.ShouldHaveSingleItem();
        }
    }

    /// <summary>
    /// Views share most of the batch, so the counting must not grow with them. A target that is another target's context
    /// is counted once in each role, because the two entries differ.
    /// </summary>
    [Theory]
    [InlineData(3, 4, 1)]
    [InlineData(5, 3, 2)]
    public async Task SeveralViews_CountEachTextOnce(int joiners, int expectedCalls, int countsPerTarget)
    {
        var counter = new RecordingCounter();
        using var model = new TranscriptChatClient(transcript => [Fact(Tea, transcript.TargetIds[^1])]);
        using var fixture = new DeriverFixture(chat: model, counter: counter);
        await fixture.SeedAsync();
        await JoinOneByOneAsync(fixture, joiners);
        // Sent at the same time, so the two entries differ only in case.
        var sentAt = fixture.Clock.GetUtcNow();
        await fixture.Store.Messages.AppendAsync(
            WorkspaceId,
            SessionId,
            [new NewMessage("bob", "shared line", 5, null, sentAt), new NewMessage("bob", "SHARED LINE", 5, null, sentAt)],
            null,
            [DeriveIntent.Skip, DeriveIntent.Skip],
            Ct);
        for (var i = 0; i < 3; i++)
        {
            await fixture.SayAsync("alice", $"target {i}", new DeriveIntent(true, null, $"instruction {i}"));
        }

        var lease = await fixture.AcquireAsync();
        using var cancel = new CancellationTokenSource();
        counter.Expect(cancel.Token);
        await fixture.HandleAsync(lease, cancel.Token);

        model.Transcripts.Count.ShouldBe(expectedCalls);
        model.Transcripts.ShouldAllBe(t => t.Contents.Contains("shared line"));
        counter.Counted.ShouldBeUnique();
        CountsOf("shared line").ShouldBe(1);
        CountsOf("SHARED LINE").ShouldBe(1, "a text that differs only in case has its own count");
        CountsOf("target 0").ShouldBe(countsPerTarget);
        CountsOf("instruction 0").ShouldBe(1);

        int CountsOf(string text) => counter.Counted.Count(counted => counted.Contains(text, StringComparison.Ordinal));
    }

    /// <summary>Counts as the default counter does, and fails a count without the expected token.</summary>
    private sealed class RecordingCounter : ITokenCounter
    {
        private readonly TiktokenTokenCounter _inner = new();
        private CancellationToken? _expected;

        public List<string> Counted { get; } = [];

        public void Expect(CancellationToken token)
        {
            Counted.Clear();
            _expected = token;
        }

        public int Count(string text)
        {
            _expected.ShouldBeNull("counted without the caller's token");
            return _inner.Count(text);
        }

        public int Count(string text, CancellationToken cancellationToken)
        {
            cancellationToken.ShouldBe(_expected.ShouldNotBeNull());
            Counted.Add(text);
            return _inner.Count(text, cancellationToken);
        }
    }

    // ---------------------------------------------------------------- counting

    [Fact]
    public async Task SameFactFromTwoGroups_CountsOncePerCollection_AcrossARetry()
    {
        var failSecond = false;
        var calls = 0;
        using var model = new TranscriptChatClient(transcript =>
            ++calls == 2 && failSecond
                ? throw new HttpRequestException("model unavailable")
                : [Fact(Tea, transcript.TargetIds[^1])]);
        using var fixture = new DeriverFixture(chat: model);
        using var facts = new MeasurementRecorder(fixture.Services.GetRequiredService<WorkerMetrics>(), "nachos.deriver.facts");
        await fixture.SeedAsync();
        await fixture.SayAsync("bob", Detail);
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("alice", "I like tea.");
        await DeriveAsync(fixture);
        calls.ShouldBe(2);
        await ShouldAllHaveDerivedAsync(fixture, 1);
        fixture.Embeddings.Calls.ShouldBe(1);
        facts.Values.ShouldBe([1]);

        (calls, failSecond) = (0, true);
        await fixture.SayAsync("alice", "Tea is my favourite.");
        var failed = await fixture.AcquireAsync();
        await Should.ThrowAsync<HttpRequestException>(() => fixture.HandleAsync(failed));
        calls.ShouldBe(2);
        await ShouldAllHaveDerivedAsync(fixture, 1);
        facts.Values.ShouldBe([1]);
        await fixture.Store.WorkQueue.FailAsync(failed, "model unavailable", TimeSpan.Zero, 5, Ct);

        failSecond = false;
        await DeriveAsync(fixture);
        await ShouldAllHaveDerivedAsync(fixture, 2);
        facts.Values.ShouldBe([1, 1]);
    }

    private static async Task ShouldAllHaveDerivedAsync(DeriverFixture fixture, int times)
    {
        foreach (var observer in new[] { "alice", "bob", "carol" })
        {
            (await fixture.ConclusionsAsync(observer)).ShouldHaveSingleItem().TimesDerived.ShouldBe(times, observer);
        }
    }

    // ---------------------------------------------------------------- embedding requests

    private static string Numbered(int number) => $"Alice owns book {number}.";

    /// <summary>
    /// Two calls: bob's view states facts 0 to 79, carol's 70 to 149, so 150 distinct facts fill two requests and part of a third.
    /// </summary>
    private static TranscriptChatClient ManyFactsModel() => new(transcript =>
        [.. Enumerable.Range(transcript.Contents.Contains(Detail) ? 0 : 70, 80).Select(i => Fact(Numbered(i), transcript.TargetIds[^1]))]);

    private static async Task SayWithALateJoinerAsync(DeriverFixture fixture)
    {
        await fixture.SeedAsync();
        await fixture.SayAsync("bob", Detail);
        await fixture.JoinAsync("carol");
        await fixture.SayAsync("alice", Assent);
    }

    [Fact]
    public async Task FactsOfSeveralCalls_AreEmbeddedOnceEach_InRequestsOfAtMostSixtyFour()
    {
        using var model = ManyFactsModel();
        using var fixture = new DeriverFixture(chat: model);
        await SayWithALateJoinerAsync(fixture);

        await DeriveAsync(fixture);

        model.Transcripts.Count.ShouldBe(2);
        fixture.Embeddings.RequestSizes.ShouldBe([64, 64, 22]);
        fixture.Embeddings.Inputs.ShouldBe(Enumerable.Range(0, 150).Select(Numbered));
        using var generator = new DeterministicEmbeddingGenerator();
        for (var i = 0; i < 150; i++)
        {
            var own = await fixture.Store.Conclusions.QueryAsync(
                WorkspaceId, await generator.GenerateVectorAsync(Numbered(i)), 10, 0.0001, null, Ct);
            string[] observers = i < 70 ? ["alice", "bob"] : i < 80 ? ["alice", "bob", "carol"] : ["carol"];
            own.Select(match => (match.Conclusion.ObserverName, match.Conclusion.Content))
                .ShouldBe(observers.Select(observer => (observer, Numbered(i))), ignoreOrder: true);
        }
    }

    [Theory]
    [InlineData(64, new[] { 64 })]
    [InlineData(65, new[] { 64, 1 })]
    public async Task OneEmbeddingRequest_HoldsUpToSixtyFourFacts(int facts, int[] expectedSizes)
    {
        using var model = new TranscriptChatClient(transcript =>
            [.. Enumerable.Range(0, facts).Select(i => Fact(Numbered(i), transcript.TargetIds[^1]))]);
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        fixture.Embeddings.RequestSizes.ShouldBe(expectedSizes);
    }

    [Fact]
    public async Task FailedSecondEmbeddingRequest_StoresNothing_AndARetryStoresEverything()
    {
        using var model = ManyFactsModel();
        using var fixture = new DeriverFixture(chat: model);
        await SayWithALateJoinerAsync(fixture);
        fixture.Embeddings.FailOnCall = 2;
        var lease = await fixture.AcquireAsync();

        await Should.ThrowAsync<HttpRequestException>(() => fixture.HandleAsync(lease));

        fixture.Embeddings.Calls.ShouldBe(2);
        (await StoredAsync()).ShouldBe(0);
        (await fixture.QueueAsync()).ShouldBe(new QueueCounts(0, 1, 0, 0));

        await fixture.Store.WorkQueue.FailAsync(lease, "embedding failed", TimeSpan.Zero, 5, Ct);
        await DeriveAsync(fixture);
        (await StoredAsync()).ShouldBe(240);

        async Task<long> StoredAsync() =>
            (await fixture.Store.Conclusions.ListAsync(WorkspaceId, null, ConclusionOrder.CreatedAt, new(Size: 1), Ct)).Total;
    }

    /// <summary>Each answer is checked on its own: a short one must not shift the vectors of the facts after it.</summary>
    [Fact]
    public async Task SecondEmbeddingAnswerWithAVectorMissing_StoresNothing()
    {
        using var model = ManyFactsModel();
        using var fixture = new DeriverFixture(chat: model);
        await SayWithALateJoinerAsync(fixture);
        fixture.Embeddings.ShortAnswerOnCall = 2;
        var lease = await fixture.AcquireAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => fixture.HandleAsync(lease))).Message.ShouldContain("63 vectors for 64 facts");

        (await fixture.ConclusionsAsync("alice")).ShouldBeEmpty();
        (await fixture.ConclusionsAsync("carol")).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- the bound

    /// <summary>Observers join one by one, each after a line of bob's: with alice and bob, one more view than joiners.</summary>
    private static async Task JoinOneByOneAsync(DeriverFixture fixture, int joiners)
    {
        for (var i = 0; i < joiners; i++)
        {
            await fixture.SayAsync("bob", $"line {i}");
            await fixture.JoinAsync($"o{i}");
        }
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(5, 1)]
    public async Task OneTarget_GetsACallPerView_UpToFourViews(int views, int expectedCalls)
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await JoinOneByOneAsync(fixture, views - 1);
        await fixture.SayAsync("alice", Assent);

        await DeriveAsync(fixture);

        model.Transcripts.Count.ShouldBe(expectedCalls);
    }

    /// <summary>
    /// More than four views still get a call each, with all targets in every one, while there are at least as many targets.
    /// One view more, and each target gets its own call.
    /// </summary>
    [Theory]
    [InlineData(5, 6, 5, 6)]
    [InlineData(5, 5, 5, 5)]
    [InlineData(6, 5, 5, 1)]
    public async Task MoreThanFourViews_GetACallEach_UpToTheNumberOfTargets(int views, int targets, int expectedCalls, int targetsPerCall)
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await JoinOneByOneAsync(fixture, views - 1);
        for (var i = 0; i < targets; i++)
        {
            await fixture.SayAsync("alice", $"target {i}");
        }

        await DeriveAsync(fixture);

        model.Transcripts.Select(t => t.TargetIds.Count).ShouldBe(Enumerable.Repeat(targetsPerCall, expectedCalls));
    }

    /// <summary>
    /// Eight observers join one by one, each after a message of bob's, so with alice and bob there are up to nine distinct
    /// views. Every stored fact lists the transcript it came from, which is checked against who was a member when.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(6, 6)]
    [InlineData(9, 9)]
    public async Task ManyViews_StayWithinTheBound_AndLeakNothing(int targets, int expectedCalls)
    {
        using var model = new TranscriptChatClient(transcript =>
            [.. transcript.TargetIds.Select(id => Fact(string.Join(' ', transcript.Contents), id))]);
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        var members = new List<string> { "alice", "bob" };
        var seenBy = new Dictionary<string, string[]>();
        var said = new List<string>();
        async Task SayAsync(string peer)
        {
            var content = $"{peer}{said.Count}";
            await fixture.SayAsync(peer, content);
            said.Add(content);
            seenBy[content] = [.. members];
        }

        for (var i = 0; i < 9; i++)
        {
            await SayAsync("bob");
            if (i >= 9 - targets)
            {
                await SayAsync("alice");
            }

            if (i < 8)
            {
                await fixture.JoinAsync($"o{i}");
                members.Add($"o{i}");
            }
        }

        await DeriveAsync(fixture);

        model.Transcripts.Count.ShouldBe(expectedCalls);
        model.Transcripts.Count.ShouldBeLessThanOrEqualTo(Math.Max(ExtractionPlan.MaxExtractionGroups, targets));
        foreach (var observer in members)
        {
            var facts = await FactsAsync(fixture, observer);
            facts.ShouldNotBeEmpty(observer);
            facts.SelectMany(fact => fact.Split(' ')).ShouldAllBe(content => seenBy[content].Contains(observer), observer);
        }
    }

    /// <summary>
    /// Six views of two targets: one extraction per target. Each target is a <c>target</c> once, so an observer of both gets
    /// one count of a fact both state, on insert and on corroboration, with both messages as its sources.
    /// </summary>
    [Fact]
    public async Task Fallback_ServesEachTargetOnce_AndCountsOncePerCollection()
    {
        using var model = new TranscriptChatClient(transcript => [.. transcript.TargetIds.Select(id => Fact(Tea, id))]);
        using var fixture = new DeriverFixture(chat: model);
        using var facts = new MeasurementRecorder(fixture.Services.GetRequiredService<WorkerMetrics>(), "nachos.deriver.facts");
        await fixture.SeedAsync();
        await JoinOneByOneAsync(fixture, 5);

        var first = await fixture.SayAsync("alice", "I like tea.", new DeriveIntent(true, null, "first only"));
        await fixture.JoinAsync("late");
        var second = await fixture.SayAsync("alice", "Tea, always tea.", new DeriveIntent(true, null, "second only"));

        await DeriveAsync(fixture);

        // The second target's context is what "late", who joined just before it, could read as well: nothing.
        model.Transcripts.Select(t => t.TargetIds).ShouldBe([[first.PublicId], [second.PublicId]]);
        model.Transcripts.Select(t => t.Instructions).ShouldBe([["first only"], ["second only"]]);
        model.Transcripts[1].Contents.ShouldBe(["Tea, always tea."]);
        facts.Values.ShouldBe([1]);
        fixture.Embeddings.Calls.ShouldBe(1);
        string[] observers = ["alice", "bob", "o0", "o1", "o2", "o3", "o4", "late"];
        foreach (var observer in observers)
        {
            var conclusion = (await fixture.ConclusionsAsync(observer)).ShouldHaveSingleItem(observer);
            conclusion.TimesDerived.ShouldBe(1, observer);
            conclusion.InternalMetadata["source_message_ids"]!.AsArray().Select(node => node!.GetValue<string>())
                .ShouldBe(observer == "late" ? [second.PublicId] : [first.PublicId, second.PublicId]);
        }

        await fixture.SayAsync("alice", "Tea again.");
        await fixture.SayAsync("alice", "And again.");
        await DeriveAsync(fixture);

        model.Transcripts.Count.ShouldBe(4);
        foreach (var observer in observers)
        {
            (await fixture.ConclusionsAsync(observer)).ShouldHaveSingleItem(observer).TimesDerived.ShouldBe(2, observer);
        }
    }

    /// <summary>When every observer of a target saw an earlier target, the fallback shows it as context.</summary>
    [Fact]
    public async Task Fallback_KeepsTheContextEveryObserverOfTheTargetSaw()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await JoinOneByOneAsync(fixture, 5);

        await fixture.SayAsync("alice", "I live in Lisbon.");
        await fixture.SayAsync("bob", "Nice town.");
        await fixture.SayAsync("alice", "I like it there.");

        await DeriveAsync(fixture);

        model.Transcripts.Select(t => t.Contents)
            .ShouldBe([["I live in Lisbon."], ["I live in Lisbon.", "Nice town.", "I like it there."]]);
        model.Transcripts.ShouldAllBe(t => t.TargetIds.Count == 1);
        (await FactsAsync(fixture, "o4")).ShouldBe([PlainFact, DetailFact], ignoreOrder: true);
    }

    /// <summary>
    /// Seven peers each miss a different subset of three lines, so there are more views than the five targets. All then see
    /// the same twelve messages, eleven of them before the last target.
    /// </summary>
    [Fact]
    public async Task Fallback_ShowsOnlyTheTenNewestSharedMessages()
    {
        using var model = LisbonModel();
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        for (var line = 0; line < 3; line++)
        {
            for (var peer = 0; peer < 7; peer++)
            {
                await ((peer & (1 << line)) != 0 ? fixture.JoinAsync($"o{peer}") : fixture.LeaveAsync($"o{peer}"));
            }

            await fixture.SayAsync("bob", $"line {line}");
        }

        await fixture.JoinAsync([.. Enumerable.Range(0, 7).Select(peer => $"o{peer}")]);
        for (var i = 0; i < 12; i++)
        {
            await fixture.SayAsync(i < 7 ? "bob" : "alice", $"shared {i}");
        }

        await DeriveAsync(fixture);

        model.Transcripts.Count.ShouldBe(5);
        model.Transcripts[^1].Contents.ShouldBe(Enumerable.Range(1, 11).Select(i => $"shared {i}"));
    }

    /// <summary>Both targets have the same early observers, so only the call's own targets can refuse the citation.</summary>
    [Fact]
    public async Task FactCitingATargetOfAnotherCall_IsDropped()
    {
        string? first = null;
        using var model = new TranscriptChatClient(transcript =>
            transcript.TargetIds.Contains(first)
                ? [Fact(PlainFact, first!)]
                : [Fact(DetailFact, first!), Fact(Tea, first!, transcript.TargetIds[0])]);
        using var fixture = new DeriverFixture(chat: model);
        await fixture.SeedAsync();
        await JoinOneByOneAsync(fixture, 5);
        first = (await fixture.SayAsync("alice", "I live in Lisbon.")).PublicId;
        await fixture.SayAsync("alice", "I like it there.");

        await DeriveAsync(fixture);

        model.Transcripts.Count.ShouldBe(2);
        foreach (var observer in new[] { "alice", "bob", "o4" })
        {
            (await FactsAsync(fixture, observer)).ShouldBe([PlainFact], observer);
        }
    }

    /// <summary>Records the text of every request sent to <paramref name="inner"/>, system prompt included.</summary>
    private sealed class RequestRecorder(IChatClient inner) : DelegatingChatClient(inner)
    {
        public List<IReadOnlyList<string>> Requests { get; } = [];

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var sent = messages.ToList();
            Requests.Add([.. sent.Select(message => message.Text)]);
            return base.GetResponseAsync(sent, options, cancellationToken);
        }
    }
}
