using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Xunit;

namespace Nachos.DataLayer.InMemory.Tests;

[Collection(M2StoreContracts.Name)]
public sealed class InMemoryDeletionPurgeContractTests : DeletionPurgeContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store) =>
        InMemoryDeletionContractTests.ReadDreamItems(store);
}
