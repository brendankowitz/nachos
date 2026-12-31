using System.Runtime.CompilerServices;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.InMemory.Storage;
using Nachos.Testing;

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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref InMemoryState State(InMemoryMemoryStore store);
}
