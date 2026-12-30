using System.Text.Json.Nodes;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Xunit;

namespace Nachos.DataLayer.InMemory.Tests;

[Collection(M2StoreContracts.Name)]
public sealed class InMemoryDreamStoreContractTests : DreamStoreContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store) =>
        Task.FromResult<IReadOnlyList<DreamItemSnapshot>>(
        [
            .. ((InMemoryMemoryStore)store).ReadDreamItems().Select(row => DreamItemSnapshot.Parse(
                row.WorkUnitKey,
                JsonNode.Parse(row.Payload)!.AsObject(),
                row.Status switch
                {
                    0 or 1 => DreamItemState.Open,
                    2 => DreamItemState.Succeeded,
                    3 => DreamItemState.DeadLettered,
                    var other => throw new InvalidOperationException($"Unknown work item status {other}."),
                },
                row.Error,
                row.AvailableAt,
                row.SessionName)),
        ]);
}
