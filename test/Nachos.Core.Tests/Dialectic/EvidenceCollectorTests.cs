using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Context;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class EvidenceCollectorTests
{
    private static JsonObject Args(string query) => new() { ["query"] = query };

    private static string[] ConclusionIds(EvidenceCollector evidence) => [.. evidence.ToEvidence().Conclusions.Select(c => c.Id)];

    private static string[] MessageIds(EvidenceCollector evidence) => [.. evidence.ToEvidence().Messages.Select(m => m.Id)];

    private static string[] CallNames(EvidenceCollector evidence) => [.. evidence.ToEvidence().ToolCalls.Select(c => c.ToolName)];

    [Fact]
    public async Task RecordsOnlyReturnedRows()
    {
        // Each large row alone fits MaxResultTokens; two do not, so the second is left out and the small one after it is not.
        var big = ContextKit.Words(BoundDialecticTool.MaxResultTokens * 2 / 3);
        var tool = new StubTool(DialecticToolNames.SearchConclusions, (_, _) => new ToolResult(
            [ToolKit.Conclusion("c1", big), ToolKit.Conclusion("c2", big)], [ToolKit.Message("m1")]));
        var context = ToolKit.Context();
        var bound = new BoundDialecticTool(tool, context, new WordCounter());

        context.Evidence.BeginRound();
        var result = await bound.InvokeAsync(new AIFunctionArguments { ["q"] = "tea" });
        context.Evidence.CommitRound();

        ToolKit.Ids(result, "conclusions").ShouldBe(["c1"]);
        ToolKit.Ids(result, "messages").ShouldBe(["m1"]);
        ConclusionIds(context.Evidence).ShouldBe(["c1"]);
        MessageIds(context.Evidence).ShouldBe(["m1"]);
        CallNames(context.Evidence).ShouldBe([DialecticToolNames.SearchConclusions]);
        context.Budget.ToolResultCut.ShouldBeFalse("MaxResultTokens, not the input budget, stopped the rows");
    }

    [Fact]
    public async Task FailedToolCall_NotRecorded()
    {
        var tool = new StubTool(DialecticToolNames.SearchConclusions,
            (_, _) => throw new ToolArgumentException("top_k must be from 1 to 25."));
        var context = ToolKit.Context();
        var bound = new BoundDialecticTool(tool, context, new WordCounter());

        context.Evidence.BeginRound();
        await bound.InvokeAsync(new AIFunctionArguments { ["top_k"] = 0 });
        context.Evidence.CommitRound();

        var evidence = context.Evidence.ToEvidence();
        evidence.ToolCalls.ShouldBeEmpty();
        evidence.Conclusions.ShouldBeEmpty();
        evidence.Messages.ShouldBeEmpty();
        context.Evidence.ReadNothing.ShouldBeTrue();
    }

    [Fact]
    public void DedupByIdInFirstReadOrder()
    {
        var evidence = new EvidenceCollector(null);

        evidence.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c2")), ToolKit.Projected(ToolKit.Conclusion("c1"))]);
        evidence.RecordMessages([ToolKit.Message("m2")]);
        evidence.BeginRound();
        evidence.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c1", "read again")), ToolKit.Projected(ToolKit.Conclusion("c3"))]);
        evidence.RecordMessages([ToolKit.Message("m1"), ToolKit.Message("m2"), ToolKit.Message("m1")]);
        evidence.CommitRound();

        ConclusionIds(evidence).ShouldBe(["c2", "c1", "c3"]);
        evidence.ToEvidence().Conclusions[1].Content.ShouldBe("likes tea", "the first read of an id is the one kept");
        MessageIds(evidence).ShouldBe(["m2", "m1"]);
    }

    [Fact]
    public void ToolCallsInCallOrder()
    {
        var evidence = new EvidenceCollector(null);
        var first = Args("first");

        evidence.BeginRound();
        evidence.RecordToolCall(DialecticToolNames.SearchConclusions, first);
        evidence.RecordToolCall(DialecticToolNames.GetReasoningChain, new JsonObject { ["conclusion_id"] = "c1" });
        evidence.CommitRound();
        evidence.BeginRound();
        evidence.RecordToolCall(DialecticToolNames.SearchMessages, Args("third"));
        evidence.CommitRound();
        first["query"] = "changed after it was recorded";

        var calls = evidence.ToEvidence().ToolCalls;
        calls.Select(c => c.ToolName).ShouldBe(
            [DialecticToolNames.SearchConclusions, DialecticToolNames.GetReasoningChain, DialecticToolNames.SearchMessages]);
        calls[0].ToolInput.ToJsonString().ShouldBe("""{"query":"first"}""");
        calls[1].ToolInput.ToJsonString().ShouldBe("""{"conclusion_id":"c1"}""");
    }

    [Fact]
    public void RecordToolCall_NullName_Throws()
    {
        var evidence = new EvidenceCollector(null);
        evidence.BeginRound();

        Should.Throw<ArgumentNullException>(() => evidence.RecordToolCall(null!, Args("tea"))).ParamName.ShouldBe("toolName");
        Should.Throw<ArgumentNullException>(() => evidence.RecordToolCall(DialecticToolNames.SearchMessages, null!));
    }

    [Fact]
    public void ReadNothing_FalseAfterARowOrACard()
    {
        var empty = new EvidenceCollector(null);
        empty.RecordToolCall(DialecticToolNames.SearchConclusions, Args("tea"));
        empty.ReadNothing.ShouldBeTrue("a call is not a read");

        var conclusion = new EvidenceCollector(null);
        conclusion.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c1"))]);
        conclusion.ReadNothing.ShouldBeFalse();

        var message = new EvidenceCollector(null);
        message.RecordMessages([ToolKit.Message("m1")]);
        message.ReadNothing.ShouldBeFalse();

        var card = new EvidenceCollector(null);
        card.RecordPeerCard();
        card.ReadNothing.ShouldBeFalse();

        var none = new EvidenceCollector(null);
        none.RecordConclusions([]);
        none.RecordMessages([]);
        none.ReadNothing.ShouldBeTrue();
    }

    [Fact]
    public void PeerCard_NotInEvidence()
    {
        var evidence = new EvidenceCollector("trace-1");

        evidence.RecordPeerCard();

        var wire = evidence.ToEvidence();
        wire.Conclusions.ShouldBeEmpty();
        wire.Messages.ShouldBeEmpty();
        wire.ToolCalls.ShouldBeEmpty();
        wire.ReasoningTraceId.ShouldBe("trace-1");
    }

    [Fact]
    public void DiscardedRound_KeepsExecutedCalls_DropsRows()
    {
        var evidence = new EvidenceCollector(null);
        evidence.BeginRound();
        evidence.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c1"))]);
        evidence.RecordToolCall(DialecticToolNames.SearchConclusions, Args("admitted"));
        evidence.CommitRound();

        evidence.BeginRound();
        evidence.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c2"))]);
        evidence.RecordMessages([ToolKit.Message("m1")]);
        evidence.RecordToolCall(DialecticToolNames.SearchMessages, Args("dropped"));
        evidence.DiscardRound();

        ConclusionIds(evidence).ShouldBe(["c1"]);
        MessageIds(evidence).ShouldBeEmpty();
        CallNames(evidence).ShouldBe([DialecticToolNames.SearchConclusions, DialecticToolNames.SearchMessages]);

        var onlyDropped = new EvidenceCollector(null);
        onlyDropped.BeginRound();
        onlyDropped.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c2"))]);
        onlyDropped.RecordToolCall(DialecticToolNames.SearchConclusions, Args("dropped"));
        onlyDropped.DiscardRound();

        onlyDropped.ReadNothing.ShouldBeTrue();
        CallNames(onlyDropped).ShouldBe([DialecticToolNames.SearchConclusions]);
        ConclusionIds(onlyDropped).ShouldBeEmpty();
    }

    [Fact]
    public void CommittedZeroRowCall_Listed_ReadNothingUnchanged()
    {
        var evidence = new EvidenceCollector(null);

        evidence.BeginRound();
        evidence.RecordConclusions([]);
        evidence.RecordToolCall(DialecticToolNames.SearchConclusions, Args("nothing matches"));
        evidence.CommitRound();

        CallNames(evidence).ShouldBe([DialecticToolNames.SearchConclusions]);
        evidence.ToEvidence().Conclusions.ShouldBeEmpty();
        evidence.ToEvidence().Messages.ShouldBeEmpty();
        evidence.ReadNothing.ShouldBeTrue();
    }

    [Fact]
    public void PendingRound_InvisibleUntilCommitted()
    {
        var evidence = new EvidenceCollector(null);

        evidence.BeginRound();
        evidence.RecordConclusions([ToolKit.Projected(ToolKit.Conclusion("c1"))]);
        evidence.RecordMessages([ToolKit.Message("m1")]);
        evidence.RecordToolCall(DialecticToolNames.SearchConclusions, Args("tea"));

        evidence.ReadNothing.ShouldBeTrue();
        evidence.ToEvidence().Conclusions.ShouldBeEmpty();
        evidence.ToEvidence().Messages.ShouldBeEmpty();
        evidence.ToEvidence().ToolCalls.ShouldBeEmpty();

        evidence.CommitRound();

        evidence.ReadNothing.ShouldBeFalse();
        ConclusionIds(evidence).ShouldBe(["c1"]);
        MessageIds(evidence).ShouldBe(["m1"]);
        CallNames(evidence).ShouldBe([DialecticToolNames.SearchConclusions]);
    }

    [Fact]
    public void RoundsDoNotNest()
    {
        var evidence = new EvidenceCollector(null);

        Should.Throw<InvalidOperationException>(evidence.CommitRound);
        Should.Throw<InvalidOperationException>(evidence.DiscardRound);
        evidence.BeginRound();
        Should.Throw<InvalidOperationException>(evidence.BeginRound);
    }

    [Fact]
    public void ToEvidence_MapsManifestFields()
    {
        var evidence = new EvidenceCollector("trace-7");
        var record = ToolKit.Conclusion("c1", "prefers green tea", ["p1", "p2"], ConclusionLevel.Deductive, "S2");
        var message = ToolKit.Message("m1", "I drink tea daily");

        evidence.RecordConclusions([new ProjectedConclusion(record, ["p1"])]);
        evidence.RecordMessages([message]);
        evidence.RecordToolCall(DialecticToolNames.SearchConclusions, Args("tea"));

        var wire = evidence.ToEvidence();
        var observation = wire.Conclusions.ShouldHaveSingleItem();
        observation.Id.ShouldBe("c1");
        observation.Content.ShouldBe("prefers green tea");
        observation.ObserverId.ShouldBe("bob");
        observation.ObservedId.ShouldBe("alice");
        observation.SessionId.ShouldBe("S2");
        observation.Level.ShouldBe(ConclusionLevelNames.Deductive);
        observation.SourceIds.ShouldBe(["p1"], "the projected premises, not the stored ones");
        observation.CreatedAt.ShouldBe(ToolKit.Instant);
        var reference = wire.Messages.ShouldHaveSingleItem();
        reference.Id.ShouldBe("m1");
        reference.SessionId.ShouldBe("S1");
        reference.PeerId.ShouldBe("alice");
        reference.CreatedAt.ShouldBe(ToolKit.Instant);
        var call = wire.ToolCalls.ShouldHaveSingleItem();
        call.ToolName.ShouldBe(DialecticToolNames.SearchConclusions);
        call.ToolInput.ToJsonString().ShouldBe("""{"query":"tea"}""");
        wire.ReasoningTraceId.ShouldBe("trace-7");

        wire.ToolCalls[0].ToolInput["query"] = "changed by a caller";
        evidence.ToEvidence().ToolCalls[0].ToolInput.ToJsonString().ShouldBe("""{"query":"tea"}""");
    }
}
