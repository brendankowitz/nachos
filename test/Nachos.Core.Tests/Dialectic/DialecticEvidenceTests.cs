using System.Diagnostics;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

public sealed class DialecticEvidenceTests
{
    private static readonly JsonObject Tea = new() { ["q"] = "tea" };

    [Fact]
    public async Task Allowlisted_EvidenceConfined()
    {
        using var f = await new DialecticFixture().SeedAsync();
        var inS1 = await f.Memory.AddAsync("likes tea", session: "S1");
        await f.Memory.AddAsync("likes coffee", session: "S2");
        await f.Memory.AddAsync("likes nothing in particular", session: null);
        await f.Memory.InsertAsync("is a tea person", [inS1.PublicId]);
        await f.SetCardAsync("drinks tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([inS1.PublicId]);
        answer.Evidence.Conclusions.ShouldAllBe(c => c.SessionId == "S1" && c.Level == ConclusionLevelNames.Explicit);
        answer.Evidence.Messages.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldHaveSingleItem().ToolName.ShouldBe(DialecticToolNames.SearchMessages);
    }

    [Fact]
    public async Task PrefetchedRows_Listed()
    {
        using var f = await new DialecticFixture { WithEmbeddings = false }.SeedAsync();
        var first = await f.Memory.AddAsync("likes tea");
        var second = await f.Memory.AddAsync("lives in Paris");
        var deduced = await f.Memory.InsertAsync("is a tea person", [first.PublicId]);
        f.Chat.EnqueueText("tea");

        var answer = await f.AnswerAsync();

        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([second.PublicId, first.PublicId, deduced.PublicId]);
        answer.Evidence.Conclusions[^1].SourceIds.ShouldBe([first.PublicId]);
        answer.Evidence.Conclusions[^1].Level.ShouldBe(ConclusionLevelNames.Deductive);
        answer.Evidence.ToolCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ToolCallsSuccessfulOnly()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Tools.AddRange([
            new StubTool(DialecticToolNames.SearchMessages, (_, _) => new ToolResult([], [ToolKit.Message("m1", "I drink tea")])),
            new StubTool(DialecticToolNames.GrepMessages, (_, _) => throw new ToolArgumentException("pattern is required.")),
        ]);
        f.Chat.EnqueueToolCalls(
                (DialecticToolNames.GrepMessages, new JsonObject()),
                (DialecticToolNames.SearchMessages, Tea),
                (DialecticToolNames.GetMessagesByDateRange, new JsonObject()))
            .EnqueueText("tea");

        var answer = await f.AnswerAsync();

        var call = answer.Evidence.ToolCalls.ShouldHaveSingleItem();
        call.ToolName.ShouldBe(DialecticToolNames.SearchMessages);
        call.ToolInput.ToJsonString().ShouldBe("""{"q":"tea"}""");
        answer.Evidence.Messages.Select(m => m.Id).ShouldBe(["m1"]);
    }

    [Fact]
    public async Task NotRequested_Omitted()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueText("tea").EnqueueText("tea").EnqueueStream("tea").EnqueueStream("tea");
        var service = f.CreateNachosService();

        (await service.ChatAsync(MemoryFixture.W, "bob", DialecticFixture.Ask(includeEvidence: false))).Evidence.ShouldBeNull();
        var asked = await service.ChatAsync(MemoryFixture.W, "bob", DialecticFixture.Ask(includeEvidence: true));
        asked.Evidence.ShouldNotBeNull().Conclusions.ShouldHaveSingleItem();

        var omitted = await Frames(service.StreamChatAsync(MemoryFixture.W, "bob", DialecticFixture.Ask(includeEvidence: false)));
        omitted[^1].Done.ShouldBeTrue();
        omitted.ShouldAllBe(frame => frame.Evidence == null);
        var streamed = await Frames(service.StreamChatAsync(MemoryFixture.W, "bob", DialecticFixture.Ask(includeEvidence: true)));
        streamed[^1].Evidence.ShouldNotBeNull().Conclusions.ShouldHaveSingleItem();
        streamed[..^1].ShouldAllBe(frame => frame.Evidence == null);
    }

    [Fact]
    public async Task TraceId_IsActivityTraceId()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea");
        f.Chat.EnqueueText("tea").EnqueueText("tea");
        var chats = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DialecticTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (chats)
                {
                    chats.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("test-request").SetIdFormat(ActivityIdFormat.W3C).Start();

        var answer = await f.AnswerAsync();

        var traceId = parent.TraceId.ToHexString();
        answer.Evidence.ReasoningTraceId.ShouldBe(traceId);
        lock (chats)
        {
            chats.ShouldContain(a => a.OperationName == "nachos.dialectic.chat" && a.TraceId.ToHexString() == traceId);
        }

        parent.Stop();
        Activity.Current = null;
        (await f.AnswerAsync()).Evidence.ReasoningTraceId.ShouldNotBe(traceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CardOnly_NoToolCalls_EvidenceListsEmpty(bool structured)
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.SetCardAsync("drinks tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueText("from the card");
        if (structured)
        {
            f.Chat.EnqueueText("""{"drink":"tea"}""");
        }

        var answer = await f.AnswerAsync(DialecticFixture.Ask(responseFormat: structured ? DialecticFixture.DrinkSchema() : null));

        answer.Content.ShouldBe(structured ? """{"drink":"tea"}""" : "from the card");
        f.Chat.Requests.Count.ShouldBe(structured ? 2 : 1);
        answer.Evidence.Conclusions.ShouldBeEmpty();
        answer.Evidence.Messages.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CardOnly_ZeroRowToolCall_CallListed()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.SetCardAsync("drinks tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea).EnqueueText("from the card");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBe("from the card");
        answer.Evidence.ToolCalls.ShouldHaveSingleItem().ToolName.ShouldBe(DialecticToolNames.SearchMessages);
        answer.Evidence.Conclusions.ShouldBeEmpty();
        answer.Evidence.Messages.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalZeroRowRound_ContentNull_CallListed(bool stream)
    {
        using var f = await new DialecticFixture().SeedAsync();
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueToolCall(DialecticToolNames.SearchMessages, Tea);
        var ask = DialecticFixture.Ask(level: "minimal");

        Nachos.Abstractions.Contracts.Evidence evidence;
        if (stream)
        {
            var frames = await f.StreamAsync(ask);
            var terminal = frames.ShouldHaveSingleItem();
            terminal.Done.ShouldBeTrue();
            evidence = terminal.Evidence.ShouldNotBeNull();
        }
        else
        {
            var answer = await f.AnswerAsync(ask);
            answer.Content.ShouldBeNull();
            evidence = answer.Evidence;
        }

        f.Chat.Requests.ShouldHaveSingleItem().Options!.Tools.ShouldNotBeNull();
        evidence.ToolCalls.ShouldHaveSingleItem().ToolName.ShouldBe(DialecticToolNames.SearchMessages);
        evidence.Conclusions.ShouldBeEmpty();
        evidence.Messages.ShouldBeEmpty();
    }

    private static async Task<List<Nachos.Abstractions.Contracts.DialecticStreamFrame>> Frames(
        IAsyncEnumerable<Nachos.Abstractions.Contracts.DialecticStreamFrame> stream)
    {
        var frames = new List<Nachos.Abstractions.Contracts.DialecticStreamFrame>();
        await foreach (var frame in stream)
        {
            frames.Add(frame);
        }

        return frames;
    }
}
