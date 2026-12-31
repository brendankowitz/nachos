using System.Runtime.CompilerServices;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory.Storage;
using Nachos.Testing;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary>Scope backfill and removal over the in-memory provider.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class InMemoryScopeWorkContractTests : ScopeWorkContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task<(long RemovalRevision, long PurgedRevision)> ReadRevisionsAsync(
        IMemoryStore store, string workspace, string scope)
    {
        var entry = State((InMemoryMemoryStore)store).RequireWorkspace(workspace).Scopes[scope];
        return Task.FromResult((entry.RemovalRevision, entry.PurgedRevision));
    }

    protected override Task RetargetOpenDreamItemsAsync(IMemoryStore store, string observer)
    {
        ((InMemoryMemoryStore)store).RetargetOpenDreamItems(observer);
        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref InMemoryState State(InMemoryMemoryStore store);
}
