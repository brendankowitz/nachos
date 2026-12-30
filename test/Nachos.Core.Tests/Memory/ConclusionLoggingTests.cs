using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Worker;
using Nachos.DataLayer.InMemory;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace Nachos.Core.Tests.Memory;

public sealed class ConclusionLoggingTests
{
    [Fact]
    public async Task ADeferredEmbedding_LogsTheFailureTypes_NeverItsMessage()
    {
        var store = new InMemoryMemoryStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("W", null, null, default);
        await store.Peers.GetOrCreateAsync("W", "alice", null, null, default);
        var generator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        generator.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("private content", new FormatException("private inner")));
        var logs = new RecordingLogs();
        var service = new ConclusionService(store, new RecordingLogger<ConclusionService>(logs), generator);

        await service.CreateAsync("W", [new ConclusionCreate("likes tea", "alice", "alice", null)], default);

        var message = logs.At(LogLevel.Warning).ShouldHaveSingleItem();
        message.ShouldContain(typeof(InvalidOperationException).FullName!);
        message.ShouldContain(typeof(FormatException).FullName!);
        message.ShouldNotContain("private");
        logs.Exceptions.ShouldBeEmpty();
    }
}
