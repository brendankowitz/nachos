using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Abstractions.Work;
using Nachos.Api.Auth;
using Nachos.DataLayer.InMemory;
using Nachos.Api.Tests.Auth;
using Nachos.Core.Llm;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary>
/// <c>POST W/schedule_dream</c> (plan Task 11): a manual dream is accepted with 204 and no body, whether it was queued,
/// promoted an unstarted item or absorbed by an item that already covers it (D4, D29). The worker loops are off, so the
/// queued items stay observable; <see cref="Drain"/> leases and completes them to read what was queued.
/// </summary>
public sealed class ScheduleDreamEndpointTests : MemoryApiTest
{
    private const string Url = W + "/schedule_dream";
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<WorkTaskType, WorkBatchPolicy> Dreams = new() { [WorkTaskType.Dream] = WorkBatchPolicy.Immediate };
    private WebApplicationFactory<Program>? _host;
    private FakeTimeProvider? _serviceClock;
    private InMemoryMemoryStore? _ownStore;

    // The base class builds its own derived host; this test needs that host's store, so it keeps a handle to it.
    // A test that sets _serviceClock and _ownStore before its first request gets a host whose registered TimeProvider
    // and whose store run on different clocks.
    protected override HttpClient CreateClient()
    {
        _host = Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new DeterministicEmbeddingGenerator());
            if (_serviceClock is not null)
            {
                services.AddSingleton<TimeProvider>(_serviceClock);
                services.AddSingleton<IMemoryStore>(_ownStore!);
            }
        }));
        return _host.CreateClient();
    }

    /// <summary>Both the registered clock and the store's run on the returned fake clock, starting at a fixed instant.</summary>
    private FakeTimeProvider UseOneClock()
    {
        var start = new DateTimeOffset(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);
        return UseClocks(start, start, shared: true);
    }

    /// <summary>The registered <see cref="TimeProvider"/> and the store run on separate fake clocks; returns the store's.</summary>
    private FakeTimeProvider UseClocks(DateTimeOffset serviceNow, DateTimeOffset storeNow, bool shared = false)
    {
        _serviceClock = new FakeTimeProvider(serviceNow);
        var storeClock = shared ? _serviceClock : new FakeTimeProvider(storeNow);
        _ownStore = new InMemoryMemoryStore(storeClock);
        return storeClock;
    }

    private IMemoryStore Store
    {
        get
        {
            _ = Client;
            return _ownStore ?? _host!.Services.GetRequiredService<IMemoryStore>();
        }
    }

    /// <summary>Leases and completes every due dream item until none is left, returning them in the order they were claimed.</summary>
    private async Task<WorkItemRecord[]> Drain()
    {
        List<WorkItemRecord> items = [];
        while (await Store.WorkQueue.TryAcquireAsync("test-drain", Dreams, Lease, CancellationToken.None) is { } lease)
        {
            items.AddRange(lease.Items);
            await Store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, CancellationToken.None);
        }
        return [.. items];
    }

    private Task<DreamScheduleResult> Seed(DreamType type, DreamTrigger trigger, DateTimeOffset availableAt, string observer = "alice",
        string observed = "alice") =>
        Store.Dreams.ScheduleAsync(new DreamRequest("w", type, observer, observed, false, null, trigger), availableAt, CancellationToken.None);

    private static string Trigger(WorkItemRecord item) => (string)item.Payload["trigger"]!;

    private static void Conflict(JsonElement body, string detail)
    {
        Problem(body, 409, JsonValueKind.String);
        body.GetProperty("detail").GetString().ShouldBe(detail);
    }

    [Fact]
    public async Task OmniReturns204AndEnqueuesOneItem()
    {
        await SeedPeers();

        await Post(Url, """{"dream_type":"omni","observer":"alice","observed":"bob"}""", 204);

        var item = (await Drain()).ShouldHaveSingleItem();
        item.WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.Omni, "w", "alice", "bob"));
        Trigger(item).ShouldBe("manual");
        ((bool)item.Payload["rebuild"]!).ShouldBeFalse();
        ((string?)item.Payload["session_id"]).ShouldBeNull();
    }

    [Fact]
    public async Task CardRefreshWithRebuildReturns204()
    {
        await SeedPeers();

        await Post(Url, """{"dream_type":"card_refresh","observer":"alice","observed":"bob","rebuild":true}""", 204);

        var item = (await Drain()).ShouldHaveSingleItem();
        item.WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.CardRefresh, "w", "alice", "bob"));
        Trigger(item).ShouldBe("manual");
        ((bool)item.Payload["rebuild"]!).ShouldBeTrue();
    }

    [Fact]
    public async Task SessionScopedDreamCarriesItsSession()
    {
        await SeedPeers();

        await Post(Url, """{"dream_type":"omni","observer":"alice","session_id":"s"}""", 204);

        var item = (await Drain()).ShouldHaveSingleItem();
        item.SessionName.ShouldBe("s");
        ((string?)item.Payload["session_id"]).ShouldBe("s");
    }

    [Fact]
    public async Task RebuildOnOmniIs422()
    {
        await SeedPeers();

        Problem(await Post(Url, """{"dream_type":"omni","observer":"alice","rebuild":true}""", 422), 422, JsonValueKind.String);

        (await Drain()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"dream_type":"omni","observer":null}""", "observer")]
    [InlineData("""{"observer":"alice"}""", "dream_type")]
    [InlineData("""{"dream_type":null,"observer":"alice"}""", "dream_type")]
    public async Task MissingRequiredFieldIs422(string body, string field)
    {
        await SeedPeers();

        Location(await Post(Url, body, 422), "body", field);

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task MissingObserverIs422()
    {
        await SeedPeers();

        Location(await Post(Url, """{"dream_type":"omni"}""", 422), "body", "observer");
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("Omni")]
    [InlineData("")]
    public async Task UnknownDreamTypeIs422(string type)
    {
        await SeedPeers();

        Location(await Post(Url, $$"""{"dream_type":"{{type}}","observer":"alice"}""", 422), "body", "dream_type");

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task WrongRebuildTypeIs422()
    {
        await SeedPeers();

        Location(await Post(Url, """{"dream_type":"card_refresh","observer":"alice","rebuild":"yes"}""", 422), "body", "rebuild");
    }

    [Fact]
    public async Task InvalidIdIs422()
    {
        await SeedPeers();

        Problem(await Post(Url, """{"dream_type":"omni","observer":"not valid"}""", 422), 422, JsonValueKind.String);
        Problem(await Post(Url, """{"dream_type":"omni","observer":"alice","observed":"not valid"}""", 422), 422, JsonValueKind.String);
        Problem(await Post(Url, """{"dream_type":"omni","observer":"alice","session_id":"not valid"}""", 422), 422, JsonValueKind.String);

        (await Drain()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"dream_type":"omni","observer":"nobody"}""")]
    [InlineData("""{"dream_type":"omni","observer":"alice","observed":"nobody"}""")]
    public async Task UnknownPeerIs404(string body)
    {
        await SeedPeers();

        Problem(await Post(Url, body, 404), 404, JsonValueKind.String);

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task UnknownWorkspaceIs404()
    {
        Problem(await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 404), 404, JsonValueKind.String);
    }

    [Fact]
    public async Task UnknownSessionIs404()
    {
        await SeedPeers();

        Problem(await Post(Url, """{"dream_type":"omni","observer":"alice","session_id":"missing"}""", 404), 404, JsonValueKind.String);

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ObservedDefaultsToObserver()
    {
        await SeedPeers();

        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);
        await Post(Url, """{"dream_type":"card_refresh","observer":"bob","observed":null}""", 204);

        (await Drain()).Select(item => item.WorkUnitKey).ShouldBe(
        [
            WorkUnitKeys.Dream(DreamType.Omni, "w", "alice", "alice"),
            WorkUnitKeys.Dream(DreamType.CardRefresh, "w", "bob", "bob"),
        ]);
    }

    [Fact]
    public async Task RepeatedRequestIsADeduplicatedNoOp204()
    {
        await SeedPeers();

        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);
        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);

        (await Drain()).ShouldHaveSingleItem().WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.Omni, "w", "alice", "alice"));
    }

    [Fact]
    public async Task ManualRequestPromotesAnIdleItemAndReturns204()
    {
        await SeedPeers();
        (await Seed(DreamType.Omni, DreamTrigger.Idle, DateTimeOffset.UtcNow.AddHours(1))).ShouldBe(DreamScheduleResult.Scheduled);
        (await Drain()).ShouldBeEmpty("the idle item is not due yet");

        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);

        var item = (await Drain()).ShouldHaveSingleItem();
        Trigger(item).ShouldBe("manual");
    }

    [Fact]
    public async Task ManualRequestOntoAStartedItemIs204NoOp()
    {
        await SeedPeers();
        (await Seed(DreamType.Omni, DreamTrigger.Manual, DateTimeOffset.UtcNow)).ShouldBe(DreamScheduleResult.Scheduled);
        var lease = (await Store.WorkQueue.TryAcquireAsync("worker", Dreams, Lease, CancellationToken.None)).ShouldNotBeNull();
        (await Store.Dreams.BeginAsync(lease, new DreamGateThresholds(2, TimeSpan.FromHours(1), TimeSpan.FromHours(8)),
            CancellationToken.None)).Ended.ShouldBeNull();

        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);

        // Completing the started item must leave nothing behind: the request enqueued no second item.
        await Store.Dreams.CancelAsync(lease, DreamCancelReason.Disabled, CancellationToken.None);
        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScopedRebuildOntoUnscopedPendingDeletionRefreshIs204NoOp()
    {
        // A not-yet-due item, so that promoting, narrowing or replacing it would show: the guard is only proven if the
        // request leaves the item exactly as it was, due time included.
        var clock = UseOneClock();
        await SeedPeers();
        var due = clock.GetUtcNow().AddHours(1);
        (await Seed(DreamType.CardRefresh, DreamTrigger.Deletion, due)).ShouldBe(DreamScheduleResult.Scheduled);

        await Post(Url, """{"dream_type":"card_refresh","observer":"alice","rebuild":true,"session_id":"s"}""", 204);

        // D29: the unscoped deletion refresh already covers the collection, so the request changes nothing.
        (await Drain()).ShouldBeEmpty("a manual request must not pull the pending deletion refresh forward");
        clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));
        (await Drain()).ShouldBeEmpty("the due time is still exactly the seeded one");
        clock.Advance(TimeSpan.FromTicks(1));
        var item = (await Drain()).ShouldHaveSingleItem();
        Trigger(item).ShouldBe("deletion");
        ((bool)item.Payload["rebuild"]!).ShouldBeFalse();
        ((string?)item.Payload["session_id"]).ShouldBeNull();
        item.SessionName.ShouldBeNull();
    }

    [Fact]
    public async Task AvailableAtComesFromTheRegisteredClock()
    {
        // The service stamps the item from the registered TimeProvider; the store judges "due" on its own, separate clock.
        var serviceNow = new DateTimeOffset(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var storeClock = UseClocks(serviceNow, serviceNow - TimeSpan.FromTicks(1));
        await SeedPeers();

        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);

        (await Drain()).ShouldBeEmpty("AvailableAt is the service clock's now, one tick ahead of the store's");
        storeClock.Advance(TimeSpan.FromTicks(1));
        (await Drain()).ShouldHaveSingleItem().WorkUnitKey.ShouldBe(WorkUnitKeys.Dream(DreamType.Omni, "w", "alice", "alice"));
    }

    private async Task AssertDisabledConfigurationIs422(string configuration)
    {
        await SeedPeers();
        await Send(HttpMethod.Put, W, configuration);

        Problem(await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 422), 422, JsonValueKind.String);

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public Task DisabledDreamConfigurationIs422() =>
        AssertDisabledConfigurationIs422("""{"configuration":{"dream":{"enabled":false}}}""");

    [Fact]
    public Task DisabledReasoningConfigurationIs422() =>
        AssertDisabledConfigurationIs422("""{"configuration":{"reasoning":{"enabled":false}}}""");

    /// <summary>
    /// D24 tie-break: when dreaming is disabled and the named peer is unknown too, the disabled configuration (422) wins
    /// over the store's not-found (404).
    /// </summary>
    [Theory]
    [InlineData("""{"dream_type":"omni","observer":"nobody"}""")]
    [InlineData("""{"dream_type":"omni","observer":"alice","observed":"nobody"}""")]
    public async Task DisabledDreamingWinsOverUnknownPeer_Is422(string body)
    {
        await SeedPeers();
        await Send(HttpMethod.Put, W, """{"configuration":{"dream":{"enabled":false}}}""");

        Problem(await Post(Url, body, 422), 422, JsonValueKind.String);

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScheduleDreamForDeletingWorkspaceIs409()
    {
        await SeedPeers();
        await Send(HttpMethod.Delete, S, status: 202);
        await Send(HttpMethod.Delete, W, status: 202);

        Conflict(await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 409), "workspace is being deleted");

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScheduleDreamForDeletingSessionIs409()
    {
        await SeedPeers();
        await Send(HttpMethod.Delete, S, status: 202);

        Conflict(await Post(Url, """{"dream_type":"omni","observer":"alice","session_id":"s"}""", 409), "session is being deleted");

        (await Drain()).ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteConclusionInDeletingWorkspaceIs409()
    {
        await SeedPeers();
        var id = (await Conclude("temporary"))[0].GetProperty("id").GetString()!;
        await Send(HttpMethod.Delete, S, status: 202);
        await Send(HttpMethod.Delete, W, status: 202);

        Conflict(await Send(HttpMethod.Delete, C + "/" + id, status: 409), "workspace is being deleted");
    }

    [Fact]
    public async Task RequiresWorkspaceWriteAccess()
    {
        using var host = new AuthHost();
        await host.Seed();
        const string body = """{"dream_type":"omni","observer":"p1"}""";
        const string path = "/v3/workspaces/A/schedule_dream";

        // The route has no peer_id, so a Peer requirement would reject a peer key exactly as Workspace does and no request
        // can tell the two apart; the requirement itself is pinned as well as its effect.
        RouteRequirements.For("POST", "/v3/workspaces/{workspace_id}/schedule_dream").ShouldBe(RouteAccess.Workspace);

        await host.Send("POST", path, body, AuthHost.Key("admin"), 204);
        await host.Send("POST", path, body, AuthHost.Key("workspace"), 204);
        foreach (var identity in new[] { "peer", "nonmember", "session", "wrong-session", "scoped-admin", "other" })
        {
            await host.Send("POST", path, body, AuthHost.Key(identity), 401);
        }
        await host.Send("POST", path, body, null, 401);
    }

    // ------------------------------------------------------------------------ guards: Task 11 changes none of these

    [Fact]
    public async Task PutCardStaysUnchecked()
    {
        await SeedPeers();
        var card = string.Join(',', Enumerable.Range(0, 41).Select(i => $"\"likes tea {i}\""));

        var body = await Send(HttpMethod.Put, Alice + "/card", $$"""{"peer_card":[{{card}}]}""");

        body.GetProperty("peer_card").GetArrayLength().ShouldBe(41);
        body.GetProperty("peer_card")[0].GetString().ShouldBe("likes tea 0");
    }

    [Fact]
    public async Task DreamsListAndRunStay501()
    {
        await SeedPeers();

        Problem(await Post(W + "/dreams/list", "{}", 501), 501, JsonValueKind.String);
        Problem(await Send(HttpMethod.Get, W + "/dreams/run1", status: 501), 501, JsonValueKind.String);
        Problem(await Post(W + "/chat", """{"query":"q"}""", 501), 501, JsonValueKind.String);
    }

    [Fact]
    public async Task JobsEndpointListsNoDreamItems()
    {
        await SeedPeers();
        await Post(Url, """{"dream_type":"omni","observer":"alice"}""", 204);
        (await Send(HttpMethod.Get, W + "/jobs")).GetProperty("items").GetArrayLength().ShouldBe(0);

        await Send(HttpMethod.Delete, S, status: 202);

        (await Send(HttpMethod.Get, W + "/jobs")).GetProperty("items").EnumerateArray()
            .Select(job => job.GetProperty("type").GetString()).ShouldBe(["deletion"]);
    }
}
