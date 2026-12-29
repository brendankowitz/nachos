using Nachos.Abstractions.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.InMemory.Tests;

public sealed class InMemoryDreamIsolationContractTests : DreamIsolationContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);
}
