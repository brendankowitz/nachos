using System.Reflection;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Memory;
using Nachos.DataLayer.InMemory;
using Shouldly;
using Xunit;

namespace Nachos.Core.Tests.Memory;

public sealed class ScopeCardReadTests
{
    private const string Observer = "scope.team";

    [Fact]
    public async Task ARemovalWhileTheCardIsRead_HidesTheCard()
    {
        var ct = CancellationToken.None;
        var store = new InMemoryMemoryStore(TimeProvider.System);
        await store.Workspaces.GetOrCreateAsync("w", null, null, ct);
        await store.Sessions.GetOrCreateAsync("w", "s", null, null, null, ct);
        await store.Peers.GetOrCreateAsync("w", "alice", null, null, ct);
        await store.Scopes.GetOrCreateAsync("w", "team", null, ct);
        await store.Scopes.AddSessionsAsync("w", "team", ["s"], ct);
        await store.PeerCards.SetAsync("w", Observer, "alice", ["a fact"], PeerCardAuthor.Api, ct);
        var policy = VisibilityPolicy.ForScope("team");
        (await new PeerContextService(store, new RepresentationBuilder(store)).GetCardAsync("w", Observer, "alice", policy, ct))
            .ShouldBe(["a fact"]);

        var removing = CardReadHook.Over(store, () => store.Scopes.RemoveSessionsAsync("w", "team", ["s"], ct));
        var card = await new PeerContextService(removing, new RepresentationBuilder(removing))
            .GetCardAsync("w", Observer, "alice", policy, ct);

        card.ShouldBeNull();
    }
}

/// <summary>A store that runs an action between a card's read and the caller getting it.</summary>
/// <remarks>Public and unsealed because <see cref="DispatchProxy"/> generates a subclass of it.</remarks>
public class CardReadHook : DispatchProxy
{
    private object _inner = null!;
    private Func<Task> _afterRead = null!;

    internal static IMemoryStore Over(IMemoryStore inner, Func<Task> afterRead) =>
        (IMemoryStore)(object)Wrap(typeof(IMemoryStore), inner, afterRead);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var result = targetMethod.Invoke(_inner, args);
        if (targetMethod.ReturnType == typeof(IPeerCardStore))
        {
            return Wrap(typeof(IPeerCardStore), result!, _afterRead);
        }

        return result is Task<PeerCardRecord?> read ? ThenAsync(read) : result;
    }

    private static CardReadHook Wrap(Type contract, object inner, Func<Task> afterRead)
    {
        var proxy = (CardReadHook)Create(contract, typeof(CardReadHook));
        proxy._inner = inner;
        proxy._afterRead = afterRead;
        return proxy;
    }

    private async Task<PeerCardRecord?> ThenAsync(Task<PeerCardRecord?> read)
    {
        var card = await read;
        await _afterRead();
        return card;
    }
}
