using System.Text.Json.Nodes;
using Nachos.Core.Dialectic.Tools;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>Review Focus 1: every chat input goes through the request's visibility policy.</summary>
public sealed class DialecticVisibilityNegativeTests
{
    [Fact]
    public async Task Allowlist_NoHigherLevelPrefetch()
    {
        using var f = await new DialecticFixture().SeedAsync();
        var stated = await f.Memory.AddAsync("likes tea", session: "S1");
        await f.Memory.InsertAsync("is a tea person", [stated.PublicId], session: "S1");
        f.Chat.EnqueueText("tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([stated.PublicId]);
        document["higher_level_conclusions"]!.AsArray().ShouldBeEmpty();
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([stated.PublicId]);
    }

    [Fact]
    public async Task Allowlist_NoCard()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea", session: "S1");
        await f.SetCardAsync("drinks tea");
        f.Chat.EnqueueText("tea");

        await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        document.ContainsKey("peer_card").ShouldBeTrue();
        document["peer_card"].ShouldBeNull();
    }

    [Fact]
    public async Task Allowlist_NoReasoningChainTool()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea", session: "S1");
        f.Tools.AddRange([new StubTool(DialecticToolNames.GetReasoningChain), new StubTool(DialecticToolNames.SearchMessages)]);
        f.Chat.EnqueueText("tea");

        await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        DialecticFixture.ToolNames(f.Chat.Requests.ShouldHaveSingleItem()).ShouldBe([DialecticToolNames.SearchMessages]);
    }

    [Fact]
    public async Task SessionId_IsAllowlist()
    {
        using var f = await new DialecticFixture().SeedAsync();
        var inS1 = await f.Memory.AddAsync("likes tea", session: "S1");
        await f.Memory.AddAsync("likes coffee", session: "S2");
        await f.Memory.InsertAsync("is a tea person", [inS1.PublicId], session: "S1");
        await f.SetCardAsync("drinks tea");
        f.Tools.AddRange([new StubTool(DialecticToolNames.GetReasoningChain), new StubTool(DialecticToolNames.SearchMessages)]);
        f.Chat.EnqueueText("tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        var document = DialecticFixture.Document(request);
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([inS1.PublicId]);
        document["higher_level_conclusions"]!.AsArray().ShouldBeEmpty();
        document["peer_card"].ShouldBeNull();
        document["session"]!.ToJsonString().ShouldBe("""{"id":"S1","messages":[]}""");
        DialecticFixture.ToolNames(request).ShouldBe([DialecticToolNames.SearchMessages]);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([inS1.PublicId]);
    }

    [Fact]
    public async Task EmptyAllowlist_ContentNull_NoModelCall()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea", session: "S1");
        await f.SetCardAsync("drinks tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));

        var answer = await f.AnswerAsync(DialecticFixture.Ask(filters: new JsonObject { ["session_id"] = new JsonArray() }));
        var frames = await f.StreamAsync(DialecticFixture.Ask(filters: new JsonObject { ["session_id"] = new JsonArray() }));

        answer.Content.ShouldBeNull();
        answer.Evidence.Conclusions.ShouldBeEmpty();
        answer.Evidence.Messages.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldBeEmpty();
        frames.ShouldHaveSingleItem().Done.ShouldBeTrue();
        f.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task NothingRead_ContentNull_NoSynthesis()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("bob's own fact", observer: "bob", observed: "bob");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueText("alice drinks tea, probably");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBeNull();
        f.Chat.Requests.ShouldHaveSingleItem().Options!.Tools.ShouldNotBeNull();
    }
}
