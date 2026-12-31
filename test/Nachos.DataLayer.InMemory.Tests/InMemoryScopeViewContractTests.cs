using Nachos.Abstractions.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary>What a scope read shows over the in-memory provider.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class InMemoryScopeViewContractTests : ScopeViewContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);
}
