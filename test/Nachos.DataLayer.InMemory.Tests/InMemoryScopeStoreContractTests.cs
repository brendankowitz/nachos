using Nachos.Abstractions.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary>The scope store contract over the in-memory provider.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class InMemoryScopeStoreContractTests : ScopeStoreContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);
}
