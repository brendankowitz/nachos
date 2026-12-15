using Nachos.Abstractions.Domain;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Evals.Tests;

public sealed class FailedEmbeddingsStoreTests
{
    /// <summary>
    /// The ingestion poller reads the backlog, then the failures: an item given up on must never be in neither, or a poll
    /// between the two updates sees the backlog drained with no failure and takes incomplete memory as complete.
    /// </summary>
    [Fact]
    public async Task MarkFailed_IsRecordedBeforeTheItemLeavesTheBacklog()
    {
        var inner = new InMemoryMemoryStore(TimeProvider.System);
        await inner.Workspaces.GetOrCreateAsync("w", null, null, CancellationToken.None);
        await inner.Peers.GetOrCreateAsync("w", "ana", null, null, CancellationToken.None);
        await inner.Conclusions.InsertAsync("w",
            [new NewConclusion("ana", "ana", null, ConclusionLevel.Explicit, "Ana grows basil.", null, [], null)], CancellationToken.None);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FailedEmbeddingsStore(inner, () =>
        {
            paused.SetResult();
            return resume.Task;
        });
        var pending = (await store.Embeddings.ListPendingAsync(10, CancellationToken.None)).ShouldHaveSingleItem();

        var marking = store.Embeddings.MarkFailedAsync(pending, CancellationToken.None);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The poller's view between the two updates.
        var backlog = await store.Embeddings.CountPendingAsync(CancellationToken.None);
        (backlog > 0 || store.Failed.Count > 0).ShouldBeTrue("the item left the backlog before its failure was recorded");
        store.Failed.ShouldBe([pending]);

        resume.SetResult();
        await marking;
        (await store.Embeddings.CountPendingAsync(CancellationToken.None)).ShouldBe(0);
        store.Failed.ShouldBe([pending]);
    }
}
