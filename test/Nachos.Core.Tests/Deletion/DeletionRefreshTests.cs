using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Core.Configuration;
using Nachos.Core.Deletion;
using Nachos.Core.Memory;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Core.Tests.Deletion;

/// <summary>
/// The conclusion cascade and the delayed <c>card_refresh</c> that deletion enqueues (D11, D28), through the public Core
/// entry points over the in-memory store. The behaviour is the store's; these pin that the entry points reach it.
/// </summary>
public sealed class DeletionRefreshTests
{
    private const string Workspace = "W";
    private const string Session = "S";
    private const string Elsewhere = "S2";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));

    private readonly InMemoryMemoryStore _store;

    public DeletionRefreshTests() => _store = new InMemoryMemoryStore(_clock);

    [Fact]
    public async Task SessionDeletionEnqueuesRefreshForAffectedPairs()
    {
        var graph = await SeedAsync();
        await _store.Deletion.BeginDeleteSessionAsync(Workspace, Session, Ct);

        await DeleteSessionAsync();

        // The session's conclusion is gone, and its dependents in two collections fell with it, to a fixpoint.
        (await _store.Conclusions.GetAsync(Workspace, graph.Stated.PublicId, Ct)).ShouldBeNull();
        (await _store.Conclusions.GetAsync(Workspace, graph.Dependent.PublicId, Ct)).ShouldBeNull();
        (await _store.Conclusions.GetAsync(Workspace, graph.Transitive.PublicId, Ct)).ShouldBeNull();
        (await _store.Conclusions.GetAsync(Workspace, graph.Independent.PublicId, Ct)).ShouldNotBeNull();
        RefreshUnits().ShouldBe([Unit("alice", "bob"), Unit("carol", "bob")], ignoreOrder: true);
        var item = _store.ReadDreamItems().First(row => row.WorkUnitKey == Unit("alice", "bob"));
        item.SessionName.ShouldBeNull("a deletion refresh is unscoped");
        var payload = System.Text.Json.Nodes.JsonNode.Parse(item.Payload)!.AsObject();
        ((string?)payload["trigger"]).ShouldBe("deletion");
        ((bool?)payload["rebuild"]).ShouldBe(false);
    }

    [Fact]
    public async Task DirectConclusionDeletionCascadesAndEnqueuesRefresh()
    {
        var graph = await SeedAsync();

        await new ConclusionService(_store).DeleteAsync(Workspace, graph.Stated.PublicId, Ct);

        (await _store.Conclusions.GetAsync(Workspace, graph.Stated.PublicId, Ct)).ShouldBeNull();
        (await _store.Conclusions.GetAsync(Workspace, graph.Dependent.PublicId, Ct)).ShouldBeNull();
        (await _store.Conclusions.GetAsync(Workspace, graph.Transitive.PublicId, Ct)).ShouldBeNull();
        (await _store.Conclusions.GetAsync(Workspace, graph.Independent.PublicId, Ct)).ShouldNotBeNull();
        RefreshUnits().ShouldBe([Unit("alice", "bob"), Unit("carol", "bob")], ignoreOrder: true);
    }

    [Fact]
    public async Task RefreshIsDelayedByTheFixedDefault()
    {
        var graph = await SeedAsync();
        var deletedAt = _clock.GetUtcNow();

        await new ConclusionService(_store).DeleteAsync(Workspace, graph.Stated.PublicId, Ct);

        var items = _store.ReadDreamItems();
        items.ShouldNotBeEmpty();
        items.ShouldAllBe(row => row.AvailableAt == deletedAt + DreamDefaults.DeletionRefreshDelay);
        DreamDefaults.DeletionRefreshDelay.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task UnaffectedPairsGetNoRefresh()
    {
        await SeedAsync();
        await _store.Deletion.BeginDeleteSessionAsync(Workspace, Session, Ct);

        await DeleteSessionAsync();

        var units = RefreshUnits();
        units.ShouldNotContain(Unit("dave", "bob"), "its conclusions cite nothing of the deleted session");
        units.ShouldNotContain(Unit("alice", "carol"), "its conclusion belongs to another session");
        units.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SessionDeletionLeavesTheRefreshItemPending()
    {
        await SeedAsync();
        await _store.Deletion.BeginDeleteSessionAsync(Workspace, Session, Ct);

        await DeleteSessionAsync();

        var items = _store.ReadDreamItems();
        items.Count.ShouldBe(2);
        items.ShouldAllBe(row => row.Status == 0 && row.Error == null, "the refresh waits for the dream handler");
        var totals = (await _store.WorkQueue.GetStatusAsync(Workspace, null, null, null, Ct)).Totals;
        totals.Pending.ShouldBe(2);
        totals.InProgress.ShouldBe(0);
        totals.Completed.ShouldBe(1, "only the deletion job itself");
    }

    [Fact]
    public async Task DirectDeletionSurfacesStoreFailuresUnchanged()
    {
        var graph = await SeedAsync();
        // D-23: the store's contention and an application-lock failure are not translated here; HTTP mapping belongs to
        // the API (Task 11). The contention surrogate is transient, as SQL's DreamEnqueueContentionException is; the
        // application-lock failure is not. Both must surface as the same instance, so neither a transient-only
        // translation nor a blanket one can pass.
        Exception[] failures =
        [
            new TimeoutException("the store lock timed out"),
            new InvalidOperationException("the application lock was not granted"),
        ];
        var contention = failures[0];
        var lockFailure = failures[1];
        var classifier = new FailingTombstoneStore(_store, contention);
        classifier.IsTransientFailure(contention).ShouldBeTrue("the surrogate stands in for the transient contention failure");
        classifier.IsTransientFailure(lockFailure).ShouldBeFalse("the application-lock failure is not transient");

        foreach (var failure in failures)
        {
            var service = new ConclusionService(new FailingTombstoneStore(_store, failure));

            var thrown = await Should.ThrowAsync<Exception>(() => service.DeleteAsync(Workspace, graph.Stated.PublicId, Ct));

            thrown.ShouldBeSameAs(failure);
        }

        (await _store.Conclusions.GetAsync(Workspace, graph.Stated.PublicId, Ct)).ShouldNotBeNull();
    }

    private async Task DeleteSessionAsync()
    {
        var lease = await _store.WorkQueue.TryAcquireAsync(
            "worker", new Dictionary<WorkTaskType, WorkBatchPolicy> { [WorkTaskType.Deletion] = WorkBatchPolicy.Immediate }, Lease, Ct);
        var handler = new DeletionService(
            _store,
            Options.Create(new NachosOptions { Deriver = { LeaseDuration = Lease } }),
            Options.Create(new DeletionOptions { BatchSize = 2 }),
            NullLogger<DeletionService>.Instance);

        await handler.HandleAsync(lease.ShouldNotBeNull(), Ct);
    }

    /// <summary>The work units of every pending or stored card refresh, in id order.</summary>
    private List<string> RefreshUnits() =>
        [.. _store.ReadDreamItems().Select(row => row.WorkUnitKey).Where(key => key.StartsWith("dream:card_refresh:", StringComparison.Ordinal))];

    private static string Unit(string observer, string observed) =>
        WorkUnitKeys.Dream(DreamType.CardRefresh, Workspace, observer, observed);

    /// <summary>
    /// A session conclusion (alice, bob); a dependent of it in the same collection and a dependent of that in (carol, bob);
    /// an independent pair (dave, bob) with its own derived conclusion; an unrelated session's conclusion (alice, carol).
    /// </summary>
    private async Task<Graph> SeedAsync()
    {
        await _store.Workspaces.GetOrCreateAsync(Workspace, null, null, Ct);
        var members = new Dictionary<string, SessionPeerConfig>
        {
            ["alice"] = new(ObserveOthers: true),
            ["bob"] = new(),
            ["carol"] = new(ObserveOthers: true),
            ["dave"] = new(ObserveOthers: true),
        };
        await _store.Sessions.GetOrCreateAsync(Workspace, Session, null, null, members, Ct);
        await _store.Sessions.GetOrCreateAsync(Workspace, Elsewhere, null, null, members, Ct);

        var stated = await InsertAsync(Explicit("alice", "bob", Session, "bob likes tea"));
        var dependent = await InsertAsync(Derived("alice", "bob", "bob enjoys hot drinks", stated.PublicId));
        var transitive = await InsertAsync(Derived("carol", "bob", "bob has calm tastes", dependent.PublicId));
        var kept = await InsertAsync(Explicit("dave", "bob", Elsewhere, "bob likes jazz"));
        var independent = await InsertAsync(Derived("dave", "bob", "bob enjoys music", kept.PublicId));
        await InsertAsync(Explicit("alice", "carol", Elsewhere, "carol likes chess"));
        return new Graph(stated, dependent, transitive, independent);
    }

    private async Task<ConclusionRecord> InsertAsync(NewConclusion conclusion) =>
        (await _store.Conclusions.InsertAsync(Workspace, [conclusion], Ct)).Single();

    private static NewConclusion Explicit(string observer, string observed, string? session, string content) =>
        new(observer, observed, session, ConclusionLevel.Explicit, content, null, [], null);

    private static NewConclusion Derived(string observer, string observed, string content, params string[] sources) =>
        new(observer, observed, null, ConclusionLevel.Deductive, content, null, sources, null);

    private sealed record Graph(
        ConclusionRecord Stated, ConclusionRecord Dependent, ConclusionRecord Transitive, ConclusionRecord Independent);

    /// <summary>A store whose conclusion store throws <paramref name="failure"/> from <see cref="IConclusionStore.TombstoneAsync"/>.</summary>
    private sealed class FailingTombstoneStore(IMemoryStore inner, Exception failure) : IMemoryStore, IConclusionStore
    {
        public IWorkspaceStore Workspaces => inner.Workspaces;
        public IPeerStore Peers => inner.Peers;
        public ISessionStore Sessions => inner.Sessions;

        public IScopeStore Scopes => inner.Scopes;
        public IMessageStore Messages => inner.Messages;
        public IGrantStore Grants => inner.Grants;
        public IIdempotencyStore Idempotency => inner.Idempotency;
        public IConclusionStore Conclusions => this;
        public IPeerCardStore PeerCards => inner.PeerCards;
        public IWorkQueue WorkQueue => inner.WorkQueue;
        public IEmbeddingStore Embeddings => inner.Embeddings;
        public ISummaryStore Summaries => inner.Summaries;
        public IMessageSearch Search => inner.Search;
        public IDeletionStore Deletion => inner.Deletion;
        public IDreamStore Dreams => inner.Dreams;

        // The injected TimeoutException stands in for SQL's transient DreamEnqueueContentionException; the InMemory store
        // classifies nothing as transient, so the double must, or a transient-only translation would go unnoticed.
        public bool IsTransientFailure(Exception exception) =>
            exception is TimeoutException || (exception is not InvalidOperationException && inner.IsTransientFailure(exception));

        public bool IsUnavailableFailure(Exception exception) => inner.IsUnavailableFailure(exception);

        public Task TombstoneAsync(string workspaceName, string publicId, CancellationToken ct) => Task.FromException(failure);

        public Task<CollectionRecord?> GetCollectionAsync(
            string workspaceName, string observerName, string observedName, CancellationToken ct) =>
            inner.Conclusions.GetCollectionAsync(workspaceName, observerName, observedName, ct);

        public Task<ConclusionRecord?> FindExactAsync(
            string workspaceName,
            string observerName,
            string observedName,
            ConclusionLevel level,
            string content,
            string? restrictToSession,
            CancellationToken ct) =>
            inner.Conclusions.FindExactAsync(workspaceName, observerName, observedName, level, content, restrictToSession, ct);

        public Task<ConclusionMatch?> FindNearestAsync(
            string workspaceName,
            string observerName,
            string observedName,
            ConclusionLevel level,
            ReadOnlyMemory<float> vector,
            double maxDistance,
            string? restrictToSession,
            CancellationToken ct) =>
            inner.Conclusions.FindNearestAsync(
                workspaceName, observerName, observedName, level, vector, maxDistance, restrictToSession, ct);

        public Task<Page<ConclusionRecord>> ListAsync(
            string workspaceName, FilterNode? filter, ConclusionOrder order, PageRequest page, CancellationToken ct) =>
            inner.Conclusions.ListAsync(workspaceName, filter, order, page, ct);

        public Task<IReadOnlyList<ConclusionMatch>> QueryAsync(
            string workspaceName,
            ReadOnlyMemory<float> vector,
            int topK,
            double? maxDistance,
            FilterNode? filter,
            CancellationToken ct) =>
            inner.Conclusions.QueryAsync(workspaceName, vector, topK, maxDistance, filter, ct);

        public Task<ConclusionRecord?> GetAsync(string workspaceName, string publicId, CancellationToken ct) =>
            inner.Conclusions.GetAsync(workspaceName, publicId, ct);

        public Task CommitDerivationAsync(WorkLease lease, DerivationChanges changes, CancellationToken ct) =>
            inner.Conclusions.CommitDerivationAsync(lease, changes, ct);

        public Task<IReadOnlyList<ConclusionRecord>> InsertAsync(
            string workspaceName, IReadOnlyList<NewConclusion> conclusions, CancellationToken ct) =>
            inner.Conclusions.InsertAsync(workspaceName, conclusions, ct);

        public Task<IReadOnlyList<ConclusionRecord>> ListDerivedFromAsync(
            string workspaceName,
            string observerName,
            string observedName,
            IReadOnlyList<string> sourcePublicIds,
            int limit,
            CancellationToken ct) =>
            inner.Conclusions.ListDerivedFromAsync(workspaceName, observerName, observedName, sourcePublicIds, limit, ct);

        public Task<int> PurgeTombstonesAsync(TimeSpan retention, CancellationToken ct) =>
            inner.Conclusions.PurgeTombstonesAsync(retention, ct);
    }
}
