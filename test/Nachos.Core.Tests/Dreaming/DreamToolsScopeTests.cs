using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dreaming;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>A manual dream's session scope narrows exactly two tools and never widens the policy (D29).</summary>
public sealed class DreamToolsScopeTests
{
    [Fact]
    public async Task SearchMessagesAndRecentConclusionsFilterBySession()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);

        var tools = DreamToolKit.Tools(f, DreamAgentLoop.DeductionAgent, DreamToolKit.Context(session: "S1"));

        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions))
            .ShouldBe([memory.InS1.PublicId]);
        DreamToolKit.MessageIds(await DreamToolKit.CallAsync(tools, DreamToolNames.SearchMessages, new() { ["query"] = "tea" }))
            .ShouldBe([memory.MessageInS1.PublicId]);
    }

    [Fact]
    public async Task UnscopedRunSeesAllVisibleSessions()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);

        var tools = DreamToolKit.Tools(f, DreamAgentLoop.InductionAgent, DreamToolKit.Context());

        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions))
            .ShouldBe([memory.Deductive.PublicId, memory.Unattributed.PublicId, memory.InS2.PublicId, memory.InS1.PublicId],
                "newest first, every session and level");
        DreamToolKit.MessageIds(await DreamToolKit.CallAsync(tools, DreamToolNames.SearchMessages, new() { ["query"] = "tea" }))
            .ShouldBe([memory.MessageInS1.PublicId, memory.MessageInS2.PublicId], ignoreOrder: true);
    }

    [Fact]
    public async Task OtherToolsStayUnscoped()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);
        var scoped = DreamToolKit.Context(session: "S1");

        foreach (var agent in DreamAgentLoop.Agents)
        {
            var tools = DreamToolKit.Tools(f, agent, scoped);
            DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.SearchConclusions,
                    new() { ["query"] = "tea", ["top_k"] = 25 }))
                .ShouldBe([memory.InS1.PublicId, memory.InS2.PublicId, memory.Unattributed.PublicId, memory.Deductive.PublicId],
                    ignoreOrder: true, $"{agent}: search_conclusions reads every session under a scope");
        }

        // Only the D8 tools of an agent are bound: a mutation tool outside its set, a read tool's name, or an unknown agent
        // is rejected rather than offered.
        var toolset = DreamToolKit.Toolset(f);
        var budget = new InputBudget(1_000_000);
        Should.Throw<ArgumentException>(() =>
            toolset.For(DreamAgentLoop.CardRefreshAgent, scoped, budget, [DreamToolKit.Stub(DreamToolNames.DeleteConclusions)]));
        Should.Throw<ArgumentException>(() =>
            toolset.For(DreamAgentLoop.DeductionAgent, scoped, budget, [DreamToolKit.Stub(DreamToolNames.SearchMessages)]));
        Should.Throw<ArgumentException>(() => toolset.For(DreamAgentLoop.DeductionAgent, scoped, budget,
            [DreamToolKit.Stub(DreamToolNames.UpdatePeerCard), DreamToolKit.Stub(DreamToolNames.UpdatePeerCard)]));
        Should.Throw<ArgumentException>(() => toolset.For("dream", scoped, budget, []));
        toolset.For(DreamAgentLoop.CardRefreshAgent, scoped, budget,
                [new UpdatePeerCardTool(f.Conclusions, scoped, new DreamStagedChanges())])
            .Select(tool => tool.Name)
            .ShouldBe([DreamToolNames.SearchConclusions, DreamToolNames.SearchMessages, DreamToolNames.UpdatePeerCard]);
    }

    [Fact]
    public async Task ScopedRunStillAppliesVisibilityPolicy()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);

        var both = DreamToolKit.Tools(f, DreamAgentLoop.DeductionAgent,
            DreamToolKit.Context(session: "S1", policy: VisibilityPolicy.Create(["S1", "S2"], null)));
        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(both, DreamToolNames.GetRecentConclusions))
            .ShouldBe([memory.InS1.PublicId]);
        DreamToolKit.MessageIds(await DreamToolKit.CallAsync(both, DreamToolNames.SearchMessages, new() { ["query"] = "tea" }))
            .ShouldBe([memory.MessageInS1.PublicId]);

        // The scope names a session the policy hides: the scope narrows, it never widens.
        var hidden = DreamToolKit.Tools(f, DreamAgentLoop.DeductionAgent,
            DreamToolKit.Context(session: "S1", policy: VisibilityPolicy.Create(["S2"], null)));
        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(hidden, DreamToolNames.GetRecentConclusions)).ShouldBeEmpty();
        DreamToolKit.MessageIds(await DreamToolKit.CallAsync(hidden, DreamToolNames.SearchMessages, new() { ["query"] = "tea" }))
            .ShouldBeEmpty();
        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(hidden, DreamToolNames.SearchConclusions, new() { ["query"] = "tea" }))
            .ShouldBe([memory.InS2.PublicId], "the unscoped tool still reads only what the policy shows");
    }
    [Fact]
    public async Task RecentConclusionsDefaultToTwentyCapAtFiftyAndFilterByLevel()
    {
        // Guard: get_recent_conclusions' limit defaults to 20 and accepts at most 50 (51 is an error the model can act on,
        // not clamped), and level keeps only that level; newest first throughout.
        using var f = await new MemoryFixture().SeedAsync();
        var explicitOnes = new List<ConclusionRecord>();
        for (var i = 0; i < 51; i++)
        {
            explicitOnes.Add(await f.AddAsync($"alice fact {i}"));
        }

        var deductive = await f.AddAsync("alice prefers tea to coffee", level: ConclusionLevel.Deductive);
        string[] newestExplicit = [.. explicitOnes.AsEnumerable().Reverse().Select(c => c.PublicId)];
        var tools = DreamToolKit.Tools(f, DreamAgentLoop.DeductionAgent, DreamToolKit.Context());

        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions))
            .ShouldBe([deductive.PublicId, .. newestExplicit[..19]]);
        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions, new() { ["limit"] = 50 }))
            .ShouldBe([deductive.PublicId, .. newestExplicit[..49]]);
        var tooMany = await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions, new() { ["limit"] = 51 });
        tooMany.Select(p => p.Key).ShouldBe(["error"]);
        tooMany["error"]!.GetValue<string>().ShouldBe("limit must be an integer from 1 to 50.");

        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions,
                new() { ["level"] = ConclusionLevelNames.Deductive }))
            .ShouldBe([deductive.PublicId]);
        DreamToolKit.ConclusionIds(await DreamToolKit.CallAsync(tools, DreamToolNames.GetRecentConclusions,
                new() { ["level"] = ConclusionLevelNames.Explicit, ["limit"] = 50 }))
            .ShouldBe(newestExplicit[..50]);
    }
}

/// <summary>
/// Dream tools over a <see cref="MemoryFixture"/>: bob dreams about alice in workspace W, whose sessions are S1 and S2.
/// </summary>
internal static class DreamToolKit
{
    public static DreamRequest Request(string? session = null, DreamType type = DreamType.Omni, bool rebuild = false) =>
        new(MemoryFixture.W, type, "bob", "alice", rebuild, session, DreamTrigger.Manual);

    public static DreamAgentContext Context(string? session = null, VisibilityPolicy? policy = null, PeerCardRecord? card = null) =>
        new(Request(session), card, policy ?? VisibilityPolicy.Unrestricted);

    public static DreamToolset Toolset(MemoryFixture f) => new(f.Conclusions, f.Search, f.TokenCounter, f.Embeddings);

    public static IReadOnlyList<AIFunction> Tools(MemoryFixture f, string agent, DreamAgentContext context) =>
        Toolset(f).For(agent, context, new InputBudget(1_000_000), []);

    /// <summary>Reads bob's recent conclusions about alice as the run of <paramref name="context"/> would.</summary>
    /// <returns><paramref name="context"/>, which now counts them as read.</returns>
    public static async Task<DreamAgentContext> ReadAsync(MemoryFixture f, DreamAgentContext context)
    {
        await CallAsync(Tools(f, DreamAgentLoop.DeductionAgent, context), DreamToolNames.GetRecentConclusions, new JsonObject { ["limit"] = 50 });
        return context;
    }

    /// <summary>A function with <paramref name="name"/> that answers <c>"ok"</c>.</summary>
    public static AIFunction Stub(string name) => new TestFunction(name, _ => "ok");

    /// <summary>Calls the one tool named <paramref name="name"/> with JSON arguments, as the model would, and parses its result.</summary>
    public static async Task<JsonObject> CallAsync(IReadOnlyList<AIFunction> tools, string name, JsonObject? arguments = null)
    {
        var tool = tools.Where(t => t.Name == name).ShouldHaveSingleItem($"the toolset offers {name}");
        var values = JsonSerializer.Deserialize<Dictionary<string, object?>>((arguments ?? []).ToJsonString())!;
        var result = await tool.InvokeAsync(new AIFunctionArguments(values));
        return JsonNode.Parse(result.ShouldBeOfType<string>())!.AsObject();
    }

    public static string[] ConclusionIds(JsonObject result) =>
        [.. result["conclusions"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    public static string[] MessageIds(JsonObject result) =>
        [.. result["messages"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    /// <summary>
    /// bob's memory of alice, oldest first: an explicit conclusion and a message about tea in each session, an explicit
    /// conclusion stated in no session, and a deductive one.
    /// </summary>
    public static async Task<SeededMemory> SeedAsync(MemoryFixture f)
    {
        var inS1 = await f.AddAsync("alice likes green tea", session: "S1");
        var inS2 = await f.AddAsync("alice likes black tea", session: "S2");
        var unattributed = await f.AddAsync("alice drinks tea every day", session: null);
        var deductive = await f.AddAsync("alice prefers tea to coffee", session: null, level: ConclusionLevel.Deductive);
        var messageInS1 = await f.PostAsync("alice", "green tea please", session: "S1");
        var messageInS2 = await f.PostAsync("alice", "black tea please", session: "S2");
        return new SeededMemory(inS1, inS2, unattributed, deductive, messageInS1, messageInS2);
    }

    public sealed record SeededMemory(
        ConclusionRecord InS1,
        ConclusionRecord InS2,
        ConclusionRecord Unattributed,
        ConclusionRecord Deductive,
        MessageRecord MessageInS1,
        MessageRecord MessageInS2);
}
