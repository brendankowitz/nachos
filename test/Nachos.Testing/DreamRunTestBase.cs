using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Shouldly;

namespace Nachos.Testing;

/// <summary>One small world and the omni dreams of its pair (alice, bob), shared by the contracts of what a dream leaves behind.</summary>
public abstract class DreamRunTestBase : M3ContractTestBase
{
    protected const string Alice = "alice";
    protected const string Bob = "bob";
    protected const string Carol = "carol";

    protected static readonly DreamGateThresholds Gates = new(2, TimeSpan.FromHours(1), TimeSpan.FromHours(8));

    /// <summary>The history retention of the commits below.</summary>
    protected static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    protected async Task<World> ArrangeAsync()
    {
        var (store, clock) = await NewStoreAsync();
        return await ArrangeAsync(store, clock);
    }

    /// <summary>A workspace with alice, bob and carol in one session.</summary>
    protected static async Task<World> ArrangeAsync(IMemoryStore store, FakeTimeProvider clock)
    {
        var (workspace, session) = await NewSessionAsync(store);
        await store.Sessions.AddPeersAsync(workspace, session, Members(Alice, Bob, Carol), Ct);
        return new World(store, clock, workspace, session);
    }

    protected static DreamRequest Omni(World w, DreamTrigger trigger = DreamTrigger.Manual, string? session = null) =>
        new(w.Name, DreamType.Omni, Alice, Bob, false, session, trigger);

    protected static DreamRequest Refresh(World w, DreamTrigger trigger) => new(w.Name, DreamType.CardRefresh, Alice, Bob, false, null, trigger);

    protected static async Task<WorkLease> BeginAsync(World w, DreamRequest request)
    {
        (await w.Store.Dreams.ScheduleAsync(request, w.Clock.GetUtcNow(), Ct)).ShouldBe(DreamScheduleResult.Scheduled);
        var lease = (await AcquireAsync(w.Store, WorkTaskType.Dream)).ShouldNotBeNull();
        (await w.Store.Dreams.BeginAsync(lease, Gates, Ct)).Ended.ShouldBeNull();
        return lease;
    }

    protected static Task<DreamCommitResult> CommitAsync(World w, WorkLease lease, DreamCommit commit) =>
        w.Store.Dreams.CommitAsync(lease, Omni(w), commit, Ct);

    /// <summary>A whole omni dream of one commit.</summary>
    protected static async Task DreamAsync(World w, DreamCommit commit) => await CommitAsync(w, await BeginAsync(w, Omni(w)), commit);

    /// <summary>A completing commit that changes nothing.</summary>
    protected static DreamCommit Finish() => new([], [], null, null, DreamPhase.Induction, [], Complete: true) { HistoryRetention = Retention };

    protected static DreamCommit Step(IReadOnlyList<NewConclusion>? created = null, IReadOnlyList<DreamTombstone>? tombstones = null) =>
        new(created ?? [], tombstones ?? [], null, null, DreamPhase.Deduction, [], Complete: false) { HistoryRetention = Retention };

    /// <summary>A completing commit that writes the card, each entry citing one conclusion or none.</summary>
    protected static DreamCommit Card(DateTimeOffset? expected, params (string Text, string? Source)[] entries)
    {
        var sources = entries.Where(entry => entry.Source is not null)
            .ToDictionary(entry => entry.Text, entry => (IReadOnlyList<string>)[entry.Source!], StringComparer.Ordinal);
        return Finish() with
        {
            CardEntries = [.. entries.Select(entry => entry.Text)],
            ExpectedCardUpdatedAt = expected,
            CardEntrySources = sources,
            CardSourceIds = [.. sources.Values.SelectMany(ids => ids).Distinct(StringComparer.Ordinal)],
        };
    }

    protected static DreamTombstone Outdated(string id, string replacedBy, string content) =>
        new(id, replacedBy, content) { Reason = DreamDeleteCause.Outdated };

    protected static NewConclusion Inferred(string content, params string[] sources) =>
        new(Alice, Bob, null, ConclusionLevel.Deductive, content, null, sources, null);

    protected static DreamRunCreation Creation(string id) => new(id, Alice, Bob);

    /// <summary>Stores a conclusion about bob, an explicit one in the world's session, and returns its id.</summary>
    protected static Task<string> TellAsync(
        World w, string content, ConclusionLevel level = ConclusionLevel.Explicit, string observer = Alice, params string[] sources) =>
        TellAsync(w, content, level == ConclusionLevel.Explicit ? w.Session : null, level, observer, sources);

    protected static async Task<string> TellAsync(
        World w,
        string content,
        string? session,
        ConclusionLevel level = ConclusionLevel.Explicit,
        string observer = Alice,
        params string[] sources) =>
        (await w.Store.Conclusions.InsertAsync(w.Name, [new NewConclusion(observer, Bob, session, level, content, null, sources, null)], Ct))
        .Single().PublicId;

    /// <summary>Tombstones the conclusion, or deletes the world's session, which removes it from storage.</summary>
    protected static async Task RemoveAsync(World w, string id, bool purged)
    {
        if (!purged)
        {
            await w.Store.Conclusions.TombstoneAsync(w.Name, id, Ct);
            return;
        }

        await w.Store.Deletion.BeginDeleteSessionAsync(w.Name, w.Session, Ct);
        var job = (await AcquireAsync(w.Store, WorkTaskType.Deletion)).ShouldNotBeNull();
        var target = DeletionTarget.Session(w.Name, w.Session);
        while (await w.Store.Deletion.PurgeBatchAsync(job, target, 500, Ct))
        {
        }
    }

    protected static async Task<IReadOnlyList<ConclusionRecord>> LiveAsync(World w) =>
        (await w.Store.Conclusions.ListAsync(w.Name, null, ConclusionOrder.CreatedAt, new PageRequest(), Ct)).Items;

    protected static async Task<string> IdOfAsync(World w, string content) => (await LiveAsync(w)).Single(c => c.Content == content).PublicId;

    protected static async Task<PeerCardRecord> CardAsync(World w) =>
        (await w.Store.PeerCards.GetAsync(w.Name, Alice, Bob, Ct)).ShouldNotBeNull();

    protected static Task<PeerCardRecord> SetCardAsync(World w, params string[] entries) =>
        w.Store.PeerCards.SetAsync(w.Name, Alice, Bob, entries, PeerCardAuthor.Api, Ct);

    protected static async Task<IReadOnlyList<DreamRunRecord>> RunsAsync(World w) =>
        (await w.Store.Dreams.ListRunsAsync(w.Name, Alice, Bob, new PageRequest(), Ct)).Items;

    protected static async Task<DreamRunRecord> OnlyRunAsync(World w) => (await RunsAsync(w)).ShouldHaveSingleItem();

    protected static async Task<DreamRunDetail> DetailAsync(World w, DreamRunRecord run) =>
        (await w.Store.Dreams.GetRunAsync(w.Name, run.Id, Ct)).ShouldNotBeNull();

    /// <summary>The run changed the card, says when, and holds none of its text.</summary>
    protected static async Task ShouldKeepNoCardAsync(World w, DreamRunRecord run) =>
        run.Card.ShouldBe(new DreamCardHistory(null, null, (await CardAsync(w)).UpdatedAt));

    /// <summary>A snapshot as <c>entry=id id</c>, in card order.</summary>
    protected static string Text(DreamCardSnapshot? snapshot)
    {
        var card = snapshot.ShouldNotBeNull();
        return string.Join('|', card.Entries.Select(entry => $"{entry}={string.Join(' ', card.EntrySources.GetValueOrDefault(entry) ?? [])}"));
    }

    protected sealed record World(IMemoryStore Store, FakeTimeProvider Clock, string Name, string Session);
}
