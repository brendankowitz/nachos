using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class GetReasoningChainToolTests
{
    private static JsonObject Args(string conclusionId, int? depth = null)
    {
        var arguments = new JsonObject { ["conclusion_id"] = conclusionId };
        if (depth is not null)
        {
            arguments["depth"] = depth;
        }

        return arguments;
    }

    private static Task<ToolResult> ChainAsync(MemoryFixture fixture, JsonObject arguments) =>
        new GetReasoningChainTool(fixture.Conclusions).InvokeAsync(ToolKit.Context(), arguments, CancellationToken.None);

    private static string[] Ids(ToolResult result) => [.. result.Conclusions.Select(c => c.PublicId)];

    private static IReadOnlyList<string> SourcesOf(ToolResult result, ConclusionRecord conclusion) =>
        result.Conclusions.Single(c => c.PublicId == conclusion.PublicId).SourceIds;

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
        ((JsonObject)result!)["conclusions"]![0]!["source_ids"]!.AsArray().ShouldBeEmpty();
        var text = ModelInputRendering.ResultJson(result);
        hidden.ShouldAllBe(id => !text.Contains(id, StringComparison.Ordinal));
        var observation = context.Evidence.ToEvidence().Conclusions.ShouldHaveSingleItem();
        observation.Id.ShouldBe(root.PublicId);
        observation.SourceIds.ShouldBeEmpty();
    }
}
