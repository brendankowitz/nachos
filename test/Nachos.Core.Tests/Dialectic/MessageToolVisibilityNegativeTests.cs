using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>Review Focus 1: a message tool never returns a message outside the observer's perspective or the policy (D8).</summary>
public sealed class MessageToolVisibilityNegativeTests
{
    public static TheoryData<string> Tools() => new(
        DialecticToolNames.SearchMessages,
        DialecticToolNames.GrepMessages,
        DialecticToolNames.GetMessagesByDateRange,
        DialecticToolNames.SearchMessagesTemporal,
        DialecticToolNames.GetConclusionContext);

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task MessageTools_NeverReturnOutsideObserverPerspective(string name)
    {
        using var f = await new MemoryFixture().SeedAsync();
        // bob observes; S3 is alice's before bob joins and after he leaves, and bob never joins S4.
        var alone = new Dictionary<string, SessionPeerConfig> { ["alice"] = new() };
        await f.Store.Sessions.GetOrCreateAsync(MemoryFixture.W, "S3", null, null, alone, default);
        await f.Store.Sessions.GetOrCreateAsync(MemoryFixture.W, "S4", null, null, alone, default);
        var beforeJoin = await f.PostAsync("alice", "zebra before bob joined", session: "S3");
        await f.Store.Sessions.AddPeersAsync(MemoryFixture.W, "S3",
            new Dictionary<string, SessionPeerConfig> { ["bob"] = new() }, default);
        var seen = await f.PostAsync("alice", "zebra while bob is a member", session: "S3");
        var own = await f.PostAsync("bob", "zebra from bob himself", session: "S3");
        await f.Store.Sessions.RemovePeersAsync(MemoryFixture.W, "S3", ["bob"], default);
        var afterLeave = await f.PostAsync("alice", "zebra after bob left", session: "S3");
        var never = await f.PostAsync("alice", "zebra where bob never was", session: "S4");
        MessageRecord[] all = [beforeJoin, seen, own, afterLeave, never];
        var (tool, arguments) = await CaseAsync(f, name, all, "S3");

        var result = await MessageToolKit.InvokeAsync(tool, arguments);

        MessageToolKit.Ids(result).ShouldBe([seen.PublicId, own.PublicId], ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task MessageTools_InAScopesView_ReadOnlyItsSessions(string name)
    {
        using var f = await new MemoryFixture().SeedAsync();
        var inS1 = await f.PostAsync("alice", "zebra in S1");
        var inS2 = await f.PostAsync("alice", "zebra in S2", session: "S2");
        await f.Store.Scopes.GetOrCreateAsync(MemoryFixture.W, "team", null, CancellationToken.None);
        await f.Store.Scopes.AddSessionsAsync(MemoryFixture.W, "team", ["S1"], CancellationToken.None);
        var (tool, arguments) = await CaseAsync(f, name, [inS1, inS2], "S1");
        if (name == DialecticToolNames.GetConclusionContext)
        {
            // The view shows only what the scope's own observer holds.
            var held = await f.Store.Conclusions.InsertAsync(MemoryFixture.W,
                [new NewConclusion("scope.team", "alice", "S1", ConclusionLevel.Explicit, "alice mentions zebras", null, [],
                    new JsonObject { ["source_message_ids"] = new JsonArray(inS1.PublicId, inS2.PublicId) })],
                CancellationToken.None);
            arguments["conclusion_id"] = held[0].PublicId;
        }

        var context = ToolKit.Context(VisibilityPolicy.ForScope("team")) with { ObserverName = "scope.team" };
        var result = await tool.InvokeAsync(context, arguments, CancellationToken.None);

        MessageToolKit.Ids(result).ShouldBe([inS1.PublicId]);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task MessageTools_ConfinedToAllowlist(string name)
    {
        using var f = await new MemoryFixture().SeedAsync();
        var inS1 = await f.PostAsync("alice", "zebra in S1");
        var inS2 = await f.PostAsync("alice", "zebra in S2", session: "S2");
        var (tool, arguments) = await CaseAsync(f, name, [inS1, inS2], "S1");

        var allowlisted = await MessageToolKit.InvokeAsync(tool, arguments, VisibilityPolicy.Create(["S1"]));
        var unrestricted = await MessageToolKit.InvokeAsync(tool, arguments);

        MessageToolKit.Ids(allowlisted).ShouldBe([inS1.PublicId]);
        MessageToolKit.Ids(unrestricted).ShouldBe([inS1.PublicId, inS2.PublicId], ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task EmptyAllowlist_ReadsNothing(string name)
    {
        using var f = await new MemoryFixture().SeedAsync();
        var inS1 = await f.PostAsync("alice", "zebra in S1");
        var (tool, arguments) = await CaseAsync(f, name, [inS1], "S1");
        var nothing = VisibilityPolicy.Create([]);

        if (name == DialecticToolNames.GetConclusionContext)
        {
            // Nothing is readable, so the conclusion is reported as missing.
            await Should.ThrowAsync<ToolArgumentException>(() => MessageToolKit.InvokeAsync(tool, arguments, nothing));
        }
        else
        {
            (await MessageToolKit.InvokeAsync(tool, arguments, nothing)).Messages.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task ConclusionContext_SourceIdsProjected()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var source = await f.PostAsync("alice", "I drink tea every day");
        var premise = await f.AddAsync("alice drinks tea");
        var foreign = await f.AddAsync("bob drinks tea too", observer: "alice", observed: "bob");
        var conclusion = await MessageToolKit.ConcludeAsync(f, "alice is a tea person", [source.PublicId],
            level: ConclusionLevel.Deductive, sourceIds: [premise.PublicId, foreign.PublicId, "deleted-premise"]);
        var tool = MessageToolKit.ConclusionContext(f);
        var context = ToolKit.Context();

        var result = await tool.InvokeAsync(context, new JsonObject { ["conclusion_id"] = conclusion.PublicId }, default);
        var bound = await new BoundDialecticTool(tool, context, f.TokenCounter).InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["conclusion_id"] = conclusion.PublicId }));

        result.Conclusions.ShouldHaveSingleItem().SourceIds.ShouldBe([premise.PublicId]);
        var text = bound.ShouldBeOfType<string>();
        text.ShouldNotContain(foreign.PublicId);
        text.ShouldNotContain("deleted-premise");
        text.ShouldNotContain("source_message_ids");
        context.Evidence.ToEvidence().Conclusions.ShouldHaveSingleItem().SourceIds.ShouldBe([premise.PublicId]);
    }

    /// <summary>
    /// A source the observer did not see contributes no window, even though a message bob did see is within its radius;
    /// that message is returned only as part of a visible source's window.
    /// </summary>
    [Fact]
    public async Task ConclusionContext_HiddenSource_NoWindowAroundIt()
    {
        using var f = await new MemoryFixture().SeedAsync();
        await f.Store.Sessions.GetOrCreateAsync(MemoryFixture.W, "S3", null, null,
            new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }, default);
        var hidden = await f.PostAsync("alice", "said before bob joined", session: "S3");
        await f.Store.Sessions.AddPeersAsync(MemoryFixture.W, "S3",
            new Dictionary<string, SessionPeerConfig> { ["bob"] = new() }, default);
        var neighbour = await f.PostAsync("alice", "said right after bob joined", session: "S3");
        var tool = MessageToolKit.ConclusionContext(f);
        var hiddenOnly = await MessageToolKit.ConcludeAsync(f, "alice speaks before bob", [hidden.PublicId]);
        var both = await MessageToolKit.ConcludeAsync(f, "alice speaks around bob", [hidden.PublicId, neighbour.PublicId]);

        var fromHidden = await MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = hiddenOnly.PublicId, ["radius"] = 5 });
        var fromBoth = await MessageToolKit.InvokeAsync(tool, new() { ["conclusion_id"] = both.PublicId, ["radius"] = 5 });

        neighbour.Seq.ShouldBe(hidden.Seq + 1);
        fromHidden.Conclusions.ShouldHaveSingleItem().PublicId.ShouldBe(hiddenOnly.PublicId);
        fromHidden.Messages.ShouldBeEmpty();
        MessageToolKit.Ids(fromBoth).ShouldBe([neighbour.PublicId]);
    }

    /// <summary>Under a session allowlist, the premises the evidence lists are only those the allowlist leaves visible.</summary>
    [Fact]
    public async Task ConclusionContext_SourceIdsProjectedUnderAllowlist()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var source = await f.PostAsync("alice", "I drink tea every day");
        var inS1 = await f.AddAsync("alice drinks tea");
        var inS2 = await f.AddAsync("alice drinks tea at work", session: "S2");
        var deduced = await f.AddAsync("alice drinks tea daily", level: ConclusionLevel.Deductive);
        // An explicit conclusion in S1 stays readable under the allowlist, so only its premises are narrowed.
        var conclusion = await MessageToolKit.ConcludeAsync(f, "alice is a tea person", [source.PublicId],
            sourceIds: [inS1.PublicId, inS2.PublicId, deduced.PublicId]);
        var tool = MessageToolKit.ConclusionContext(f);
        var arguments = new JsonObject { ["conclusion_id"] = conclusion.PublicId };

        var allowlisted = await MessageToolKit.InvokeAsync(tool, arguments, VisibilityPolicy.Create(["S1"]));
        var unrestricted = await MessageToolKit.InvokeAsync(tool, arguments);

        allowlisted.Conclusions.ShouldHaveSingleItem().SourceIds.ShouldBe([inS1.PublicId]);
        unrestricted.Conclusions.ShouldHaveSingleItem().SourceIds
            .ShouldBe([inS1.PublicId, inS2.PublicId, deduced.PublicId], ignoreOrder: true);
    }

    /// <summary>
    /// The tool <paramref name="name"/> asked for every message of <paramref name="messages"/>: each contains "zebra",
    /// and <c>get_conclusion_context</c> reads a conclusion, stated in <paramref name="conclusionSession"/>, citing them all.
    /// </summary>
    private static async Task<(IDialecticTool Tool, JsonObject Arguments)> CaseAsync(
        MemoryFixture f, string name, IReadOnlyList<MessageRecord> messages, string conclusionSession) => name switch
    {
        DialecticToolNames.SearchMessages =>
            (MessageToolKit.SearchMessages(f), new JsonObject { ["query"] = "zebra", ["limit"] = 25 }),
        DialecticToolNames.GrepMessages =>
            (MessageToolKit.GrepMessages(f), new JsonObject { ["text"] = "zebra", ["limit"] = 25 }),
        DialecticToolNames.GetMessagesByDateRange =>
            (MessageToolKit.DateRange(f), new JsonObject { ["after"] = "2000-01-01", ["limit"] = 25 }),
        DialecticToolNames.SearchMessagesTemporal =>
            (MessageToolKit.Temporal(f), new JsonObject { ["query"] = "zebra", ["after"] = "2000-01-01", ["limit"] = 25 }),
        DialecticToolNames.GetConclusionContext =>
            (MessageToolKit.ConclusionContext(f), new JsonObject
            {
                ["conclusion_id"] = (await MessageToolKit.ConcludeAsync(f, "alice mentions zebras",
                    [.. messages.Select(m => m.PublicId)], session: conclusionSession)).PublicId,
                ["radius"] = 5,
            }),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };
}
