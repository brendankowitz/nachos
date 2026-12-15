using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Search;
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

    /// <summary>
    /// With tiktoken, the explicit rows render in fewer tokens inside the document than their own counts add up to, so
    /// the prefetch's charge is corrected down to its rendered share before the history is read. Charged by the rows'
    /// own counts, the history would see too little to take a message the whole document has room for.
    /// </summary>
    [Fact]
    public async Task History_ReadAfterPrefetchChargedAtItsRenderedShare_FillsExactly()
    {
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var counter = f.Counter;
        counter.ShouldBeOfType<TiktokenTokenCounter>();
        var oldest = await f.Memory.AddAsync("first");
        var middle = await f.Memory.AddAsync("first");
        var newest = await f.Memory.AddAsync("first");
        // Read without a generator, the explicit rows are newest first.
        ConclusionRecord[] rows = [newest, middle, oldest];
        var standalone = rows.Sum(row => DialecticPrompts.RowTokens(counter, row));
        // At least as long as the rows, so half of the whole document holds them.
        var message = await f.Memory.PostAsync("alice", string.Concat(Enumerable.Repeat(" hello", standalone)));
        var instruction = PadFixedPart(f, counter);
        const string query = "remember";
        var emptyDocument = DialecticPrompts.Document(query, "low", "S1");
        var fixedTokens = prompts.Fixed(counter, emptyDocument, f.Tools, instruction);
        var rendered = Share(counter, Document(query, rows, []), emptyDocument);
        var history = counter.Count(Row(message));
        var whole = Share(counter, Document(query, rows, [message]), emptyDocument);
        // The whole document fits exactly; the rows are admitted within half of it by their own counts.
        var remaining = whole;
        standalone.ShouldBeLessThanOrEqualTo(remaining / 2);
        rendered.ShouldBeLessThan(standalone, "tiktoken merges across the rows' boundaries");
        // Charged by the rows' own counts, the message would not fit what remains; charged by their rendered share, it does.
        (remaining - standalone).ShouldBeLessThan(history);
        (remaining - rendered).ShouldBeGreaterThanOrEqualTo(history);
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + remaining;
        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(query: query, sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        var document = DialecticFixture.Document(request);
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe(rows.Select(row => row.PublicId));
        DialecticFixture.Ids(document["session"]!["messages"]).ShouldBe([message.PublicId]);
        DialecticPrompts.Measure(counter, request).ShouldBe(f.Nachos.Dialectic.MaxInputTokens);
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe([message.PublicId]);
    }

    /// <summary>
    /// With one token per character, the comma between two kept rows makes their rendered share one more than their own
    /// counts; that token is charged before the history is read, so the reader does not take a message the whole
    /// document then has to remove.
    /// </summary>
    [Fact]
    public async Task History_ReadAfterPrefetchChargedAtItsRenderedShare_NoMessageOvercommitted()
    {
        var counter = new RecordingCharCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        using var f = await new DialecticFixture(counter) { WithEmbeddings = false }.SeedAsync();
        var older = await f.Memory.AddAsync(new string('o', 300));
        var newer = await f.Memory.AddAsync(new string('n', 300));
        var instruction = PadFixedPart(f);
        var emptyDocument = DialecticPrompts.Document(DialecticFixture.Query, "low", "S1");
        var fixedTokens = prompts.Fixed(counter, emptyDocument, f.Tools, instruction);
        var standalone = DialecticPrompts.RowTokens(counter, newer) + DialecticPrompts.RowTokens(counter, older);
        var rendered = standalone + 1;
        Share(counter, Document(DialecticFixture.Query, [newer, older], []), emptyDocument).ShouldBe(rendered);
        // Half of what remains holds both rows exactly, so the trim keeps both; the rest is the history's.
        var remaining = 2 * rendered;
        // Every alice row in a two-character session carries the same envelope around its content.
        var rowOverhead = Tokens(await f.Memory.PostAsync("alice", "x", session: "S2")) - 1;
        const string latestContent = "the latest message";
        // Charged by the rows' own counts, the reader would have exactly room for the earlier message after the latest,
        // and the whole document, with the comma between the two rows and the one between the two messages, would not.
        var earlier = await f.Memory.PostAsync("alice",
            new string('e', remaining - standalone - (rowOverhead + latestContent.Length) - rowOverhead));
        var latest = await f.Memory.PostAsync("alice", latestContent);
        (Tokens(latest) + Tokens(earlier)).ShouldBe(remaining - standalone);
        f.Nachos.Dialectic.MaxInputTokens = fixedTokens + remaining;
        f.Nachos.Dialectic.SessionHistoryTokens = remaining;
        f.Chat.EnqueueText("answer");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        var document = DialecticFixture.Document(request);
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([newer.PublicId, older.PublicId]);
        DialecticFixture.Ids(document["session"]!["messages"]).ShouldBe([latest.PublicId]);
        DialecticPrompts.Measure(counter, request).ShouldBeLessThanOrEqualTo(f.Nachos.Dialectic.MaxInputTokens);
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe([latest.PublicId]);
        // The reader measured the earlier message and left it out, so no document counted whole ever held it.
        counter.Counted.ShouldContain(Row(earlier));
        counter.Counted.Where(text => text.StartsWith("{\"query\":", StringComparison.Ordinal))
            .ShouldAllBe(text => !text.Contains(earlier.PublicId));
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
    public async Task History_LimitReachedAtPageEnd_NextPageNotRead()
    {
        using var f = await new MemoryFixture(Counter).SeedAsync();
        var stored = await ContextKit.AppendAsync(f, "S1", [.. Enumerable.Range(0, 150).Select(i => $"message {i}")]);
        var newestPage = stored.TakeLast(SessionHistoryReader.PageSize).ToList();
        var pageTokens = newestPage.Sum(Tokens);
        var reads = 0;
        var store = SearchListSpy.Wrap(f.Store, () => reads++);

        var byHistoryLimit = await Reader(store, pageTokens).ReadAsync(Request("S1"), new InputBudget(1_000_000), default);
        var historyLimitReads = reads;
        reads = 0;
        var budget = new InputBudget(pageTokens);
        var byBudget = await Reader(store, 100_000).ReadAsync(Request("S1"), budget, default);

        byHistoryLimit.Select(m => m.PublicId).ShouldBe(newestPage.Select(m => m.PublicId));
        historyLimitReads.ShouldBe(1, "the history limit is spent at the end of the first page");
        byBudget.Select(m => m.PublicId).ShouldBe(newestPage.Select(m => m.PublicId));
        budget.Remaining.ShouldBe(0);
        reads.ShouldBe(1, "the budget is spent at the end of the first page");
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

    /// <summary>A reader over <paramref name="store"/>, through a search service over the same store.</summary>
    private static SessionHistoryReader Reader(IMemoryStore store, int sessionHistoryTokens)
    {
        var options = new NachosOptions();
        options.Dialectic.SessionHistoryTokens = sessionHistoryTokens;
        return new SessionHistoryReader(store, new HybridSearchService(store, Options.Create(options)), Options.Create(options), Counter);
    }

    /// <summary>bob asking about alice, restricted to <paramref name="session"/> as a request naming it is.</summary>
    private static DialecticRequest Request(string? session) => new(MemoryFixture.W, "bob", "alice", "q", ReasoningLevel.Low, session,
        IncludeEvidence: true, ResponseFormat: null, session is null ? VisibilityPolicy.Unrestricted : VisibilityPolicy.Create([session], null));

    private static string Row(MessageRecord message) => ToolProjection.Message(message).ToJsonString(DialecticPrompts.ModelText);

    private static int Tokens(MessageRecord message) => Counter.Count(Row(message));

    /// <summary>The input document bob sends about alice in S1 at the low level, holding <paramref name="rows"/> and <paramref name="history"/>.</summary>
    private static string Document(string query, IEnumerable<ConclusionRecord> rows, IEnumerable<MessageRecord> history)
    {
        var document = JsonNode.Parse(DialecticPrompts.Document(query, "low", "S1"))!.AsObject();
        document["explicit_conclusions"] = new JsonArray(
            [.. rows.Select(row => ToolProjection.Conclusion(new ProjectedConclusion(row, []), includeSourceIds: false))]);
        document["session"]!["messages"] = new JsonArray([.. history.Select(ToolProjection.Message)]);
        return document.ToJsonString(DialecticPrompts.ModelText);
    }

    /// <summary>What <paramref name="document"/> adds to <paramref name="emptyDocument"/>, each counted as the service counts the input document.</summary>
    private static int Share(ITokenCounter counter, string document, string emptyDocument) =>
        DialecticPrompts.Measure(counter, [new ChatMessage(ChatRole.User, document)])
        - DialecticPrompts.Measure(counter, [new ChatMessage(ChatRole.User, emptyDocument)]);

    /// <summary>A 10,000-token deployment instruction under <paramref name="counter"/>, so a budget a little above the fixed part is still a valid <c>MaxInputTokens</c>.</summary>
    private static string PadFixedPart(DialecticFixture f, ITokenCounter counter)
    {
        var instruction = string.Concat(Enumerable.Repeat(" g", 10_000));
        f.Nachos.Deriver.MaxCustomInstructionsTokens = counter.Count(instruction);
        f.Nachos.CustomInstructions = instruction;
        return instruction;
    }

    /// <summary>A 6,000-token deployment instruction, so a budget a little above the fixed part is still a valid <c>MaxInputTokens</c>.</summary>
    private static string PadFixedPart(DialecticFixture f)
    {
        f.Nachos.Deriver.MaxCustomInstructionsTokens = 6_000;
        f.Nachos.CustomInstructions = new string('g', 6_000);
        return f.Nachos.CustomInstructions;
    }

    /// <summary>Forwards every store call and reports each range read of messages (<see cref="IMessageSearch.ListAsync"/>).</summary>
    public class SearchListSpy : DispatchProxy
    {
        private object _target = null!;
        private IMessageSearch? _search;
        private Action _listed = null!;

        internal static IMemoryStore Wrap(IMemoryStore store, Action listed)
        {
            var search = Create<IMessageSearch, SearchListSpy>();
            ((SearchListSpy)(object)search).Init(store.Search, null, listed);
            var memory = Create<IMemoryStore, SearchListSpy>();
            ((SearchListSpy)(object)memory).Init(store, search, listed);
            return memory;
        }

        private void Init(object target, IMessageSearch? search, Action listed) => (_target, _search, _listed) = (target, search, listed);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.DeclaringType == typeof(IMemoryStore) && targetMethod.Name == $"get_{nameof(IMemoryStore.Search)}")
            {
                return _search;
            }

            if (targetMethod.DeclaringType == typeof(IMessageSearch) && targetMethod.Name == nameof(IMessageSearch.ListAsync))
            {
                _listed();
            }

            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
