using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Shouldly;

namespace Nachos.Client.Tests;

/// <summary>
/// The retry boundary, exercised end to end through <see cref="NachosHttpClient"/> and <see cref="RetryHandler"/>
/// against an in-test fake server. Delays go through the injected seam and are recorded, never slept.
/// </summary>
public sealed class RetryBoundaryTests
{
    private const string MessagesTemplate = "/v3/workspaces/{workspace_id}/sessions/{session_id}/messages";

    private static readonly Uri Base = new("https://nachos.test/");

    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyList<MessageCreate> Batch =
    [
        new("hello", "alice", new JsonObject { ["k"] = "v" }),
        new("world", "bob"),
    ];

    private readonly FakeTimeProvider _time = new(Now);

    private readonly List<TimeSpan> _delays = [];

    [Fact]
    public async Task CommittedThenTransportFailure_RetriesWithKey_ExactlyOneBatch()
    {
        var server = new MessageServer(failAfterCommitOnAttempt: 1);
        var stub = new StubHandler(server.Handle);

        var messages = await Client(Retry(stub)).CreateMessagesAsync("w1", "s1", Batch);

        stub.Requests.Count.ShouldBe(2);
        server.Batches.ShouldBe(1);
        var keys = stub.Requests.Select(r => r.IdempotencyKey).ToArray();
        keys.ShouldAllBe(k => IsGuid(k));
        keys.Distinct().Count().ShouldBe(1);
        messages.Select(m => m.Content).ShouldBe(["hello", "world"]);
        messages.Select(m => m.Id).ShouldBe(["b1-0", "b1-1"]);
    }

    [Fact]
    public async Task WithoutKey_NoReplay()
    {
        var server = new MessageServer(failAfterCommitOnAttempt: 1);
        var stub = new StubHandler(server.Handle);
        var pipeline = new StripIdempotencyKey { InnerHandler = Retry(stub) };

        await Should.ThrowAsync<HttpRequestException>(() => Client(pipeline).CreateMessagesAsync("w1", "s1", Batch));

        stub.Requests.Count.ShouldBe(1);
        stub.Requests[0].IdempotencyKey.ShouldBeNull();
        server.Batches.ShouldBe(1);
    }

    [Fact]
    public async Task Honors_RetryAfter_DeltaSeconds()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? WithRetryAfter(Error(HttpStatusCode.TooManyRequests), new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)))
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        var message = await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        message.Id.ShouldBe("m1");
        stub.Requests.Count.ShouldBe(2);
        _delays.ShouldBe([TimeSpan.FromSeconds(7)]);
    }

    [Fact]
    public async Task Honors_RetryAfter_HttpDate()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? WithRetryAfter(Error(HttpStatusCode.ServiceUnavailable), new RetryConditionHeaderValue(Now.AddSeconds(12)))
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        stub.Requests.Count.ShouldBe(2);
        _delays.ShouldBe([TimeSpan.FromSeconds(12)]);
    }

    [Fact]
    public async Task RetryAfter_HttpDateInThePast_RetriesWithoutWaiting()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? WithRetryAfter(Error(HttpStatusCode.TooManyRequests), new RetryConditionHeaderValue(Now.AddSeconds(-30)))
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        _delays.ShouldBe([TimeSpan.Zero]);
    }

    [Fact]
    public async Task RetryAfter_BeyondCap_SurfacesTheResponseWithoutRetrying()
    {
        var stub = new StubHandler((_, _) =>
            WithRetryAfter(Error(HttpStatusCode.TooManyRequests), new RetryConditionHeaderValue(TimeSpan.FromHours(1))));

        var ex = await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        ex.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task TransientStatus_ThenOk_Succeeds(HttpStatusCode first)
    {
        var stub = new StubHandler((_, attempt) => attempt == 1 ? Error(first) : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        var message = await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        message.Id.ShouldBe("m1");
        stub.Requests.Count.ShouldBe(2);
        _delays.ShouldBe([TimeSpan.FromMilliseconds(250)]);
    }

    [Fact]
    public async Task ThreeAttemptsMax_LastStatusSurfaces_WithExponentialJitteredBackoff()
    {
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));

        var ex = await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        ex.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        stub.Requests.Count.ShouldBe(RetryHandler.MaxAttempts);
        stub.Requests.Count.ShouldBe(3);
        _delays.ShouldBe([TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)]);
    }

    [Fact]
    public async Task FullJitter_ScalesTheExponentialCeiling()
    {
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));

        await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub, jitter: () => 0.0)).GetMessageAsync("w1", "s1", "m1"));
        _delays.ShouldBe([TimeSpan.Zero, TimeSpan.Zero]);

        _delays.Clear();
        await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub, jitter: () => 0.999)).GetMessageAsync("w1", "s1", "m1"));
        _delays[0].ShouldBeLessThan(TimeSpan.FromMilliseconds(500));
        _delays[1].ShouldBeLessThan(TimeSpan.FromSeconds(1));
        _delays[1].ShouldBeGreaterThan(_delays[0]);
    }

    [Fact]
    public async Task ThreeAttemptsMax_LastTransportFailureSurfaces()
    {
        // A connection failure is known-safe, so the last one surfaces (rebuilt without the host; see SecretRedaction),
        // keeping its error and its data.
        var stub = new StubHandler((_, attempt) =>
        {
            var failure = new HttpRequestException(HttpRequestError.ConnectionError, $"connection reset (nachos.test:443) on attempt {attempt}");
            failure.Data["attempt"] = attempt;
            throw failure;
        });

        var ex = await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        ex.HttpRequestError.ShouldBe(HttpRequestError.ConnectionError);
        ex.Message.ShouldBe(SecretRedaction.ConnectionMessage(HttpRequestError.ConnectionError, null));
        ex.Data["attempt"].ShouldBe(3);
        stub.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task UnwrappedIOException_FromTheInnerHandler_IsRetried()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? throw new IOException("connection reset (unwrapped)")
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        stub.Requests.Count.ShouldBe(2);
    }

    /// <summary>
    /// HttpContent wraps an <see cref="IOException"/> raised while its body is copied into an
    /// <see cref="HttpRequestException"/>, but one raised before the copy starts (computing the content length) surfaces
    /// raw. Such a read failure carries no <see cref="HttpRequestError"/> of its own, so the wrapped failure says
    /// <see cref="HttpRequestError.ResponseEnded"/>: the body was not delivered.
    /// </summary>
    [Fact]
    public async Task UnwrappedIOException_WhileBufferingTheBody_SurfacesAsResponseEnded_WithTheStatus()
    {
        var stub = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new LengthFailsContent() });

        var ex = await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        stub.Requests.Count.ShouldBe(RetryHandler.MaxAttempts);
        ex.HttpRequestError.ShouldBe(HttpRequestError.ResponseEnded);
        ex.StatusCode.ShouldBe(HttpStatusCode.OK);
        ex.Message.ShouldBe(SecretRedaction.CannedMessage(HttpRequestError.ResponseEnded));
        ex.InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task TimeoutStyleFailure_NotCallerCancellation_IsRetried()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? throw new TaskCanceledException("attempt timed out", new TimeoutException())
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        stub.Requests.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("GET", "/v3/workspaces/w1/webhooks/test", "/v3/workspaces/{workspace_id}/webhooks/test", false)]
    [InlineData("POST", "/v3/workspaces/w1/chat", "/v3/workspaces/{workspace_id}/chat", true)]
    [InlineData("POST", "/v3/workspaces/w1/peers/p1/chat", "/v3/workspaces/{workspace_id}/peers/{peer_id}/chat", true)]
    [InlineData("POST", "/v3/keys", "/v3/keys", false)]
    [InlineData("POST", "/v3/workspaces/w1/conclusions", "/v3/workspaces/{workspace_id}/conclusions", true)]
    [InlineData("POST", "/v3/workspaces/w1/schedule_dream", "/v3/workspaces/{workspace_id}/schedule_dream", false)]
    [InlineData("POST", "/v3/workspaces/w1/schedule_dream", "/v3/workspaces/{workspace_id}/schedule_dream", true)]
    public async Task NeverRetryableRoute_IsSentOnce(string method, string path, string template, bool withKey)
    {
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(Retry(stub));
        using var request = Raw(new HttpMethod(method), path, template);
        if (withKey)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        using var response = await http.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CreateConclusions_SendsNoKey_AndIsNotRetried()
    {
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));

        await Should.ThrowAsync<Exception>(() => Client(Retry(stub)).CreateConclusionsAsync("w1", [new ConclusionCreate("c", "alice", "bob")]));

        stub.Requests.Count.ShouldBe(1);
        stub.Requests[0].IdempotencyKey.ShouldBeNull();
    }

    [Fact]
    public async Task ScheduleDream_SendsNoKey_AndIsNotRetried()
    {
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));

        await Should.ThrowAsync<Exception>(() => Client(Retry(stub)).ScheduleDreamAsync("w1", Nachos.Abstractions.Domain.DreamType.Omni, "alice"));

        stub.Requests.Count.ShouldBe(1);
        stub.Requests[0].IdempotencyKey.ShouldBeNull();
    }

    public static TheoryData<string> MemoryReads() => [.. MemoryReadCalls.Keys];

    private static readonly Dictionary<string, (Func<INachosClient, Task> Call, string Response)> MemoryReadCalls = new()
    {
        ["list"] = (c => c.ListConclusionsAsync("w1", null, new PageRequest()), """{"items":[],"total":0,"page":1,"size":50,"pages":0}"""),
        ["query"] = (c => c.QueryConclusionsAsync("w1", new ConclusionQuery("q")), "[]"),
        ["get"] = (c => c.GetConclusionAsync("w1", "c1"), ConclusionJson),
        ["delete"] = (c => c.DeleteConclusionAsync("w1", "c1"), "{}"),
        ["card"] = (c => c.GetPeerCardAsync("w1", "alice"), """{"peer_card":null}"""),
        ["set card"] = (c => c.SetPeerCardAsync("w1", "alice", ["x"]), """{"peer_card":["x"]}"""),
        ["representation"] = (c => c.GetRepresentationAsync("w1", "alice", new PeerRepresentationGet()), """{"representation":""}"""),
        ["context"] = (c => c.GetPeerContextAsync("w1", "alice", new PeerContextQuery()), """{"peer_id":"alice","target_id":"alice","representation":null,"peer_card":null}"""),
        ["queue"] = (c => c.GetQueueStatusAsync("w1"), """{"total_work_units":0,"completed_work_units":0,"in_progress_work_units":0,"pending_work_units":0,"sessions":{}}"""),
        ["workspace search"] = (c => c.SearchWorkspaceAsync("w1", new WorkspaceMessageSearchOptions("q")), "[]"),
        ["session search"] = (c => c.SearchSessionAsync("w1", "s1", new MessageSearchOptions("q")), "[]"),
        ["peer search"] = (c => c.SearchPeerAsync("w1", "alice", new MessageSearchOptions("q")), "[]"),
        ["session context"] = (c => c.GetSessionContextAsync("w1", "s1", new SessionContextQuery()), """{"id":"s1","messages":[]}"""),
        ["summaries"] = (c => c.GetSessionSummariesAsync("w1", "s1"), """{"id":"s1"}"""),
        ["jobs"] = (c => c.ListJobsAsync("w1", new PageRequest()), """{"items":[],"total":0,"page":1,"size":50,"pages":0}"""),
        // A repeated delete accepts the same job, so a replay is safe.
        ["delete session"] = (c => c.DeleteSessionAsync("w1", "s1"), ""),
        ["delete workspace"] = (c => c.DeleteWorkspaceAsync("w1"), ""),
    };

    private const string ConclusionJson =
        """{"id":"c1","content":"c","observer_id":"alice","observed_id":"bob","session_id":null,"level":"explicit","times_derived":1,"source_ids":[],"created_at":"2026-10-08T12:00:00Z"}""";

    [Theory]
    [MemberData(nameof(MemoryReads))]
    public async Task MemoryReadsAndIdempotentWrites_AreRetried(string operation)
    {
        var (call, response) = MemoryReadCalls[operation];
        var stub = new StubHandler((_, attempt) => attempt == 1 ? Error(HttpStatusCode.ServiceUnavailable) : StubHandler.Json(HttpStatusCode.OK, response));

        await call(Client(Retry(stub)));

        stub.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RequestWithoutRouteTemplate_IsSentOnce()
    {
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(Retry(stub));
        using var request = Raw(HttpMethod.Get, "/v3/workspaces/w1/sessions/s1/messages/m1", template: null);

        using var response = await http.SendAsync(request);

        stub.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData((HttpStatusCode)425)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task NonTransientStatus_IsNotRetried(HttpStatusCode status)
    {
        var stub = new StubHandler((_, _) => Error(status));

        await Should.ThrowAsync<Exception>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RequestBody_AndKey_AreIdenticalOnEveryAttempt()
    {
        var stub = new StubHandler((r, attempt) => attempt < 3
            ? Error(HttpStatusCode.ServiceUnavailable)
            : StubHandler.Json(HttpStatusCode.Created, "[]"));

        await Client(Retry(stub)).CreateMessagesAsync("w1", "s1", Batch);

        stub.Requests.Count.ShouldBe(3);
        stub.Requests.Select(r => r.Body).Distinct().Count().ShouldBe(1);
        stub.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(1);
        stub.Requests.ShouldAllBe(r => r.ContentTypeHeader == "application/json; charset=utf-8");
        JsonNode.DeepEquals(
            JsonNode.Parse(stub.Requests[0].Body!),
            JsonNode.Parse("""{"messages":[{"content":"hello","peer_id":"alice","metadata":{"k":"v"}},{"content":"world","peer_id":"bob"}]}"""))
            .ShouldBeTrue(stub.Requests[0].Body);
    }

    [Fact]
    public async Task CommittedThenBodyReadFailure_RetriesWithKey_ExactlyOneBatch()
    {
        var server = new MessageServer(failAfterCommitOnAttempt: 1, brokenBody: true);
        var stub = new StubHandler(server.Handle);

        var messages = await Client(Retry(stub)).CreateMessagesAsync("w1", "s1", Batch);

        stub.Requests.Count.ShouldBe(2);
        server.Batches.ShouldBe(1);
        stub.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(1);
        IsGuid(stub.Requests[0].IdempotencyKey).ShouldBeTrue();
        messages.Select(m => m.Id).ShouldBe(["b1-0", "b1-1"]);
        server.BrokenBodies.Single().Disposed.ShouldBeTrue("the failed attempt's response must be disposed");
    }

    [Fact]
    public async Task BodyReadFailure_WithoutKey_NoReplay()
    {
        var server = new MessageServer(failAfterCommitOnAttempt: 1, brokenBody: true);
        var stub = new StubHandler(server.Handle);
        var pipeline = new StripIdempotencyKey { InnerHandler = Retry(stub) };

        await Should.ThrowAsync<HttpRequestException>(() => Client(pipeline).CreateMessagesAsync("w1", "s1", Batch));

        stub.Requests.Count.ShouldBe(1);
        stub.Requests[0].IdempotencyKey.ShouldBeNull();
        server.Batches.ShouldBe(1);
    }

    [Fact]
    public async Task BodyReadFailure_OnNonRetryableRoute_IsNotRetried()
    {
        var stub = new StubHandler((_, _) => StubHandler.BrokenBody(HttpStatusCode.OK, new BrokenStream()));
        using var http = new HttpClient(Retry(stub));
        using var request = Raw(HttpMethod.Post, "/v3/workspaces/w1/chat", "/v3/workspaces/{workspace_id}/chat");
        request.Content = new StringContent("""{"query":"hi"}""", System.Text.Encoding.UTF8, "application/json");

        await Should.ThrowAsync<HttpRequestException>(() => http.SendAsync(request));

        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task BodyFailureOnEveryAttempt_ThreeAttempts_SurfacesTheFailure_AllDisposed()
    {
        var streams = new List<BrokenStream>();
        var stub = new StubHandler((_, _) =>
        {
            var stream = new BrokenStream();
            streams.Add(stream);
            return StubHandler.BrokenBody(HttpStatusCode.Created, stream);
        });

        await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).CreateMessagesAsync("w1", "s1", Batch));

        stub.Requests.Count.ShouldBe(3);
        _delays.ShouldBe([TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)]);
        streams.Count.ShouldBe(3);
        streams.ShouldAllBe(s => s.Disposed);
        foreach (var message in stub.Messages)
        {
            (await StubHandler.IsDisposedAsync(message)).ShouldBeTrue("every request copy must be disposed");
        }
    }

    [Theory]
    [InlineData("status,body,ok")]
    [InlineData("body,status,ok")]
    [InlineData("transport,body,ok")]
    [InlineData("body,transport,ok")]
    public async Task MixedFailureKinds_ShareTheThreeAttemptBudget(string plan)
    {
        var steps = plan.Split(',');
        var stub = new StubHandler((_, attempt) => steps[attempt - 1] switch
        {
            "status" => Error(HttpStatusCode.ServiceUnavailable),
            "body" => StubHandler.BrokenBody(HttpStatusCode.OK, new BrokenStream()),
            "transport" => throw new HttpRequestException("transport failure"),
            _ => StubHandler.Json(HttpStatusCode.OK, MessageJson),
        });

        var message = await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        message.Id.ShouldBe("m1");
        stub.Requests.Count.ShouldBe(3);
        _delays.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("status,body,body")]
    [InlineData("body,transport,body")]
    [InlineData("transport,status,body")]
    public async Task MixedFailureKinds_NeverExceedThreeAttempts(string plan)
    {
        var steps = plan.Split(',');
        var stub = new StubHandler((_, attempt) => attempt > steps.Length
            ? StubHandler.Json(HttpStatusCode.OK, MessageJson)
            : steps[attempt - 1] switch
            {
                "status" => Error(HttpStatusCode.ServiceUnavailable),
                "body" => StubHandler.BrokenBody(HttpStatusCode.OK, new BrokenStream()),
                _ => throw new HttpRequestException("transport failure"),
            });

        await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        stub.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task CallerCancellationWhileBufferingTheBody_StopsImmediately()
    {
        using var cts = new CancellationTokenSource();
        StallingStream? stream = null;
        var stub = new StubHandler((_, _) =>
        {
            stream = new StallingStream(() => cts.Cancel());
            var content = new StreamContent(stream);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = content };
        });

        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(Retry(stub)).CreateMessagesAsync("w1", "s1", Batch, ct: cts.Token));

        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
        stream!.ReadWasCancelled.ShouldBeTrue("the caller's token must reach the body read");
        stream.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task BodyFailureRaisedAfterCallerCancelled_IsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var stub = new StubHandler((_, _) => StubHandler.BrokenBody(HttpStatusCode.OK, new BrokenStream(() => cts.Cancel())));

        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1", cts.Token));

        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Fact]
    public async Task BodyFailure_HonoursRetryAfter()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? WithRetryAfter(
                StubHandler.BrokenBody(HttpStatusCode.TooManyRequests, new BrokenStream()),
                new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)))
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        stub.Requests.Count.ShouldBe(2);
        _delays.ShouldBe([TimeSpan.FromSeconds(7)]);
    }

    [Fact]
    public async Task BodyFailure_HonoursRetryAfterHttpDate()
    {
        var stub = new StubHandler((_, attempt) => attempt == 1
            ? WithRetryAfter(
                StubHandler.BrokenBody(HttpStatusCode.ServiceUnavailable, new BrokenStream()),
                new RetryConditionHeaderValue(Now.AddSeconds(9)))
            : StubHandler.Json(HttpStatusCode.OK, MessageJson));

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        _delays.ShouldBe([TimeSpan.FromSeconds(9)]);
    }

    [Fact]
    public async Task BodyFailure_WithRetryAfterBeyondCap_SurfacesWithoutRetrying()
    {
        var stream = new BrokenStream();
        var stub = new StubHandler((_, _) => WithRetryAfter(
            StubHandler.BrokenBody(HttpStatusCode.ServiceUnavailable, stream),
            new RetryConditionHeaderValue(TimeSpan.FromSeconds(120))));

        await Should.ThrowAsync<HttpRequestException>(() => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1"));

        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
        stream.Disposed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResponseOverTheBufferLimit_IsNotRetried_AndSurfaces(bool lengthKnown)
    {
        var stub = new StubHandler((_, _) => Padded(MessageJson, BufferLimit + 1, lengthKnown));

        var ex = await Should.ThrowAsync<HttpRequestException>(
            () => Client(Retry(stub, maxResponseBufferSize: BufferLimit)).GetMessageAsync("w1", "s1", "m1"));

        ex.HttpRequestError.ShouldBe(HttpRequestError.ConfigurationLimitExceeded);
        ex.Message.ShouldBe(SecretRedaction.CannedMessage(HttpRequestError.ConfigurationLimitExceeded));
        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResponseAtTheBufferLimit_IsAccepted(bool lengthKnown)
    {
        var stub = new StubHandler((_, _) => Padded(MessageJson, BufferLimit, lengthKnown));

        var message = await Client(Retry(stub, maxResponseBufferSize: BufferLimit)).GetMessageAsync("w1", "s1", "m1");

        message.Id.ShouldBe("m1");
    }

    [Fact]
    public void DefaultBufferLimit_Is64MiB()
    {
        RetryHandler.DefaultMaxResponseBufferSize.ShouldBe(64L * 1024 * 1024);
    }

    [Fact]
    public async Task FailedAttemptResponses_AreDisposedBeforeTheNextAttempt()
    {
        var contents = new List<TrackedContent>();
        var disposedBeforeNext = new List<bool>();
        var stub = new StubHandler((_, attempt) =>
        {
            disposedBeforeNext.AddRange(contents.Select(c => c.Disposed));
            var content = new TrackedContent(attempt < 3 ? """{"detail":"busy"}""" : MessageJson);
            contents.Add(content);
            return new HttpResponseMessage(attempt < 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = content };
        });

        await Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1");

        stub.Requests.Count.ShouldBe(3);
        disposedBeforeNext.ShouldBe([true, true, true]);
    }

    [Fact]
    public async Task EachLogicalCreateMessagesCall_GetsItsOwnKey()
    {
        var stub = new StubHandler((_, _) => StubHandler.Json(HttpStatusCode.Created, "[]"));
        var client = Client(Retry(stub));

        await client.CreateMessagesAsync("w1", "s1", Batch);
        await client.CreateMessagesAsync("w1", "s1", Batch);

        stub.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task CancellationDuringBackoff_StopsImmediately()
    {
        using var cts = new CancellationTokenSource();
        var backoffEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new StubHandler((_, _) => Error(HttpStatusCode.ServiceUnavailable));
        var handler = new RetryHandler(
            _time,
            async (_, ct) =>
            {
                backoffEntered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            () => 0.5)
        {
            InnerHandler = stub,
        };

        var call = Client(handler).GetMessageAsync("w1", "s1", "m1", cts.Token);
        await backoffEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CallerCancellation_AfterATransientStatus_IsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var stub = new StubHandler((_, _) =>
        {
            cts.Cancel();
            return Error(HttpStatusCode.ServiceUnavailable);
        });

        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1", cts.Token));

        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CallerCancellation_DuringATransportFailure_IsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var stub = new StubHandler((_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1", cts.Token));

        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Fact]
    public async Task CallerCancellation_WithAConcurrentTransportError_IsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var stub = new StubHandler((_, _) =>
        {
            cts.Cancel();
            throw new HttpRequestException("socket closed while cancelling");
        });

        // HttpClient reports any failure after the caller cancelled as a cancellation.
        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(Retry(stub)).GetMessageAsync("w1", "s1", "m1", cts.Token));

        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Chat_Json_OneAttempt(HttpStatusCode status)
    {
        var stub = new StubHandler((_, _) => Error(status));

        var error = await Should.ThrowAsync<HttpRequestException>(
            () => Client(Retry(stub)).ChatAsync("w1", "alice", new Nachos.Abstractions.Contracts.DialecticOptions("q")));

        error.StatusCode.ShouldBe(status);
        stub.Requests.Count.ShouldBe(1);
        stub.Requests[0].RouteTemplate.ShouldBe("/v3/workspaces/{workspace_id}/peers/{peer_id}/chat");
        stub.Requests[0].IdempotencyKey.ShouldBeNull();
        _delays.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Chat_Stream_OneAttempt(HttpStatusCode status)
    {
        var stub = new StubHandler((_, _) => Error(status));

        var error = await Should.ThrowAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in Client(Retry(stub)).StreamChatAsync("w1", "alice", new Nachos.Abstractions.Contracts.DialecticOptions("q")))
            {
            }
        });

        error.StatusCode.ShouldBe(status);
        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Fact]
    public async Task Chat_Stream_TransportFailure_OneAttempt()
    {
        var stub = new StubHandler((_, _) => throw new HttpRequestException("connection reset"));

        await Should.ThrowAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in Client(Retry(stub)).StreamChatAsync("w1", "alice", new Nachos.Abstractions.Contracts.DialecticOptions("q")))
            {
            }
        });

        stub.Requests.Count.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    // Chat runs a model, so its response headers can arrive long after the attempt timeout that bounds every other
    // route; and it is never retried, so cutting it would only fail it. Only the caller's token and HttpClient.Timeout
    // bound it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_HeadersAfterTheAttemptTimeout_Succeed(bool stream)
    {
        var server = new HeldServer(_ => stream ? Sse(ChatSse) : StubHandler.Json(HttpStatusCode.OK, """{"content":"tea"}"""));
        var client = Client(Retry(server, attemptTimeout: ChatAttemptTimeout));

        var call = Chat(client, stream, CancellationToken.None);
        try
        {
            await server.WaitForHoldAsync();
            _time.Advance(ChatAttemptTimeout * 10);
            await Task.Delay(50);
            call.IsCompleted.ShouldBeFalse("chat was cut while its headers were still due");
        }
        finally
        {
            server.Release();
        }

        (await call.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("tea");
        server.Attempts.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_CallerCancellation_WhileAwaitingHeaders_StillCancels(bool stream)
    {
        using var cts = new CancellationTokenSource();
        var server = new HeldServer(_ => stream ? Sse(ChatSse) : StubHandler.Json(HttpStatusCode.OK, """{"content":"tea"}"""));
        var client = Client(Retry(server, attemptTimeout: ChatAttemptTimeout));

        var call = Chat(client, stream, cts.Token);
        try
        {
            await server.WaitForHoldAsync();
            await cts.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            server.Release();
        }

        server.Attempts.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_HttpClientTimeout_StillBoundsTheHeaders(bool stream)
    {
        var server = new HeldServer(_ => stream ? Sse(ChatSse) : StubHandler.Json(HttpStatusCode.OK, """{"content":"tea"}"""));
        using var http = new HttpClient(Retry(server, attemptTimeout: ChatAttemptTimeout)) { Timeout = TimeSpan.FromMilliseconds(200) };
        var client = new NachosHttpClient(http, new NachosClientOptions { BaseAddress = Base, ApiKey = "test-key" });

        var call = Chat(client, stream, CancellationToken.None);
        try
        {
            // Caught directly: Shouldly reports a canceled task as a fresh TaskCanceledException without the inner one.
            Exception? caught = null;
            try
            {
                await call.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            caught.ShouldBeOfType<TaskCanceledException>().InnerException.ShouldBeOfType<TimeoutException>();
        }
        finally
        {
            server.Release();
        }

        server.Attempts.ShouldBe(1);
    }

    // The chat exemption is chat's alone: a retryable route still has its late attempt cut and retried, and another
    // never-retried route still surfaces the attempt timeout.
    [Fact]
    public async Task RetryableRoute_HeadersAfterTheAttemptTimeout_AttemptIsCutAndRetried()
    {
        var server = new HeldServer(_ => StubHandler.Json(HttpStatusCode.OK, MessageJson), heldAttempts: 1);
        var call = Client(Retry(server, attemptTimeout: ChatAttemptTimeout)).GetMessageAsync("w1", "s1", "m1");
        try
        {
            await server.WaitForHoldAsync();
            _time.Advance(ChatAttemptTimeout);

            (await call.WaitAsync(TimeSpan.FromSeconds(10))).Id.ShouldBe("m1");
        }
        finally
        {
            server.Release();
        }

        server.Attempts.ShouldBe(2);
        _delays.Count.ShouldBe(1);
    }

    [Fact]
    public async Task NeverRetriedNonChatRoute_HeadersAfterTheAttemptTimeout_SurfaceAsTimeout()
    {
        var server = new HeldServer(_ => StubHandler.Json(HttpStatusCode.Created, "{}"));
        var call = Client(Retry(server, attemptTimeout: ChatAttemptTimeout)).CreateKeyAsync("w1");
        try
        {
            await server.WaitForHoldAsync();
            _time.Advance(ChatAttemptTimeout);

            var ex = await Should.ThrowAsync<HttpRequestException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
            ex.InnerException.ShouldBeOfType<TimeoutException>();
        }
        finally
        {
            server.Release();
        }

        server.Attempts.ShouldBe(1);
        _delays.ShouldBeEmpty();
    }

    private static readonly TimeSpan ChatAttemptTimeout = TimeSpan.FromSeconds(5);

    private const string ChatSse = "data: {\"delta\":{\"content\":\"tea\"},\"done\":false}\n\ndata: {\"done\":true}\n\n";

    /// <summary>One chat call, JSON or streamed, as the answer's text.</summary>
    private static async Task<string?> Chat(NachosHttpClient client, bool stream, CancellationToken ct)
    {
        var options = new Nachos.Abstractions.Contracts.DialecticOptions("q");
        if (!stream)
        {
            return (await client.ChatAsync("w1", "alice", options, ct)).Content;
        }

        var text = new System.Text.StringBuilder();
        await foreach (var frame in client.StreamChatAsync("w1", "alice", options, ct))
        {
            text.Append(frame.Delta?.Content);
        }

        return text.ToString();
    }

    private static HttpResponseMessage Sse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "text/event-stream") };

    private const string MessageJson =
        """{"id":"m1","content":"hi","peer_id":"alice","session_id":"s1","metadata":{},"created_at":"2026-10-08T12:00:00Z","workspace_id":"w1","token_count":1}""";

    private static bool IsGuid(string? value) => Guid.TryParse(value, out _);

    private static NachosHttpClient Client(HttpMessageHandler pipeline) =>
        new NachosHttpClient(new HttpClient(pipeline), new NachosClientOptions { BaseAddress = Base, ApiKey = "test-key" });

    private static HttpRequestMessage Raw(HttpMethod method, string path, string? template)
    {
        var request = new HttpRequestMessage(method, new Uri(Base, path));
        if (template is not null)
        {
            request.Options.Set(RetryHandler.RouteTemplate, template);
        }

        return request;
    }

    private static HttpResponseMessage Error(HttpStatusCode status) =>
        StubHandler.Json(status, $$"""{"detail":"status {{(int)status}}"}""");

    private static HttpResponseMessage WithRetryAfter(HttpResponseMessage response, RetryConditionHeaderValue value)
    {
        response.Headers.RetryAfter = value;
        return response;
    }

    private const int BufferLimit = 1024;

    private RetryHandler Retry(
        HttpMessageHandler inner,
        Func<double>? jitter = null,
        long maxResponseBufferSize = RetryHandler.DefaultMaxResponseBufferSize,
        TimeSpan? attemptTimeout = null) =>
        new(_time, RecordDelay, jitter ?? (() => 0.5), maxResponseBufferSize, attemptTimeout) { InnerHandler = inner };

    /// <summary>A 200 whose JSON body is padded with trailing spaces to exactly <paramref name="size"/> bytes.</summary>
    private static HttpResponseMessage Padded(string json, int size, bool lengthKnown)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json.PadRight(size));
        bytes.Length.ShouldBe(size);
        HttpContent content = lengthKnown ? new ByteArrayContent(bytes) : new StreamContent(new UnknownLengthStream(bytes));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private Task RecordDelay(TimeSpan delay, CancellationToken ct)
    {
        lock (_delays)
        {
            _delays.Add(delay);
        }

        return Task.CompletedTask;
    }

    /// <summary>Content whose length computation fails with a raw <see cref="IOException"/> (as a seekable stream whose Length throws would).</summary>
    private sealed class LengthFailsContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length) => throw new IOException("connection reset before the body");
    }

    /// <summary>
    /// A fake server that holds its first <c>heldAttempts</c> attempts before sending headers until <see cref="Release"/>
    /// or until the token the handler passed down is cancelled; later attempts answer at once.
    /// </summary>
    private sealed class HeldServer(Func<int, HttpResponseMessage> respond, int heldAttempts = int.MaxValue) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _held = new(0);
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public void Release() => _release.TrySetResult();

        public async Task WaitForHoldAsync() =>
            (await _held.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue("no attempt was held");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            attempt.ShouldBeLessThanOrEqualTo(StubHandler.RunawayLimit);
            if (attempt <= heldAttempts)
            {
                _held.Release();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return respond(attempt);
        }
    }

    /// <summary>Removes the Idempotency-Key before the retry handler sees the request (a "raw" caller).</summary>
    private sealed class StripIdempotencyKey : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove("Idempotency-Key");
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// A message endpoint with Idempotency-Key replay: a keyed request whose key was seen replays the stored
    /// response; otherwise the batch commits. It can drop the response after committing on a chosen attempt.
    /// </summary>
    private sealed class MessageServer(int failAfterCommitOnAttempt, bool brokenBody = false)
    {
        public List<BrokenStream> BrokenBodies { get; } = [];

        private readonly Dictionary<string, string> _replays = new(StringComparer.Ordinal);

        public int Batches { get; private set; }

        public HttpResponseMessage Handle(RecordedRequest request, int attempt)
        {
            request.RouteTemplate.ShouldBe(MessagesTemplate);
            if (request.IdempotencyKey is { } seen && _replays.TryGetValue(seen, out var stored))
            {
                return StubHandler.Json(HttpStatusCode.Created, stored);
            }

            Batches++;
            var created = new JsonArray();
            var index = 0;
            foreach (var message in JsonNode.Parse(request.Body!)!["messages"]!.AsArray())
            {
                created.Add(new JsonObject
                {
                    ["id"] = $"b{Batches}-{index++}",
                    ["content"] = message!["content"]!.GetValue<string>(),
                    ["peer_id"] = message["peer_id"]!.GetValue<string>(),
                    ["session_id"] = "s1",
                    ["metadata"] = message["metadata"]?.DeepClone() ?? new JsonObject(),
                    ["created_at"] = "2026-10-08T12:00:00Z",
                    ["workspace_id"] = "w1",
                    ["token_count"] = 1,
                });
            }

            var body = created.ToJsonString();
            if (request.IdempotencyKey is { } key)
            {
                _replays[key] = body;
            }

            if (attempt == failAfterCommitOnAttempt)
            {
                if (!brokenBody)
                {
                    throw new HttpRequestException("connection reset after the batch committed");
                }

                var stream = new BrokenStream();
                BrokenBodies.Add(stream);
                return StubHandler.BrokenBody(HttpStatusCode.Created, stream);
            }

            return StubHandler.Json(HttpStatusCode.Created, body);
        }
    }
}
