using System.Text.Json.Nodes;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;
using Xunit;

namespace Nachos.Testing;

/// <summary>
/// The M3 append additions (chunks and summary work, <see cref="MessageAppend"/>), <see cref="ISummaryStore"/>, and the
/// chunk side of <see cref="IEmbeddingStore"/>. A provider's test project derives from this class and supplies the store.
/// </summary>
public abstract class M3StoreContractTests : M3ContractTestBase
{
    private static IdempotencyWrite ThrowingWrite(string key) =>
        new(key, new string('a', 64), 201, _ => throw new InvalidOperationException("serializer failed"), TimeSpan.FromMinutes(10));

    private static async Task<IReadOnlyList<MessageRecord>> AppendManyAsync(
        IMemoryStore store, string workspace, string session, int count, SummaryIntent? summary = null) =>
        await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([.. Enumerable.Range(0, count).Select(i => Msg("bob", $"message {i}"))], Summary: summary),
            Ct);

    /// <summary>Leases and completes every due summary item, returning them in queue order.</summary>
    private static async Task<List<WorkItemRecord>> DrainSummaryItemsAsync(IMemoryStore store)
    {
        var items = new List<WorkItemRecord>();
        while (await AcquireAsync(store, WorkTaskType.Summary) is { } lease)
        {
            items.AddRange(lease.Items);
            await store.WorkQueue.CompleteAsync(lease, Ct);
        }

        return items;
    }

    private static NewSummary Summary(MessageRecord through, string content, SummaryKind kind = SummaryKind.Short) =>
        new(kind, content, through.PublicId, through.Seq, content.Length);

    /// <summary>What the store keeps for <paramref name="summary"/>, stamped at <paramref name="savedAt"/> by its clock.</summary>
    private static SummaryRecord Stored(NewSummary summary, DateTimeOffset savedAt) =>
        new(summary.Kind, summary.Content, summary.CoversThroughMessageId, summary.CoversThroughSeq, summary.TokenCount, savedAt);

    // ---------------------------------------------------------------- chunks

    [Fact]
    public async Task Append_InsertsPendingChunks_Atomically()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);

        var appended = await store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "first message"), Msg("bob", "second message")], Chunks: [["a0", "a1"], ["b0"]]),
            Ct);

        var pending = (await store.Embeddings.ListPendingAsync(100_000, Ct)).Where(p => p.WorkspaceName == workspace).ToList();
        pending.ShouldBe(
            [
                PendingEmbedding.ForChunk(workspace, appended[0].PublicId, 0, "a0"),
                PendingEmbedding.ForChunk(workspace, appended[0].PublicId, 1, "a1"),
                PendingEmbedding.ForChunk(workspace, appended[1].PublicId, 0, "b0"),
            ],
            ignoreOrder: true);
        var countBefore = await store.Embeddings.CountPendingAsync(Ct);

        await Should.ThrowAsync<InvalidOperationException>(() => store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([Msg("bob", "third message")], ThrowingWrite(Unique("key")), Chunks: [["c0"]]),
            Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg("bob", "fourth message")], Chunks: [["d0"], ["d1"]]), Ct));

        (await store.Embeddings.CountPendingAsync(Ct)).ShouldBe(countBefore);
        (await store.Messages.ListAsync(workspace, session, null, new PageRequest(), Ct)).Total.ShouldBe(2);
    }

    [Fact]
    public async Task PendingCounts_SplitByKind_AndSumToTotal()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members("alice", "bob"), Ct);
        var conclusionsBefore = await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, Ct);
        var chunksBefore = await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.MessageChunk, Ct);
        var totalBefore = await store.Embeddings.CountPendingAsync(Ct);
        totalBefore.ShouldBe(conclusionsBefore + chunksBefore);

        await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion("alice", "bob", session, ConclusionLevel.Explicit, "bob likes tea", null, [], null)], Ct);
        await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg("bob", "one message")], Chunks: [["part 0", "part 1"]]), Ct);

        (await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.Conclusion, Ct)).ShouldBe(conclusionsBefore + 1);
        (await store.Embeddings.CountPendingAsync(PendingEmbeddingKind.MessageChunk, Ct)).ShouldBe(chunksBefore + 2);
        (await store.Embeddings.CountPendingAsync(Ct)).ShouldBe(totalBefore + 3);
    }

    [Fact]
    public async Task ListPending_Skip_LeavesOutTheOldest_AcrossKindsAndWorkspaces()
    {
        var (store, _) = await NewStoreAsync();
        foreach (var content in new[] { "one", "two" })
        {
            var (workspace, session) = await NewSessionAsync(store);
            await store.Sessions.AddPeersAsync(workspace, session, Members("alice", "bob"), Ct);
            await store.Conclusions.InsertAsync(
                workspace, [new NewConclusion("alice", "bob", session, ConclusionLevel.Explicit, content, null, [], null)], Ct);
            await store.Messages.AppendAsync(
                workspace, session, new MessageAppend([Msg("bob", content)], Chunks: [[content]]), Ct);
        }

        var all = await store.Embeddings.ListPendingAsync(100_000, Ct);

        (await store.Embeddings.ListPendingAsync(2, 1, Ct)).ShouldBe(all.Skip(1).Take(2));
        (await store.Embeddings.ListPendingAsync(100_000, all.Count - 1, Ct)).ShouldBe(all.Skip(all.Count - 1));
        (await store.Embeddings.ListPendingAsync(10, all.Count, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ChunkEmbedding_SaveAndMarkFailed_LeaveTheBacklog()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg("bob", "chunked message")], Chunks: [["c0", "c1"]]), Ct);
        var pending = (await store.Embeddings.ListPendingAsync(100_000, Ct)).Where(p => p.WorkspaceName == workspace).ToList();

        await store.Embeddings.SaveAsync(pending.Single(p => p.ChunkIndex == 0), Vector(0), "test-model", Ct);
        await store.Embeddings.MarkFailedAsync(pending.Single(p => p.ChunkIndex == 1), Ct);

        (await store.Embeddings.ListPendingAsync(100_000, Ct)).ShouldNotContain(p => p.WorkspaceName == workspace);
        await Should.ThrowAsync<ArgumentException>(
            () => store.Embeddings.SaveAsync(pending[0], new float[3], "test-model", Ct));
    }

    [Fact]
    public async Task Unchunked_ListsOnlyMessagesWithoutChunks()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var chunked = (await store.Messages.AppendAsync(
            workspace, session, new MessageAppend([Msg("bob", "chunked")], Chunks: [["chunked"]]), Ct)).Single();
        var legacy = await store.Messages.AppendAsync(
            workspace, session, [Msg("bob", "appended before M3"), Msg("bob", " \t\n")], idempotency: null, Ct);

        var unchunked = (await store.Embeddings.ListUnchunkedMessagesAsync(100_000, Ct))
            .Where(m => m.WorkspaceName == workspace)
            .Select(m => m.PublicId)
            .ToList();
        unchunked.ShouldBe([legacy[0].PublicId]);

        var chunk = new MessageChunk(workspace, session, legacy[0].PublicId, 0, "appended before M3");
        await store.Embeddings.AddChunksAsync([chunk], Ct);
        var pendingAfterFirst = await store.Embeddings.CountPendingAsync(Ct);
        await store.Embeddings.AddChunksAsync([chunk, chunk with { MessageId = chunked.PublicId }], Ct);

        (await store.Embeddings.CountPendingAsync(Ct)).ShouldBe(pendingAfterFirst);
        (await store.Embeddings.ListUnchunkedMessagesAsync(100_000, Ct)).ShouldNotContain(m => m.WorkspaceName == workspace);
        await store.Embeddings.AddChunksAsync([chunk with { MessageId = "missing" }], Ct);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => store.Embeddings.AddChunksAsync([chunk with { ChunkIndex = -1 }], Ct));
    }

    // ---------------------------------------------------------------- summary work

    [Theory]
    [InlineData(17, 6, new[] { "short:20" })]
    [InlineData(58, 3, new[] { "short:60", "long:60" })]
    [InlineData(0, 45, new[] { "short:40" })]
    [InlineData(0, 19, new string[0])]
    [InlineData(19, 1, new[] { "short:20" })]
    [InlineData(20, 1, new string[0])]
    public async Task Append_SummaryThresholdCrossed_EnqueuesOnePerKind(int prior, int batch, string[] expected)
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        if (prior > 0)
        {
            await AppendManyAsync(store, workspace, session, prior);
        }

        var appended = await AppendManyAsync(store, workspace, session, batch, new SummaryIntent(20, 60));

        var items = await DrainSummaryItemsAsync(store);
        items.Select(item => SummaryPayload.Read(item.Payload)).Select(work => $"{work.Kind.ToString().ToLowerInvariant()}:{work.ThroughSeq}")
            .ShouldBe(expected);
        foreach (var item in items)
        {
            var throughSeq = SummaryPayload.Read(item.Payload).ThroughSeq;
            item.WorkUnitKey.ShouldBe(WorkUnitKeys.Summary(workspace, session));
            item.TaskType.ShouldBe(WorkTaskType.Summary);
            item.WorkspaceName.ShouldBe(workspace);
            item.SessionName.ShouldBe(session);
            item.TokenCount.ShouldBe(0);
            item.MessageId.ShouldBe(appended.Single(m => m.Seq == throughSeq).PublicId);
        }
    }

    [Fact]
    public async Task Append_SummaryDisabled_EnqueuesNothing()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);

        // Core passes no intent when the session's summaries are disabled.
        await AppendManyAsync(store, workspace, session, 70);
        await Should.ThrowAsync<InvalidOperationException>(() => store.Messages.AppendAsync(
            workspace,
            session,
            new MessageAppend([.. Enumerable.Range(0, 30).Select(i => Msg("bob", $"m{i}"))], ThrowingWrite(Unique("key")), Summary: new SummaryIntent(20, 60)),
            Ct));

        (await DrainSummaryItemsAsync(store)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- summaries

    [Fact]
    public async Task SaveSummary_OlderCoverage_IsIgnored()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var intent = new SummaryIntent(20, 60);
        var messages = (await AppendManyAsync(store, workspace, session, 20, intent)).ToList();
        (await store.Summaries.ListAsync(workspace, session, Ct)).ShouldBeEmpty();

        // The second batch's item waits behind the first lease, so each gets its own lease.
        var first = (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull();
        messages.AddRange(await AppendManyAsync(store, workspace, session, 20, intent));
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.Summaries.SaveAsync(first, workspace, session, [Summary(messages[39], "through forty")], Ct);
        var second = (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull();
        await store.Summaries.SaveAsync(second, workspace, session, [Summary(messages[19], "through twenty")], Ct);

        var stored = (await store.Summaries.GetAsync(workspace, session, SummaryKind.Short, Ct)).ShouldNotBeNull();
        stored.ShouldBe(Stored(Summary(messages[39], "through forty"), Start.AddMinutes(1)));
        (await store.Summaries.GetAsync(workspace, session, SummaryKind.Long, Ct)).ShouldBeNull();
        (await store.Summaries.ListAsync(workspace, session, Ct)).ShouldBe([stored]);
        var totals = (await store.WorkQueue.GetStatusAsync(workspace, null, null, session, Ct)).Totals;
        totals.Completed.ShouldBe(2);
        totals.Pending.ShouldBe(0);
    }

    [Fact]
    public async Task SaveSummary_NewerCoverage_ReplacesInPlace()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var intent = new SummaryIntent(20, 40);
        var messages = (await AppendManyAsync(store, workspace, session, 20, intent)).ToList();
        await store.Summaries.SaveAsync(
            (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull(), workspace, session, [Summary(messages[19], "twenty")], Ct);
        messages.AddRange(await AppendManyAsync(store, workspace, session, 20, intent));

        var both = (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull();
        both.Items.Select(item => SummaryPayload.Read(item.Payload)).ShouldBe(
            [new SummaryWork(SummaryKind.Short, 40), new SummaryWork(SummaryKind.Long, 40)]);
        await Should.ThrowAsync<ArgumentException>(() => store.Summaries.SaveAsync(
            both, workspace, session, [Summary(messages[39], "a"), Summary(messages[39], "b")], Ct));
        await store.Summaries.SaveAsync(
            both, workspace, session, [Summary(messages[39], "forty"), Summary(messages[39], "long forty", SummaryKind.Long)], Ct);

        (await store.Summaries.ListAsync(workspace, session, Ct))
            .ShouldBe([Stored(Summary(messages[39], "forty"), Start), Stored(Summary(messages[39], "long forty", SummaryKind.Long), Start)]);
        (await AcquireAsync(store, WorkTaskType.Summary)).ShouldBeNull();
    }

    [Fact]
    public async Task SaveSummary_LeaseLost_WritesNothing()
    {
        var (store, clock) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var messages = await AppendManyAsync(store, workspace, session, 20, new SummaryIntent(20, 60));
        var stale = (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull();
        clock.Advance(Lease + TimeSpan.FromSeconds(1));
        var current = (await AcquireAsync(store, WorkTaskType.Summary, "worker-2")).ShouldNotBeNull();

        await Should.ThrowAsync<LeaseLostException>(
            () => store.Summaries.SaveAsync(stale, workspace, session, [Summary(messages[19], "stale")], Ct));

        (await store.Summaries.ListAsync(workspace, session, Ct)).ShouldBeEmpty();
        await store.WorkQueue.RenewAsync(current, Lease, Ct);
    }

    [Fact]
    public async Task SaveSummary_UnknownCoverageOrOtherUnit_Rejected_AndLeaseKept()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await NewSessionAsync(store);
        var messages = await AppendManyAsync(store, workspace, session, 20, new SummaryIntent(20, 60));
        var lease = (await AcquireAsync(store, WorkTaskType.Summary)).ShouldNotBeNull();

        await Should.ThrowAsync<NotFoundException>(
            () => store.Summaries.SaveAsync(lease, workspace, session, [Summary(messages[19], "x") with { CoversThroughSeq = 7 }], Ct));
        await Should.ThrowAsync<NotFoundException>(
            () => store.Summaries.GetAsync(workspace, Unique("missing"), SummaryKind.Short, Ct));
        var other = Unique("sess");
        await store.Sessions.GetOrCreateAsync(workspace, other, null, null, null, Ct);
        await Should.ThrowAsync<ArgumentException>(
            () => store.Summaries.SaveAsync(lease, workspace, other, [Summary(messages[19], "x")], Ct));

        (await store.Summaries.ListAsync(workspace, other, Ct)).ShouldBeEmpty();

        await store.WorkQueue.RenewAsync(lease, Lease, Ct);
    }

    /// <summary>D10: corroboration appends the re-deriving messages to <c>source_message_ids</c>, the ids already there first.</summary>
    [Fact]
    public async Task CorroborationMergesSourceMessageIdsInOrder()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ObservedSessionAsync(store);
        var told = await ProvenancedAsync(store, workspace, session, "bob likes tea", "m1", "m2");

        await CorroborateAsync(store, workspace, session, [told.PublicId], new() { [told.PublicId] = ["m3", "m4"] });

        var after = (await store.Conclusions.GetAsync(workspace, told.PublicId, Ct)).ShouldNotBeNull();
        SourceMessageIds(after).ShouldBe(["m1", "m2", "m3", "m4"]);
        after.TimesDerived.ShouldBe(2);
        after.InternalMetadata["prompt"]!.GetValue<string>().ShouldBe("deriver.v1");
    }

    /// <summary>D10: the union is ordinal and de-duplicated, both against the ids already there and within the supply.</summary>
    [Fact]
    public async Task CorroborationUnionIsDeduplicated()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ObservedSessionAsync(store);
        var told = await ProvenancedAsync(store, workspace, session, "bob likes tea", "m1", "m2");
        var bare = (await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion("alice", "bob", session, ConclusionLevel.Explicit, "bob likes rain", null, [], null)], Ct)).Single();

        await CorroborateAsync(
            store,
            workspace,
            session,
            [told.PublicId, bare.PublicId],
            new() { [told.PublicId] = ["m2", "M1", "m3", "m3", "m1"], [bare.PublicId] = ["m5", "m5", "m4"] });

        SourceMessageIds((await store.Conclusions.GetAsync(workspace, told.PublicId, Ct)).ShouldNotBeNull()).ShouldBe(["m1", "m2", "M1", "m3"]);
        SourceMessageIds((await store.Conclusions.GetAsync(workspace, bare.PublicId, Ct)).ShouldNotBeNull()).ShouldBe(["m5", "m4"]);
    }

    /// <summary>
    /// D10: sources are optional; without them a corroboration still counts each occurrence and leaves the provenance as
    /// it was. Guard.
    /// </summary>
    [Fact]
    public async Task CorroborationWithoutSourcesKeepsTimesDerivedBehaviour()
    {
        var (store, _) = await NewStoreAsync();
        var (workspace, session) = await ObservedSessionAsync(store);
        var told = await ProvenancedAsync(store, workspace, session, "bob likes tea", "m1");

        await CorroborateAsync(store, workspace, session, [told.PublicId, told.PublicId], sources: null);

        var after = (await store.Conclusions.GetAsync(workspace, told.PublicId, Ct)).ShouldNotBeNull();
        after.TimesDerived.ShouldBe(3);
        SourceMessageIds(after).ShouldBe(["m1"]);
    }

    /// <summary>A workspace with alice (observing others) and bob as members of one session.</summary>
    private static async Task<(string Workspace, string Session)> ObservedSessionAsync(IMemoryStore store)
    {
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(
            workspace, session, new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveOthers: true), ["bob"] = new() }, Ct);
        return (workspace, session);
    }

    /// <summary>An explicit conclusion of (alice, bob) whose provenance names <paramref name="messageIds"/>.</summary>
    private static async Task<ConclusionRecord> ProvenancedAsync(
        IMemoryStore store, string workspace, string session, string content, params string[] messageIds)
    {
        var metadata = new JsonObject
        {
            ["source_message_ids"] = new JsonArray([.. messageIds.Select(id => (JsonNode)id)]),
            ["prompt"] = "deriver.v1",
        };
        return (await store.Conclusions.InsertAsync(
            workspace, [new NewConclusion("alice", "bob", session, ConclusionLevel.Explicit, content, null, [], metadata)], Ct)).Single();
    }

    /// <summary>Commits a derivation of a new message from bob that only corroborates <paramref name="ids"/>.</summary>
    private static async Task CorroborateAsync(
        IMemoryStore store, string workspace, string session, IReadOnlyList<string> ids, Dictionary<string, IReadOnlyList<string>>? sources)
    {
        await store.Messages.AppendAsync(workspace, session, [Msg("bob", "I still like tea.")], null, [DeriveIntent.Derive], Ct);
        var lease = (await AcquireAsync(store, WorkTaskType.Representation)).ShouldNotBeNull();
        await store.Conclusions.CommitDerivationAsync(lease, new DerivationChanges(workspace, [], ids, [], sources), Ct);
    }

    private static IReadOnlyList<string> SourceMessageIds(ConclusionRecord conclusion) =>
        [.. conclusion.InternalMetadata["source_message_ids"]!.AsArray().Select(id => id!.GetValue<string>())];
}
