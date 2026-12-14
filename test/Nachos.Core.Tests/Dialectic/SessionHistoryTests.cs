using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Context;
using Nachos.Core.Tests.Memory;
using Nachos.Core.Tokens;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>Session history (D9): the observer's newest messages of the named session, whole, within the budgets.</summary>
public sealed class SessionHistoryTests
{
    private static readonly CharTokenCounter Counter = new();

    [Fact]
    public async Task History_WithinBudget_WholeMessagesChronological()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();
        var m1 = await f.PostAsync("alice", "the first thing alice said");
        var m2 = await f.PostAsync("bob", "hi");
        var m3 = await f.PostAsync("alice", "the third thing, a little longer");
        var m4 = await f.PostAsync("bob", "the fourth thing bob said");
        var m5 = await f.PostAsync("alice", "the fifth and newest thing");
        var exact = Tokens(m3) + Tokens(m4) + Tokens(m5);
        var budget = new InputBudget(100_000);

        var kept = await Reader(f, sessionHistoryTokens: exact).ReadAsync(Request("S1"), budget, default);
        var oneShort = await Reader(f, sessionHistoryTokens: exact - 1).ReadAsync(Request("S1"), new InputBudget(100_000), default);

        kept.Select(m => m.PublicId).ShouldBe([m3.PublicId, m4.PublicId, m5.PublicId]);
        budget.Remaining.ShouldBe(100_000 - exact, "each kept message is charged by its rendered row");
        // m3 no longer fits, so the history stops there: the shorter m2 behind it is not taken instead.
        Tokens(m2).ShouldBeLessThan(Tokens(m3));
        oneShort.Select(m => m.PublicId).ShouldBe([m4.PublicId, m5.PublicId]);
        m1.Seq.ShouldBeLessThan(m2.Seq);
    }

    [Fact]
    public async Task History_WithinRemainingInputBudget()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();
        await f.PostAsync("alice", "an old message from long ago");
        var m2 = await f.PostAsync("alice", "a middle message");
        var m3 = await f.PostAsync("bob", "a newer message");
        var budget = new InputBudget(Tokens(m3) + Tokens(m2) + Tokens(m2) - 1);

        var kept = await Reader(f, sessionHistoryTokens: 4_000).ReadAsync(Request("S1"), budget, default);

        kept.Select(m => m.PublicId).ShouldBe([m2.PublicId, m3.PublicId]);
        budget.Remaining.ShouldBe(Tokens(m2) - 1);
    }

    [Fact]
    public async Task History_WithinRemainingInputBudget_ThroughChat_LeftOutNotEvidence()
    {
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(Counter) { WithEmbeddings = false }.SeedAsync();
        var m1 = await f.Memory.PostAsync("alice", "the oldest message of the session");
        var m2 = await f.Memory.PostAsync("alice", "an older message of the session");
        var m3 = await f.Memory.PostAsync("bob", "a newer message");
        var m4 = await f.Memory.PostAsync("alice", "the newest message");
        var instruction = PadFixedPart(f);
        var emptyDocument = DialecticPrompts.Document(DialecticFixture.Query, "low", "S1");
        var fixedTokens = prompts.Fixed(Counter, emptyDocument, f.Tools, instruction);
        // Room for the newest two rows and the comma between them; the third does not fit.
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + Tokens(m4) + Tokens(m3) + 1;
        f.Nachos.Dialectic.SessionHistoryTokens.ShouldBeGreaterThan(Tokens(m4) + Tokens(m3) + Tokens(m2));
        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        answer.Content.ShouldBe("answer");
        var request = f.Chat.Requests.ShouldHaveSingleItem();
        DialecticPrompts.Measure(Counter, request).ShouldBe(f.Nachos.Dialectic.MaxInputTokens);
        DialecticFixture.Ids(DialecticFixture.Document(request)["session"]!["messages"]).ShouldBe([m3.PublicId, m4.PublicId]);
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe([m3.PublicId, m4.PublicId]);
        answer.Evidence.Messages.Select(m => m.Id).ShouldNotContain(m2.PublicId);
        answer.Evidence.Messages.Select(m => m.Id).ShouldNotContain(m1.PublicId);
    }

    /// <summary>
    /// The prefetch row is placed within half of what remains after the fixed part, and the rows its trim removes are
    /// refunded before the history is read, so the history fills the rest exactly.
    /// </summary>
    [Fact]
    public async Task History_FillsWhatRemainsAfterTrimmedPrefetch()
    {
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(Counter) { WithEmbeddings = false }.SeedAsync();
        var older = await f.Memory.AddAsync(new string('o', 300));
        var newer = await f.Memory.AddAsync(new string('n', 300));
        var m1 = await f.Memory.PostAsync("alice", "the oldest message of the session");
        var m2 = await f.Memory.PostAsync("alice", "an older message of the session");
        var m3 = await f.Memory.PostAsync("alice", "a newer message");
        var instruction = PadFixedPart(f);
        var emptyDocument = DialecticPrompts.Document(DialecticFixture.Query, "low", "S1");
        var fixedTokens = prompts.Fixed(Counter, emptyDocument, f.Tools, instruction);
        var (rowNewer, rowOlder) = (DialecticPrompts.RowTokens(Counter, newer), DialecticPrompts.RowTokens(Counter, older));
        // Both rows fit half of what remains by their own counts, so both are admitted; with the comma between them the
        // rendered share is one over, so the trim removes the older. What remains past the kept row is the history's.
        var remaining = 2 * (rowNewer + rowOlder);
        var history = remaining - rowNewer;
        // The newest message is padded so that it, m3 and m2, with the commas between them, fill the history exactly.
        var rowOverhead = Tokens(m3) - m3.Content.Length;
        var m4 = await f.Memory.PostAsync("alice", new string('m', history - Tokens(m3) - Tokens(m2) - 2 - rowOverhead));
        Tokens(m4).ShouldBe(history - Tokens(m3) - Tokens(m2) - 2);
        // Had the history been read before the prefetch, the reader would also have taken m1.
        Tokens(m1).ShouldBeLessThanOrEqualTo(remaining - history + 2);
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + remaining;
        f.Nachos.Dialectic.SessionHistoryTokens = remaining;
        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        var document = DialecticFixture.Document(request);
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([newer.PublicId]);
        rowNewer.ShouldBeLessThanOrEqualTo(remaining / 2);
        DialecticFixture.Ids(document["session"]!["messages"]).ShouldBe([m2.PublicId, m3.PublicId, m4.PublicId]);
        DialecticPrompts.Measure(Counter, request).ShouldBe(f.Nachos.Dialectic.MaxInputTokens);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([newer.PublicId]);
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe([m2.PublicId, m3.PublicId, m4.PublicId]);
    }

    [Fact]
    public async Task History_TrimmedWhole_OldestRemovedFirst()
    {
        // This counter weighs the assembled document double, so the history admitted message by message no longer fits
        // once the document is counted whole, and the oldest history messages are removed until it does.
        var counter = new DocumentWeightingCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var older = await f.Memory.PostAsync("alice", "an older message");
        var newer = await f.Memory.PostAsync("alice", "a newer message");
        var instruction = PadFixedPart(f);
        var emptyDocument = DialecticPrompts.Document(DialecticFixture.Query, "low", "S1");
        var fixedTokens = prompts.Fixed(counter, emptyDocument, f.Tools, instruction);
        var rows = counter.Count(Row(older)) + counter.Count(Row(newer));
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + rows + 1;
        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        DialecticPrompts.Measure(counter, request).ShouldBeLessThanOrEqualTo(f.Nachos.Dialectic.MaxInputTokens);
        DialecticFixture.Ids(DialecticFixture.Document(request)["session"]!["messages"]).ShouldBe([newer.PublicId]);
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe([newer.PublicId]);
    }

    [Fact]
    public async Task History_PagesPast100Messages()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();
        var stored = await ContextKit.AppendAsync(f, "S1", [.. Enumerable.Range(0, 250).Select(i => $"message {i}")]);
        var budget = new InputBudget(1_000_000);

        var kept = await Reader(f, sessionHistoryTokens: 100_000).ReadAsync(Request("S1"), budget, default);

        kept.Select(m => m.PublicId).ShouldBe(stored.Select(m => m.PublicId));
        budget.Remaining.ShouldBe(1_000_000 - stored.Sum(Tokens));
    }

    [Fact]
    public async Task History_NeverOutsideObserverPerspective()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();
        await f.Store.Sessions.GetOrCreateAsync(MemoryFixture.W, "S3", null, null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }, default);
        await f.PostAsync("alice", "before bob joined", session: "S3");
        await f.Store.Sessions.AddPeersAsync(MemoryFixture.W, "S3",
            new Dictionary<string, SessionPeerConfig> { ["bob"] = new() }, default);
        var seen = await f.PostAsync("alice", "while bob is a member", session: "S3");
        var own = await f.PostAsync("bob", "bob's own words", session: "S3");
        await f.Store.Sessions.RemovePeersAsync(MemoryFixture.W, "S3", ["bob"], default);
        await f.PostAsync("alice", "after bob left", session: "S3");
        await f.PostAsync("alice", "in another session");

        var kept = await Reader(f).ReadAsync(Request("S3"), new InputBudget(100_000), default);

        kept.Select(m => m.Content).ShouldBe([seen.Content, own.Content]);
    }

    [Fact]
    public async Task History_NoSummary()
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var messages = await ContextKit.SummarizedSessionAsync(f.Memory, "S1", ["one", "two"], ["three"],
            shortSummary: "SHORT-SUMMARY-TEXT", longSummary: "LONG-SUMMARY-TEXT");
        f.Chat.EnqueueText("answer");

        await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        var session = DialecticFixture.Document(request)["session"]!.AsObject();
        session.Select(p => p.Key).ShouldBe(["id", "messages"]);
        DialecticFixture.Ids(session["messages"]).ShouldBe(messages.Select(m => m.PublicId));
        request.Messages.ShouldAllBe(m => !m.Text.Contains("SUMMARY-TEXT"));
    }

    [Fact]
    public async Task History_CountsAsRead()
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        await f.Memory.PostAsync("alice", "I only drink green tea");
        f.Chat.EnqueueText("green tea");

        var withSession = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));
        var withoutSession = await f.AnswerAsync(DialecticFixture.Ask());

        withSession.Content.ShouldBe("green tea");
        withoutSession.Content.ShouldBeNull("without a session nothing was read");
        f.Chat.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task History_RecordedAsEvidence()
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var m1 = await f.Memory.PostAsync("alice", "I drink tea");
        var m2 = await f.Memory.PostAsync("bob", "since when?");
        var m3 = await f.Memory.PostAsync("alice", "since forever");
        await f.Memory.PostAsync("alice", "elsewhere", session: "S2");
        f.Chat.EnqueueText("tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        var rows = document["session"]!["messages"]!.AsArray();
        rows.Select(r => r!["id"]!.GetValue<string>()).ShouldBe([m1.PublicId, m2.PublicId, m3.PublicId]);
        rows[0]!.ToJsonString(DialecticPrompts.ModelText).ShouldBe(Row(m1));
        answer.Evidence.Messages.Select(m => (m.Id, m.SessionId, m.PeerId)).ShouldBe(
            [(m1.PublicId, "S1", "alice"), (m2.PublicId, "S1", "bob"), (m3.PublicId, "S1", "alice")]);
    }

    [Fact]
    public async Task MissingSession_404()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();

        await Should.ThrowAsync<NotFoundException>(() => Reader(f).ReadAsync(Request("missing"), new InputBudget(100), default));
    }

    [Fact]
    public async Task NoSession_ReadsAndChargesNothing()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();
        await f.PostAsync("alice", "hello");
        var budget = new InputBudget(100);

        (await Reader(f).ReadAsync(Request(null), budget, default)).ShouldBeEmpty();
        budget.Remaining.ShouldBe(100);
    }

    private static SessionHistoryReader Reader(MemoryFixture f, int sessionHistoryTokens = 4_000)
    {
        var options = new NachosOptions();
        options.Dialectic.SessionHistoryTokens = sessionHistoryTokens;
        return new SessionHistoryReader(f.Store, f.Search, Options.Create(options), Counter);
    }

    /// <summary>bob asking about alice, restricted to <paramref name="session"/> as a request naming it is.</summary>
    private static DialecticRequest Request(string? session) => new(MemoryFixture.W, "bob", "alice", "q", ReasoningLevel.Low, session,
        IncludeEvidence: true, ResponseFormat: null, session is null ? VisibilityPolicy.Unrestricted : VisibilityPolicy.Create([session], null));

    private static string Row(MessageRecord message) => ToolProjection.Message(message).ToJsonString(DialecticPrompts.ModelText);

    private static int Tokens(MessageRecord message) => Counter.Count(Row(message));

    /// <summary>A 6,000-token deployment instruction, so a budget a little above the fixed part is still a valid <c>MaxInputTokens</c>.</summary>
    private static string PadFixedPart(DialecticFixture f)
    {
        f.Nachos.Deriver.MaxCustomInstructionsTokens = 6_000;
        f.Nachos.CustomInstructions = new string('g', 6_000);
        return f.Nachos.CustomInstructions;
    }
}
