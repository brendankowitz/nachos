using System.Runtime.CompilerServices;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory.Storage;
using Nachos.Testing;
using Shouldly;
using Xunit;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary>The scope store contract over the in-memory provider.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class InMemoryScopeStoreContractTests : ScopeStoreContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task<(long JoinSeq, long Revision, long RemovalRevision)> ReadMembershipAsync(
        IMemoryStore store, string workspace, string scope, string session)
    {
        var entry = State((InMemoryMemoryStore)store).RequireWorkspace(workspace).Scopes[scope];
        return Task.FromResult((entry.Members[session].JoinSeq, entry.Revision, entry.RemovalRevision));
    }

    // A change and the work it queues are one step to a reader of the queue too.
    [Fact]
    public async Task AQueueReader_SeesAllOrNoneOfTheWorkOfOneChange()
    {
        const int Count = 2000;
        var ct = CancellationToken.None;
        var store = new InMemoryMemoryStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("work", null, null, ct);
        var sessions = Enumerable.Range(0, Count).Select(i => $"s{i}").ToList();
        foreach (var session in sessions)
        {
            await store.Sessions.GetOrCreateAsync("work", session, null, null, null, ct);
        }

        await store.Scopes.GetOrCreateAsync("work", "team", null, ct);
        var seen = new HashSet<long>();
        var add = Task.Run(() => store.Scopes.AddSessionsAsync("work", "team", sessions, ct), ct);
        while (!add.IsCompleted)
        {
            seen.Add((await store.WorkQueue.GetStatusAsync("work", null, null, null, ct)).Totals.Total);
        }

        await add;
        seen.Add((await store.WorkQueue.GetStatusAsync("work", null, null, null, ct)).Totals.Total);
        seen.Except([0, Count]).ShouldBeEmpty();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref InMemoryState State(InMemoryMemoryStore store);
}
