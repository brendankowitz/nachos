using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Xunit;

namespace Nachos.DataLayer.InMemory.Tests;

[Collection(M2StoreContracts.Name)]
public sealed class InMemoryDreamHistoryContractTests : DreamHistoryContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task<IReadOnlyList<StoredRow>> ReadStoredAsync(IMemoryStore store, string workspace) =>
        Task.FromResult<IReadOnlyList<StoredRow>>(
        [
            .. ((InMemoryMemoryStore)store).ReadStoredConclusions(workspace)
                .Select(row => new StoredRow(row.Id, row.DeletedAt, row.RestorableUntil, row.HasEmbedding, row.Marked)),
        ]);

    protected override Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store) =>
        InMemoryDeletionContractTests.ReadDreamItems(store);
}
