using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class ToolProjectionTests
{
    [Fact]
    public void Conclusion_OnlyModelFacingFields()
    {
        var record = ToolKit.Conclusion("c1", "prefers green tea", ["p1", "p2"], ConclusionLevel.Deductive, "S2");
        var projected = new ProjectedConclusion(record, ["p1"]);

        var row = ToolProjection.Conclusion(projected, includeSourceIds: false);
        var withPremises = ToolProjection.Conclusion(projected, includeSourceIds: true);

        row.Select(p => p.Key).ShouldBe(["id", "level", "content", "created_at", "session_id"]);
        row["id"]!.GetValue<string>().ShouldBe("c1");
        row["level"]!.GetValue<string>().ShouldBe(ConclusionLevelNames.Deductive);
        row["content"]!.GetValue<string>().ShouldBe("prefers green tea");
        row["created_at"]!.GetValue<DateTimeOffset>().ShouldBe(ToolKit.Instant);
        row["session_id"]!.GetValue<string>().ShouldBe("S2");
        withPremises.Select(p => p.Key).ShouldBe(["id", "level", "content", "created_at", "session_id", "source_ids"]);
        withPremises["source_ids"]!.ToJsonString().ShouldBe("""["p1"]""");
        withPremises.ToJsonString().ShouldNotContain("m-secret");
        ToolProjection.Conclusion(new ProjectedConclusion(record with { SessionName = null }, []), false)["session_id"].ShouldBeNull();
    }

    [Fact]
    public void Message_OnlyModelFacingFields()
    {
        var row = ToolProjection.Message(ToolKit.Message("m1", "I drink tea daily"));

        row.Select(p => p.Key).ShouldBe(["id", "session_id", "peer_id", "created_at", "content"]);
        row["id"]!.GetValue<string>().ShouldBe("m1");
        row["session_id"]!.GetValue<string>().ShouldBe("S1");
        row["peer_id"]!.GetValue<string>().ShouldBe("alice");
        row["created_at"]!.GetValue<DateTimeOffset>().ShouldBe(ToolKit.Instant);
        row["content"]!.GetValue<string>().ShouldBe("I drink tea daily");
        row.ToJsonString().ShouldNotContain("metadata-secret");
    }

    [Fact]
    public async Task ExcludedPremise_IdOmittedEverywhere()
    {
        using var fixture = await new MemoryFixture().SeedAsync();
        var kept = await fixture.InsertAsync("drinks tea", level: ConclusionLevel.Explicit);
        var otherCollection = await fixture.InsertAsync("bob thinks alice likes coffee", observer: "alice", observed: "bob",
            level: ConclusionLevel.Explicit);
        var otherSession = await fixture.InsertAsync("drinks matcha", session: "S2", level: ConclusionLevel.Explicit);
        var top = await fixture.InsertAsync("alice drinks tea every morning",
            [kept.PublicId, otherCollection.PublicId, otherSession.PublicId], level: ConclusionLevel.Explicit);
        string[] excluded = [otherCollection.PublicId, otherSession.PublicId];
        top.SourceIds.Count.ShouldBe(3, "the store kept every premise, so only the projection can leave them out");
        var allowlist = VisibilityPolicy.Create(["S1"], null);

        // The prompt rows.
        var prompt = await ToolProjection.ProjectAsync(fixture.Conclusions, ToolKit.Context(allowlist), [top], CancellationToken.None);
        prompt.ShouldHaveSingleItem().SourceIds.ShouldBe([kept.PublicId]);

        // A tool result and its evidence, for both conclusion tools.
        IDialecticTool[] tools = [new SearchConclusionsTool(fixture.Conclusions), new GetReasoningChainTool(fixture.Conclusions)];
        foreach (var tool in tools)
        {
            var context = ToolKit.Context(allowlist);
            var bound = new BoundDialecticTool(tool, context, fixture.TokenCounter);
            AIFunctionArguments arguments = tool.Name == DialecticToolNames.SearchConclusions
                ? new() { ["query"] = "tea", ["top_k"] = 25 }
                : new() { ["conclusion_id"] = top.PublicId };

            context.Evidence.BeginRound();
            var result = await bound.InvokeAsync(arguments);
            context.Evidence.CommitRound();

            ToolKit.Ids(result, "conclusions").ShouldContain(top.PublicId);
            var text = ModelInputRendering.ResultJson(result);
            excluded.ShouldAllBe(id => !text.Contains(id, StringComparison.Ordinal), $"{tool.Name} result");
            var evidence = context.Evidence.ToEvidence();
            evidence.Conclusions.Single(c => c.Id == top.PublicId).SourceIds.ShouldBe([kept.PublicId]);
            evidence.Conclusions.SelectMany(c => c.SourceIds.Append(c.Id)).ShouldAllBe(id => !excluded.Contains(id));
        }
    }
}
