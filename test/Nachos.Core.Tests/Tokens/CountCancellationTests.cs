using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Context;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Deriver;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tests.Summarizer;
using Nachos.Core.Tokens;
using Nachos.Core.Tokens.O200k;
using Shouldly;

namespace Nachos.Core.Tests.Tokens;

/// <summary>A caller's cancellation reaches the token counter.</summary>
public sealed class CountCancellationTests
{
    [Fact]
    public void TheDefaultRefusesToStart_AndTheO200kCounterPassesTheTokenOn()
    {
        var cancelled = new CancellationToken(canceled: true);

        Should.Throw<OperationCanceledException>(() => ((ITokenCounter)new OneByOne()).Count("a", cancelled));
        Should.Throw<OperationCanceledException>(() => new TiktokenTokenCounter().Count("a", cancelled));
        ((ITokenCounter)new OneByOne()).Count("ab", default).ShouldBe(2);
        new TiktokenTokenCounter().Count("hello", default).ShouldBe(1);
    }

    [Fact]
    public async Task SessionContext_CountsUnderTheCallersToken()
    {
        var counter = new TokenRecordingCounter();
        using var f = await new MemoryFixture(counter).SeedAsync();
        await f.AddAsync("alice likes tea");
        await f.PostAsync("alice", "I like tea");
        await f.PeerContext.SetCardAsync(MemoryFixture.W, "bob", "alice", ["likes tea"], default);
        using var cancel = new CancellationTokenSource();
        counter.Expect(cancel.Token);

        var context = await f.SessionContext.GetContextAsync(MemoryFixture.W, "S1",
            new SessionContextRequest(1_000, true, new ContextRepresentation("bob", "alice", new RepresentationQuery(), null)),
            VisibilityPolicy.Unrestricted, cancel.Token);

        context.Messages.ShouldNotBeEmpty();
        counter.ShouldHaveCountedUnderTheTokenOnly();
    }

    [Fact]
    public async Task Summarizer_CountsUnderTheCallersToken()
    {
        var counter = new TokenRecordingCounter();
        using var fixture = new SummarizerFixture(counter: counter);
        await fixture.SeedAsync();
        fixture.Options.Summary.MaxInputTokens = 2_000;
        await fixture.SayAsync(4, content: number => new string('a', 1_000));
        var lease = await fixture.AcquireAsync();
        fixture.Chat.EnqueueText("a summary");
        using var cancel = new CancellationTokenSource();
        counter.Expect(cancel.Token);

        await fixture.HandleAsync(lease, cancel.Token);

        counter.ShouldHaveCountedUnderTheTokenOnly();
    }

    private sealed class OneByOne : ITokenCounter
    {
        public int Count(string text) => text.Length;
    }

    private sealed class TokenRecordingCounter : ITokenCounter
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<CancellationToken?> _calls = new();
        private CancellationToken? _expected;

        public void Expect(CancellationToken token)
        {
            _calls.Clear();
            _expected = token;
        }

        public int Count(string text)
        {
            _calls.Enqueue(null);
            return text.Length;
        }

        public int Count(string text, CancellationToken cancellationToken)
        {
            _calls.Enqueue(cancellationToken);
            return text.Length;
        }

        public void ShouldHaveCountedUnderTheTokenOnly()
        {
            _calls.ShouldNotBeEmpty();
            _calls.ShouldAllBe(token => token == _expected);
        }
    }
}
