using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Nachos.DataLayer.InMemory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class GetReasoningChainToolTests
{
    private static JsonObject Args(string conclusionId, int? depth = null, string? direction = null)
    {
        var arguments = new JsonObject { ["conclusion_id"] = conclusionId };
        if (depth is not null)
        {
            arguments["depth"] = depth;
        }

        if (direction is not null)
        {
            arguments["direction"] = direction;
        }

        return arguments;
    }

    private static Task<ToolResult> ChainAsync(MemoryFixture fixture, JsonObject arguments) =>
        new GetReasoningChainTool(fixture.Conclusions).InvokeAsync(ToolKit.Context(), arguments, CancellationToken.None);

    private static string[] Ids(ToolResult result) => [.. result.Conclusions.Select(c => c.PublicId)];

    private static IReadOnlyList<string> SourcesOf(ToolResult result, ConclusionRecord conclusion) =>
        result.Conclusions.Single(c => c.PublicId == conclusion.PublicId).SourceIds;

    /// <summary>The chat is bob asking about alice: a conclusion that shares only one of the two names is not his to read.</summary>
    [Theory]
    [InlineData("bob", "bob")]
    [InlineData("alice", "alice")]
    public async Task ConclusionOfAnotherPair_IsUnavailableToBothTools(string observer, string observed)
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var other = await fixture.AddAsync("likes tea", observer: observer, observed: observed);
        IDialecticTool[] tools = [new GetReasoningChainTool(fixture.Conclusions), MessageToolKit.ConclusionContext(fixture)];

        foreach (var tool in tools)
        {
            var error = await Should.ThrowAsync<ToolArgumentException>(
                () => tool.InvokeAsync(ToolKit.Context(), Args(other.PublicId), CancellationToken.None));

            error.Message.ShouldBe($"No conclusion '{other.PublicId}' is available.", tool.Name);
        }
    }

    [Fact]
    public async Task ExplicitConclusion_ChainIsItself()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var conclusion = await fixture.AddAsync("alice likes tea");

        var result = await ChainAsync(fixture, Args(conclusion.PublicId));

        Ids(result).ShouldBe([conclusion.PublicId]);
        result.Conclusions[0].SourceIds.ShouldBeEmpty();
        result.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task WalksSourceIdsBreadthFirst()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var leaf1 = await fixture.InsertAsync("leaf 1", level: ConclusionLevel.Explicit);
        var leaf2 = await fixture.InsertAsync("leaf 2", level: ConclusionLevel.Explicit);
        var leaf3 = await fixture.InsertAsync("leaf 3", level: ConclusionLevel.Explicit);
        var middle1 = await fixture.InsertAsync("middle 1", [leaf1.PublicId, leaf2.PublicId]);
        var middle2 = await fixture.InsertAsync("middle 2", [leaf3.PublicId, leaf1.PublicId]);
        var root = await fixture.InsertAsync("root", [middle1.PublicId, middle2.PublicId], level: ConclusionLevel.Inductive);

        var result = await ChainAsync(fixture, Args(root.PublicId));

        Ids(result).ShouldBe([root.PublicId, middle1.PublicId, middle2.PublicId, leaf1.PublicId, leaf2.PublicId, leaf3.PublicId],
            "breadth-first, each premise once, in the order its first conclusion lists it");
        SourcesOf(result, root).ShouldBe([middle1.PublicId, middle2.PublicId]);
        SourcesOf(result, middle2).ShouldBe([leaf3.PublicId, leaf1.PublicId]);
        SourcesOf(result, leaf1).ShouldBeEmpty();
    }

    [Fact]
    public async Task DepthAndNodeCaps()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var leaf = await fixture.InsertAsync("leaf", level: ConclusionLevel.Explicit);
        var middle = await fixture.InsertAsync("middle", [leaf.PublicId]);
        var root = await fixture.InsertAsync("root", [middle.PublicId]);

        Ids(await ChainAsync(fixture, Args(root.PublicId, 1))).ShouldBe([root.PublicId, middle.PublicId]);
        var shallow = await ChainAsync(fixture, Args(root.PublicId, 1));
        SourcesOf(shallow, middle).ShouldBe([leaf.PublicId], "an unread premise's id is still a visible premise");
        Ids(await ChainAsync(fixture, Args(root.PublicId, 5))).ShouldBe([root.PublicId, middle.PublicId, leaf.PublicId]);

        var premises = new List<string>();
        for (var i = 0; i < 60; i++)
        {
            premises.Add((await fixture.InsertAsync($"premise {i}", level: ConclusionLevel.Explicit)).PublicId);
        }

        var wide = await fixture.InsertAsync("wide", premises);
        var capped = await ChainAsync(fixture, Args(wide.PublicId));
        Ids(capped).ShouldBe([wide.PublicId, .. premises.Take(GetReasoningChainTool.MaxConclusions - 1)]);

        foreach (var depth in new[] { 0, 6 })
        {
            await Should.ThrowAsync<ToolArgumentException>(() => ChainAsync(fixture, Args(root.PublicId, depth)));
        }
    }

    [Fact]
    public async Task OtherCollection_IsArgumentError()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var theirs = await fixture.AddAsync("bob likes coffee", observer: "alice", observed: "bob");

        var otherCollection = await Should.ThrowAsync<ToolArgumentException>(() => ChainAsync(fixture, Args(theirs.PublicId)));
        var missing = await Should.ThrowAsync<ToolArgumentException>(() => ChainAsync(fixture, Args("no-such-conclusion")));
        otherCollection.Message.Replace(theirs.PublicId, "<id>", StringComparison.Ordinal)
            .ShouldBe(missing.Message.Replace("no-such-conclusion", "<id>", StringComparison.Ordinal),
                "a conclusion in another collection reads exactly like a missing one");
        await Should.ThrowAsync<ToolArgumentException>(() => ChainAsync(fixture, new JsonObject()));
    }

    [Fact]
    public async Task CrossCollectionPremise_RowIdAndDescendantsOmitted()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var behind = await fixture.InsertAsync("alice drinks tea", level: ConclusionLevel.Explicit);
        var crossing = await fixture.InsertAsync("bob thinks alice drinks tea", [behind.PublicId], observer: "alice", observed: "bob");
        var root = await fixture.InsertAsync("alice likes tea", [crossing.PublicId]);
        string[] hidden = [crossing.PublicId, behind.PublicId];
        var context = ToolKit.Context();
        var bound = new BoundDialecticTool(new GetReasoningChainTool(fixture.Conclusions), context, fixture.TokenCounter);

        context.Evidence.BeginRound();
        var result = await bound.InvokeAsync(new AIFunctionArguments { ["conclusion_id"] = root.PublicId });
        context.Evidence.CommitRound();

        ToolKit.Ids(result, "conclusions").ShouldBe([root.PublicId]);
        ToolKit.Parse(result)["conclusions"]![0]!["source_ids"]!.AsArray().ShouldBeEmpty();
        var text = ModelInputRendering.ResultJson(result);
        hidden.ShouldAllBe(id => !text.Contains(id, StringComparison.Ordinal));
        var observation = context.Evidence.ToEvidence().Conclusions.ShouldHaveSingleItem();
        observation.Id.ShouldBe(root.PublicId);
        observation.SourceIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task EachPremiseAuthorizedAtMostOnce()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var behind = await fixture.InsertAsync("alice drinks tea", level: ConclusionLevel.Explicit);
        var crossing = await fixture.InsertAsync("bob thinks alice drinks tea", [behind.PublicId], observer: "alice", observed: "bob");
        var leaf = await fixture.InsertAsync("leaf", level: ConclusionLevel.Explicit);
        // middle cites the rejected premise again, and leaf, which only a deeper walk reads.
        var middle = await fixture.InsertAsync("middle", [crossing.PublicId, leaf.PublicId]);
        var root = await fixture.InsertAsync("root", [middle.PublicId, crossing.PublicId]);

        foreach (var depth in new[] { 1, 3 })
        {
            var reads = new List<string>();
            var conclusions = new ConclusionService(ConclusionReadSpy.Wrap(fixture.Store, reads));

            var result = await new GetReasoningChainTool(conclusions)
                .InvokeAsync(ToolKit.Context(), Args(root.PublicId, depth), CancellationToken.None);

            reads.GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty($"depth {depth}");
            Ids(result).ShouldBe(depth == 1 ? [root.PublicId, middle.PublicId] : [root.PublicId, middle.PublicId, leaf.PublicId]);
            SourcesOf(result, root).ShouldBe([middle.PublicId], "a rejected premise stays rejected");
            SourcesOf(result, middle).ShouldBe([leaf.PublicId], $"depth {depth}: a premise the walk did not reach is still read");
            reads.ShouldContain(leaf.PublicId);
        }
    }

    [Fact]
    public async Task DefaultDirectionIsPremisesAndUnchanged()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var premise = await fixture.InsertAsync("premise", level: ConclusionLevel.Explicit);
        var root = await fixture.InsertAsync("root", [premise.PublicId]);
        await fixture.InsertAsync("child", [root.PublicId]);

        // Guard (M5 Task 8): mutation — make the default direction "both" in GetReasoningChainTool.ReadDirection; the child
        // then joins the chain.
        Ids(await ChainAsync(fixture, Args(root.PublicId))).ShouldBe([root.PublicId, premise.PublicId]);
        Ids(await ChainAsync(fixture, Args(root.PublicId, direction: "premises"))).ShouldBe([root.PublicId, premise.PublicId]);
    }

    [Fact]
    public async Task DirectionIsAnOptionalEnumArgument()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var root = await fixture.InsertAsync("root", level: ConclusionLevel.Explicit);
        var tool = new GetReasoningChainTool(fixture.Conclusions);

        tool.ParametersSchema.GetProperty("properties").TryGetProperty("direction", out var direction).ShouldBeTrue("direction is in the schema");
        direction.GetProperty("enum").EnumerateArray().Select(v => v.GetString()).ShouldBe(["premises", "derived", "both"]);
        direction.GetProperty("default").GetString().ShouldBe("premises");
        tool.ParametersSchema.GetProperty("required").EnumerateArray().Select(v => v.GetString()).ShouldBe(["conclusion_id"]);

        foreach (var invalid in new JsonNode?[] { "sideways", "", "Derived", 1, true })
        {
            var arguments = new JsonObject { ["conclusion_id"] = root.PublicId, ["direction"] = invalid };
            await Should.ThrowAsync<ToolArgumentException>(
                () => tool.InvokeAsync(ToolKit.Context(), arguments, CancellationToken.None), $"direction {invalid?.ToJsonString()}");
        }
    }

    [Fact]
    public async Task DerivedDirectionWalksConclusionsFromPremise()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var leaf = await fixture.InsertAsync("leaf", level: ConclusionLevel.Explicit);
        var other = await fixture.InsertAsync("other", level: ConclusionLevel.Explicit);
        var first = await fixture.InsertAsync("first", [leaf.PublicId]);
        var unrelated = await fixture.InsertAsync("unrelated", [other.PublicId]);
        var second = await fixture.InsertAsync("second", [leaf.PublicId, other.PublicId]);
        var third = await fixture.InsertAsync("third", [first.PublicId], level: ConclusionLevel.Inductive);

        var result = await ChainAsync(fixture, Args(leaf.PublicId, direction: "derived"));

        Ids(result).ShouldBe([leaf.PublicId, first.PublicId, second.PublicId, third.PublicId],
            "the root, then the conclusions citing it, level by level, in insertion order");
        result.Conclusions.ShouldNotContain(c => c.PublicId == unrelated.PublicId);
        SourcesOf(result, first).ShouldBe([leaf.PublicId]);
        SourcesOf(result, second).ShouldBe([leaf.PublicId, other.PublicId], "a premise outside the chain is still a readable source");
        SourcesOf(result, third).ShouldBe([first.PublicId]);
        Ids(await ChainAsync(fixture, Args(first.PublicId, direction: "derived"))).ShouldBe([first.PublicId, third.PublicId],
            "the walk goes only forward from the requested conclusion");
        Ids(await ChainAsync(fixture, Args(third.PublicId, direction: "derived"))).ShouldBe([third.PublicId]);
    }

    [Fact]
    public async Task BothDirectionsDeduplicate()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var premise = await fixture.InsertAsync("premise", level: ConclusionLevel.Explicit);
        var root = await fixture.InsertAsync("root", [premise.PublicId]);
        ((InMemoryMemoryStore)fixture.Store).SeedConclusionSource(MemoryFixture.W, premise.PublicId, root.PublicId);
        var first = await fixture.InsertAsync("first", [root.PublicId]);
        // Cites the root and its premise, so more than one reverse link reaches it.
        var second = await fixture.InsertAsync("second", [root.PublicId, premise.PublicId]);
        // A diamond: both derived conclusions lead to it.
        var joined = await fixture.InsertAsync("joined", [first.PublicId, second.PublicId]);

        // Guard (M5 Task 8): mutation — the derived walk uses its own visited set seeded with the root
        var result = await ChainAsync(fixture, Args(root.PublicId, direction: "both"));

        Ids(result).ShouldBe([root.PublicId, premise.PublicId, first.PublicId, second.PublicId, joined.PublicId],
            "root, premise levels, then derived levels; every conclusion once");
        Ids(result).Count(id => id == premise.PublicId).ShouldBe(1);
        Ids(await ChainAsync(fixture, Args(root.PublicId, 1, "both")))
            .ShouldBe([root.PublicId, premise.PublicId, first.PublicId, second.PublicId], "depth bounds each walk");
        Ids(await ChainAsync(fixture, Args(root.PublicId, direction: "derived")))
            .ShouldBe([root.PublicId, premise.PublicId, first.PublicId, second.PublicId, joined.PublicId]);
    }

    [Fact]
    public async Task BothDirectionsShareTheConclusionCap()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var premises = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            premises.Add((await fixture.InsertAsync($"premise {i}", level: ConclusionLevel.Explicit)).PublicId);
        }

        var root = await fixture.InsertAsync("root", premises);
        var derived = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            derived.Add((await fixture.InsertAsync($"derived {i}", [root.PublicId])).PublicId);
        }

        Ids(await ChainAsync(fixture, Args(root.PublicId, direction: "both")))
            .ShouldBe([root.PublicId, .. premises, .. derived.Take(GetReasoningChainTool.MaxConclusions - 1 - premises.Count)]);
        Ids(await ChainAsync(fixture, Args(root.PublicId, direction: "derived")))
            .ShouldBe([root.PublicId, .. derived.Take(GetReasoningChainTool.MaxConclusions - 1)]);
    }

    [Fact]
    public async Task DerivedWalkRespectsDepthBound()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var leaf = await fixture.InsertAsync("leaf", level: ConclusionLevel.Explicit);
        var chain = new List<string> { leaf.PublicId };
        for (var i = 1; i <= 6; i++)
        {
            chain.Add((await fixture.InsertAsync($"link {i}", [chain[^1]])).PublicId);
        }

        foreach (var depth in new[] { 1, 2, 3, 5 })
        {
            Ids(await ChainAsync(fixture, Args(leaf.PublicId, depth, "derived"))).ShouldBe(chain.Take(depth + 1), $"depth {depth}");
        }

        Ids(await ChainAsync(fixture, Args(leaf.PublicId, direction: "derived"))).ShouldBe(chain.Take(4), "the default depth is 3");
        foreach (var depth in new[] { 0, 6 })
        {
            await Should.ThrowAsync<ToolArgumentException>(() => ChainAsync(fixture, Args(leaf.PublicId, depth, "derived")));
        }
    }

    /// <summary>Forwards every store call and records each conclusion id an authorized read asks for.</summary>
    public class ConclusionReadSpy : DispatchProxy
    {
        private object _target = null!;
        private IConclusionStore? _conclusions;
        private List<string> _reads = null!;

        internal static IMemoryStore Wrap(IMemoryStore store, List<string> reads)
        {
            var conclusions = Create<IConclusionStore, ConclusionReadSpy>();
            ((ConclusionReadSpy)(object)conclusions).Init(store.Conclusions, null, reads);
            var memory = Create<IMemoryStore, ConclusionReadSpy>();
            ((ConclusionReadSpy)(object)memory).Init(store, conclusions, reads);
            return memory;
        }

        private void Init(object target, IConclusionStore? conclusions, List<string> reads) =>
            (_target, _conclusions, _reads) = (target, conclusions, reads);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.DeclaringType == typeof(IMemoryStore) && targetMethod.Name == $"get_{nameof(IMemoryStore.Conclusions)}")
            {
                return _conclusions;
            }

            if (targetMethod.DeclaringType == typeof(IConclusionStore))
            {
                switch (targetMethod.Name)
                {
                    case nameof(IConclusionStore.GetAsync):
                        _reads.Add((string)args![1]!);
                        break;
                    case nameof(IConclusionStore.ListAsync):
                        Collect((FilterNode?)args![1]);
                        break;
                }
            }

            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private void Collect(FilterNode? node)
        {
            switch (node)
            {
                case FilterNode.And and:
                    and.Children.ToList().ForEach(Collect);
                    break;
                case FilterNode.Or or:
                    or.Children.ToList().ForEach(Collect);
                    break;
                case FilterNode.Not not:
                    not.Children.ToList().ForEach(Collect);
                    break;
                case FilterNode.Field { Column: FilterColumns.PublicId, Op: FilterOp.In } field:
                    _reads.AddRange(field.Value!.AsArray().Select(id => id!.GetValue<string>()));
                    break;
            }
        }
    }
}
