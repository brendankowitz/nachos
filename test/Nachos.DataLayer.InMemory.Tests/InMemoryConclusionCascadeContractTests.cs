using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Xunit;

namespace Nachos.DataLayer.InMemory.Tests;

[Collection(M2StoreContracts.Name)]
public sealed class InMemoryConclusionCascadeContractTests : ConclusionCascadeContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task AddSourceAsync(IMemoryStore store, string workspace, string derivedId, string sourceId)
    {
        ((InMemoryMemoryStore)store).SeedConclusionSource(workspace, derivedId, sourceId);
        return Task.CompletedTask;
    }
}
