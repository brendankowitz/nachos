using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using NSubstitute;
using Shouldly;
using static Nachos.Core.Tests.Deriver.DeriverFixture;

namespace Nachos.Core.Tests.Deriver;

/// <summary>
/// A batch that states facts more than once looks each up once per collection, and still weighs every statement in its place:
/// nearness is not transitive and a richer wording moves the kept vector, so a repeated fact may meet another fact than before.
/// </summary>
public sealed class RepeatedFactTests
{
    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>Contents, and the angles of their vectors in degrees; two facts are near within 18.2 degrees.</summary>
    private static readonly Dictionary<string, (string Content, double Angle)> Wordings = new()
    {
        ["A"] = ("Alice runs.", 0),
        ["B"] = ("Alice runs daily.", 15),
        ["C"] = ("Alice runs daily in parks.", 30),
        ["X"] = ("Alice jogs.", 25),
        ["Y"] = ("Alice jogs often.", 12),
        ["a"] = ("alice runs.", 0),
        ["stored"] = ("Alice trains.", 0),
    };

    [Theory]
    [InlineData("A B A", null, "B: 1 2 3")]
    [InlineData("A B A", "stored", "stored: 1 2 3")]
    [InlineData("A B C A", null, "A: 4 | C: 1 2 3")]
    [InlineData("X A Y A", null, "A: 2 | Y: 1 3 4")]
    [InlineData("A A A", "A", "A: 1 2 3")]
    [InlineData("A a A", null, "A: 1 2 3")]
    public async Task EachContentIsLookedUpOnce_AndEveryStatementCounts(string stated, string? stored, string expected)
    {
        IConclusionStore? conclusions = null;
        using var fixture = new DeriverFixture(decorateStore: inner => Watching(inner, conclusions = Substitute.For<IConclusionStore>()));
        await fixture.SeedAsync();
        foreach (var (content, angle) in Wordings.Values)
        {
            fixture.Embeddings.Vectors[content] = At(angle);
        }

        string[] observers = ["alice", "bob"];
        if (stored is not null)
        {
            var (content, angle) = Wordings[stored];
            await fixture.Store.Conclusions.InsertAsync(
                WorkspaceId,
                [.. observers.Select(observer => new NewConclusion(
                    observer, "alice", SessionId, ConclusionLevel.Explicit, content, At(angle), [], null))],
                Ct);
        }

        var keys = stated.Split(' ');
        var messages = new List<string>();
        foreach (var _ in keys)
        {
            messages.Add((await fixture.SayAsync("alice", "A message.")).PublicId);
        }

        fixture.Facts([.. keys.Select((key, i) => (Wordings[key].Content, new[] { messages[i] }))]);

        await fixture.HandleAsync(await fixture.AcquireAsync());

        foreach (var observer in observers)
        {
            var held = (await fixture.ConclusionsAsync(observer)).Select(conclusion =>
            {
                var key = Wordings.Single(wording => wording.Value.Content == conclusion.Content).Key;
                conclusion.TimesDerived.ShouldBe(stored is null ? 1 : 2);
                var sources = conclusion.InternalMetadata["source_message_ids"]!.AsArray().Select(id => messages.IndexOf(id!.GetValue<string>()) + 1);
                return $"{key}: {string.Join(' ', sources)}";
            });
            string.Join(" | ", held.Order(StringComparer.Ordinal)).ShouldBe(expected, observer);
        }

        var distinct = keys.Distinct().Select(key => Wordings[key].Content).ToList();
        LookedUp(conclusions!, nameof(IConclusionStore.FindExactAsync), call => (string)call[4]!)
            .ShouldBe([.. distinct, .. distinct], ignoreOrder: true);
        LookedUp(conclusions!, nameof(IConclusionStore.FindNearestAsync), call => (string)call[1]!).Count
            .ShouldBe(stored == "A" ? 0 : 2 * distinct.Count);
    }

    private static List<string> LookedUp(IConclusionStore store, string method, Func<object?[], string> value) =>
        [.. store.ReceivedCalls().Where(call => call.GetMethodInfo().Name == method).Select(call => value(call.GetArguments()))];

    private static float[] At(double degrees)
    {
        var vector = new float[VectorSpace.Dimensions];
        (var sin, var cos) = Math.SinCos(degrees * Math.PI / 180);
        vector[0] = (float)cos;
        vector[1] = (float)sin;
        return vector;
    }

    /// <summary><paramref name="inner"/>, with the deriver's conclusion calls passing through <paramref name="watched"/>.</summary>
    private static IMemoryStore Watching(IMemoryStore inner, IConclusionStore watched)
    {
        watched.FindExactAsync(default!, default!, default!, default, default!, default, default).ReturnsForAnyArgs(call =>
            inner.Conclusions.FindExactAsync(
                call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<ConclusionLevel>(3),
                call.ArgAt<string>(4), call.ArgAt<string?>(5), call.ArgAt<CancellationToken>(6)));
        watched.FindNearestAsync(default!, default!, default!, default, default, default, default, default).ReturnsForAnyArgs(call =>
            inner.Conclusions.FindNearestAsync(
                call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<ConclusionLevel>(3),
                call.ArgAt<ReadOnlyMemory<float>>(4), call.ArgAt<double>(5), call.ArgAt<string?>(6), call.ArgAt<CancellationToken>(7)));
        watched.CommitDerivationAsync(default!, default!, default).ReturnsForAnyArgs(call =>
            inner.Conclusions.CommitDerivationAsync(call.ArgAt<WorkLease>(0), call.ArgAt<DerivationChanges>(1), call.ArgAt<CancellationToken>(2)));
        var store = Substitute.For<IMemoryStore>();
        store.Workspaces.Returns(inner.Workspaces);
        store.Sessions.Returns(inner.Sessions);
        store.Messages.Returns(inner.Messages);
        store.Search.Returns(inner.Search);
        store.Conclusions.Returns(watched);
        return store;
    }
}
