using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>What the reverse walk of <c>get_reasoning_chain</c> (<c>direction</c> derived or both) never shows.</summary>
public sealed class DerivedChainVisibilityTests
{
    private static Task<ToolResult> DerivedAsync(
        ConclusionService conclusions, string id, VisibilityPolicy? policy = null, string direction = "derived") =>
        new GetReasoningChainTool(conclusions).InvokeAsync(
            ToolKit.Context(policy), new JsonObject { ["conclusion_id"] = id, ["direction"] = direction }, CancellationToken.None);

    private static string[] Ids(ToolResult result) => [.. result.Conclusions.Select(c => c.PublicId)];

    [Fact]
    public async Task ReverseQueryHidesDisallowedSessions()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var root = await fixture.InsertAsync("root", level: ConclusionLevel.Explicit, session: "S1");
        var allowed = await fixture.InsertAsync("allowed", [root.PublicId], level: ConclusionLevel.Explicit, session: "S1");
        var otherSession = await fixture.InsertAsync("other session", [root.PublicId], level: ConclusionLevel.Explicit, session: "S2");
        var deduced = await fixture.InsertAsync("deduced", [root.PublicId], session: "S1");
        // Reachable only through hidden conclusions, and one that cites a hidden one beside a visible one.
        var behindHidden = await fixture.InsertAsync("behind hidden", [otherSession.PublicId, deduced.PublicId],
            level: ConclusionLevel.Explicit, session: "S1");
        var mixed = await fixture.InsertAsync("mixed", [allowed.PublicId, otherSession.PublicId], level: ConclusionLevel.Explicit, session: "S1");
        var onlyS1 = VisibilityPolicy.Create(["S1"], null);
        string[] hidden = [otherSession.PublicId, deduced.PublicId, behindHidden.PublicId];

        foreach (var direction in new[] { "derived", "both" })
        {
            var result = await DerivedAsync(fixture.Conclusions, root.PublicId, onlyS1, direction);

            Ids(result).ShouldBe([root.PublicId, allowed.PublicId, mixed.PublicId], direction);
            result.Conclusions.Single(c => c.PublicId == mixed.PublicId).SourceIds.ShouldBe([allowed.PublicId], "a hidden source is not listed");
            var text = string.Join(' ', result.Conclusions.SelectMany(c => c.SourceIds.Append(c.PublicId)));
            hidden.ShouldAllBe(id => !text.Contains(id, StringComparison.Ordinal), direction);
        }

        // With no explicit conclusion visible the root itself is a missing conclusion, and no reverse link leaks.
        var nothing = await Should.ThrowAsync<ToolArgumentException>(
            () => DerivedAsync(fixture.Conclusions, root.PublicId, VisibilityPolicy.Create(["S2"], null)));
        hidden.ShouldAllBe(id => !nothing.Message.Contains(id, StringComparison.Ordinal));
        Ids(await DerivedAsync(fixture.Conclusions, root.PublicId, VisibilityPolicy.Create(["S1", "S2"], null)))
            .ShouldBe([root.PublicId, allowed.PublicId, otherSession.PublicId, behindHidden.PublicId, mixed.PublicId],
                "the conclusions the policy hides are exactly the ones the narrower policy left out");
    }

    [Fact]
    public async Task DerivedWalkHidesTombstonedConclusions()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var root = await fixture.InsertAsync("root", level: ConclusionLevel.Explicit);
        var other = await fixture.InsertAsync("other", level: ConclusionLevel.Explicit);
        var doomed = await fixture.InsertAsync("doomed", [root.PublicId]);
        var onlyThroughDoomed = await fixture.InsertAsync("only through doomed", [doomed.PublicId]);
        var survivor = await fixture.InsertAsync("survivor", [doomed.PublicId, other.PublicId]);
        var kept = await fixture.InsertAsync("kept", [root.PublicId]);
        var staleDoomed = (await fixture.Conclusions.GetAsync(MemoryFixture.W, VisibilityPolicy.Unrestricted, doomed.PublicId, default))!;
        await fixture.Conclusions.DeleteAsync(MemoryFixture.W, doomed.PublicId, default);

        Ids(await DerivedAsync(fixture.Conclusions, root.PublicId)).ShouldBe([root.PublicId, kept.PublicId]);
        // The cascade tombstoned the conclusion left with no live source; the other keeps its live source and is not
        // reached from the root, and its tombstoned premise is not listed.
        (await fixture.Conclusions.GetAsync(MemoryFixture.W, VisibilityPolicy.Unrestricted, onlyThroughDoomed.PublicId, default)).ShouldBeNull();
        Ids(await DerivedAsync(fixture.Conclusions, other.PublicId)).ShouldBe([other.PublicId, survivor.PublicId]);
        (await DerivedAsync(fixture.Conclusions, other.PublicId)).Conclusions[^1].SourceIds.ShouldBe([other.PublicId]);

        // Guard (M5 Task 8): mutation — skip the ToolProjection.ReadAuthorizedAsync check in the derived step. The store
        // reads liveness and collection itself, so a row that is tombstoned or foreign by the time the walk follows it
        // (a write between the two reads) is simulated by a store that still returns it.
        var racing = new ConclusionService(DerivedLeak.Wrap(fixture.Store, staleDoomed));
        var raced = await DerivedAsync(racing, root.PublicId);
        Ids(raced).ShouldBe([root.PublicId, kept.PublicId]);
        raced.Conclusions.SelectMany(c => c.SourceIds).ShouldNotContain(doomed.PublicId);
    }

    [Fact]
    public async Task DerivedWalkStaysInTheCollection()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var root = await fixture.InsertAsync("root", level: ConclusionLevel.Explicit);
        var mine = await fixture.InsertAsync("mine", [root.PublicId]);
        var theirs = await fixture.InsertAsync("theirs", [root.PublicId], observer: "alice", observed: "bob");
        var behindTheirs = await fixture.InsertAsync("behind theirs", [theirs.PublicId], observer: "alice", observed: "bob");
        // Cites a premise of this collection and one of another; it belongs to this collection.
        var crossing = await fixture.InsertAsync("crossing", [mine.PublicId, theirs.PublicId]);

        var result = await DerivedAsync(fixture.Conclusions, root.PublicId);

        Ids(result).ShouldBe([root.PublicId, mine.PublicId, crossing.PublicId]);
        result.Conclusions.Single(c => c.PublicId == crossing.PublicId).SourceIds.ShouldBe([mine.PublicId], "a foreign premise is not listed");

        // Guard (M5 Task 8): mutation — skip the ToolProjection.ReadAuthorizedAsync check in the derived step. The store
        // limits the reverse read to the collection, so a foreign row is simulated by a store that returns it anyway.
        var leaking = new ConclusionService(DerivedLeak.Wrap(fixture.Store, theirs, behindTheirs));
        var leaked = await DerivedAsync(leaking, root.PublicId);
        Ids(leaked).ShouldBe([root.PublicId, mine.PublicId, crossing.PublicId]);
        leaked.Conclusions.SelectMany(c => c.SourceIds).ShouldNotContain(theirs.PublicId);
    }

    /// <summary>Forwards every store call, adding <c>extra</c> rows to the result of every reverse read.</summary>
    public class DerivedLeak : DispatchProxy
    {
        private object _target = null!;
        private IConclusionStore? _conclusions;
        private IReadOnlyList<ConclusionRecord> _extra = [];

        internal static IMemoryStore Wrap(IMemoryStore store, params ConclusionRecord[] extra)
        {
            var conclusions = Create<IConclusionStore, DerivedLeak>();
            ((DerivedLeak)(object)conclusions).Init(store.Conclusions, null, extra);
            var memory = Create<IMemoryStore, DerivedLeak>();
            ((DerivedLeak)(object)memory).Init(store, conclusions, extra);
            return memory;
        }

        private void Init(object target, IConclusionStore? conclusions, IReadOnlyList<ConclusionRecord> extra) =>
            (_target, _conclusions, _extra) = (target, conclusions, extra);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.DeclaringType == typeof(IMemoryStore) && targetMethod.Name == $"get_{nameof(IMemoryStore.Conclusions)}")
            {
                return _conclusions;
            }

            object? result;
            try
            {
                result = targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }

            return targetMethod.DeclaringType == typeof(IConclusionStore) && targetMethod.Name == nameof(IConclusionStore.ListDerivedFromAsync)
                ? ((Task<IReadOnlyList<ConclusionRecord>>)result!).ContinueWith(
                    read => (IReadOnlyList<ConclusionRecord>)[.. read.Result, .. _extra],
                    TaskContinuationOptions.ExecuteSynchronously)
                : result;
        }
    }
}
