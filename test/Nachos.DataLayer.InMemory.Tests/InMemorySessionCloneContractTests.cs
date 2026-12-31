using Nachos.Abstractions.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.InMemory.Tests;

/// <summary>Session cloning over the in-memory provider.</summary>
[Collection(M2StoreContracts.Name)]
public sealed class InMemorySessionCloneContractTests : SessionCloneContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);
}
