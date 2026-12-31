using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Shouldly;

namespace Nachos.Core.Tests;

public sealed class NachosServiceCloneTests : IDisposable
{
    private readonly InMemoryServiceFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task Clone_WithTheSameKeyAndRequest_ReturnsTheFirstCloneOnly()
    {
        await _fixture.Seed();
        var messages = await _fixture.Service.CreateMessagesAsync("W", "S", [new MessageCreate("one", "alice")]);

        var first = await _fixture.Service.CloneSessionAsync("W", "S", messages[0].Id, "key");
        var again = await _fixture.Service.CloneSessionAsync("W", "S", messages[0].Id, "key");

        again.Id.ShouldBe(first.Id);
        (await _fixture.Service.ListSessionsAsync("W", null, new PageRequest())).Total.ShouldBe(2);
        await Should.ThrowAsync<IdempotencyKeyReusedException>(() => _fixture.Service.CloneSessionAsync("W", "S", null, "key"));
    }

    [Fact]
    public async Task Clone_WithoutAKey_MakesANewSessionEachTime()
    {
        await _fixture.Seed();

        var first = await _fixture.Service.CloneSessionAsync("W", "S");
        var second = await _fixture.Service.CloneSessionAsync("W", "S");

        second.Id.ShouldNotBe(first.Id);
        first.IsActive.ShouldBeTrue();
        (await _fixture.Service.ListSessionsAsync("W", null, new PageRequest())).Total.ShouldBe(3);
    }

    [Fact]
    public async Task DeletingTheSource_LeavesTheClone()
    {
        await _fixture.Seed();
        await _fixture.Service.CreateMessagesAsync("W", "S", [new MessageCreate("one", "alice")]);
        var clone = await _fixture.Service.CloneSessionAsync("W", "S");

        await _fixture.Service.DeleteSessionAsync("W", "S");

        (await _fixture.Service.ListMessagesAsync("W", clone.Id, null, new())).Items.Single().Content.ShouldBe("one");
        await Should.ThrowAsync<ConflictException>(() => _fixture.Service.CloneSessionAsync("W", "S"));
    }
}
