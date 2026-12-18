using System.Text.Json.Nodes;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Xunit;

namespace Nachos.DataLayer.InMemory.Tests;

[Collection(M2StoreContracts.Name)]
public sealed class InMemoryDeletionContractTests : DeletionContractTests
{
    protected override IMemoryStore CreateStore(TimeProvider clock) => new InMemoryMemoryStore(clock);

    protected override Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync(IMemoryStore store) => ReadDreamItems(store);

    /// <summary>The stored dream items of an in-memory store (E4), shared by the deletion suites.</summary>
    internal static Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItems(IMemoryStore store) =>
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
