using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Shouldly;

namespace Nachos.Client.Tests;

/// <summary>
/// <see cref="NachosHttpClient.ScheduleDreamAsync"/> (plan Task 11): the wire shape, the mapping of the documented error
/// statuses, and that the call is never retried. The case in <see cref="RequestShapeTests"/> pins the full request; these
/// pin what varies around it.
/// </summary>
public sealed class ScheduleDreamClientTests
{
    private const string Path = "/v3/workspaces/w1/schedule_dream";

    [Theory]
    [InlineData(DreamType.Omni, "omni")]
    [InlineData(DreamType.CardRefresh, "card_refresh")]
    public async Task SendsWireShape(DreamType type, string wire)
    {
        var stub = new StubHandler((_, _) => StubHandler.Json(HttpStatusCode.NoContent, ""));

        await Client(stub).ScheduleDreamAsync("w1", type, "alice");

        var request = stub.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Post);
        request.Uri.AbsolutePath.ShouldBe(Path);
        request.IdempotencyKey.ShouldBeNull();
        // Unset optional members are left off the wire (the server reads an absent observed as the observer).
        JsonNode.DeepEquals(JsonNode.Parse(request.Body!), JsonNode.Parse($$"""{"dream_type":"{{wire}}","observer":"alice","rebuild":false}""")).ShouldBeTrue(request.Body);
    }

    [Fact]
    public async Task UnknownDreamTypeThrowsBeforeAnyRequest()
    {
        var stub = new StubHandler((_, _) => StubHandler.Json(HttpStatusCode.NoContent, ""));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => Client(stub).ScheduleDreamAsync("w1", (DreamType)99, "alice"));

        stub.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Maps422ToValidationException()
    {
        var stub = Status(HttpStatusCode.UnprocessableEntity);

        var ex = await Should.ThrowAsync<NachosValidationException>(() => Schedule(stub));

        ex.Message.ShouldBe("the detail");
        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Maps404ToNotFound()
    {
        var stub = Status(HttpStatusCode.NotFound);

        var ex = await Should.ThrowAsync<NotFoundException>(() => Schedule(stub));

        ex.Message.ShouldBe("the detail");
        stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Maps409ToConflict()
    {
        var stub = Status(HttpStatusCode.Conflict);

        var ex = await Should.ThrowAsync<ConflictException>(() => Schedule(stub));

        ex.Message.ShouldBe("the detail");
        stub.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task IsNeverRetried(HttpStatusCode status)
    {
        var stub = Status(status);
        var retry = new RetryHandler(new FakeTimeProvider(), (_, _) => Task.CompletedTask, () => 0.5,
            RetryHandler.DefaultMaxResponseBufferSize, attemptTimeout: null) { InnerHandler = stub };
        var client = new NachosHttpClient(new HttpClient(retry), Options());

        await Should.ThrowAsync<Exception>(() => client.ScheduleDreamAsync("w1", DreamType.Omni, "alice"));

        stub.Requests.Count.ShouldBe(1);
        stub.Requests[0].IdempotencyKey.ShouldBeNull();
    }

    private static StubHandler Status(HttpStatusCode status) =>
        new((_, _) => StubHandler.Json(status, $$"""{"detail":"the detail","type":"about:blank","status":{{(int)status}}}"""));

    private static Task Schedule(StubHandler stub) => Client(stub).ScheduleDreamAsync("w1", DreamType.Omni, "alice");

    private static NachosHttpClient Client(StubHandler stub) => new(new HttpClient(stub), Options());

    private static NachosClientOptions Options() => new() { BaseAddress = new Uri("https://nachos.test/"), ApiKey = "nk-test" };
}
