using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Dreaming;
using Nachos.Core.Dreaming.Tools;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>The agent-written card policy (§11.10, D19) and <c>update_peer_card</c>, its only user.</summary>
public sealed class PeerCardPolicyTests
{
    private static string[] Entries(int count) => [.. Enumerable.Range(1, count).Select(i => $"ATTRIBUTE: fact {i}")];

    /// <summary>
    /// Calls <c>update_peer_card</c> as the model would, with <paramref name="entries"/> as a JSON array, each entry citing a
    /// conclusion stated directly in <paramref name="f"/>, so only the card policy can reject it.
    /// </summary>
    private static async Task<string> UpdateAsync(MemoryFixture f, DreamStagedChanges staged, IReadOnlyList<string> entries)
    {
        var source = await f.AddAsync("alice goes by Ally and is vegetarian");
        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            DreamArgs.CardCiting(source.PublicId, [.. entries]).ToJsonString())!;
        var tool = new UpdatePeerCardTool(f.Conclusions, DreamToolKit.Context(), staged);
        return (await tool.InvokeAsync(new AIFunctionArguments(arguments))).ShouldBeOfType<string>();
    }

    [Fact]
    public void AgentCardCapsAtFortyEntries()
    {
        PeerCardPolicy.Validate(Entries(40)).ShouldBeNull();

        PeerCardPolicy.Validate(Entries(41)).ShouldNotBeNull().ShouldContain("40");
    }

    [Fact]
    public async Task EveryEntryNeedsACategoryPrefix()
    {
        PeerCardPolicy.Validate(
            ["IDENTITY: goes by Ally", "ATTRIBUTE: vegetarian", "RELATIONSHIP: sister of Bea", "INSTRUCTION: keep answers short"])
            .ShouldBeNull();

        string[] invalid =
        [
            "goes by Ally",
            "identity: goes by Ally",
            "NAME: Ally",
            " IDENTITY: goes by Ally",
            "IDENTITY: goes by Ally ",
            "",
            "   ",
            "IDENTITY:",
            "IDENTITY:   ",
        ];
        foreach (var entry in invalid)
        {
            PeerCardPolicy.Validate(["ATTRIBUTE: vegetarian", entry]).ShouldNotBeNull($"'{entry}'");
        }

        // The tool answers a violation with the reason, as an error the model can act on, and stages nothing.
        using var f = await new MemoryFixture().SeedAsync();
        var staged = new DreamStagedChanges();
        var result = await UpdateAsync(f, staged, ["ATTRIBUTE: vegetarian", "goes by Ally"]);
        result.ShouldBe(BoundDialecticTool.ErrorResult(PeerCardPolicy.Validate(["ATTRIBUTE: vegetarian", "goes by Ally"])!));
        staged.CardEntries.ShouldBeNull();
        Should.Throw<ArgumentException>(() => staged.SetCard(["goes by Ally"], []));
        staged.CardEntries.ShouldBeNull();

        // A valid card is staged whole, replacing an earlier one.
        await UpdateAsync(f, staged, ["IDENTITY: goes by Ally"]);
        JsonNode.Parse(await UpdateAsync(f, staged, ["IDENTITY: goes by Ally", "ATTRIBUTE: vegetarian"]))!["error"].ShouldBeNull();
        staged.CardEntries.ShouldBe(["IDENTITY: goes by Ally", "ATTRIBUTE: vegetarian"]);
    }

    [Fact]
    public void DuplicateEntriesRejected()
    {
        PeerCardPolicy.Validate(["ATTRIBUTE: vegetarian", "ATTRIBUTE: vegan"]).ShouldBeNull();

        PeerCardPolicy.Validate(["ATTRIBUTE: vegetarian", "IDENTITY: goes by Ally", "ATTRIBUTE: vegetarian"])
            .ShouldNotBeNull().ShouldContain("duplicate");
    }

    [Fact]
    public async Task EmptyCardIsValid()
    {
        PeerCardPolicy.Validate([]).ShouldBeNull();

        using var f = await new MemoryFixture().SeedAsync();
        var staged = new DreamStagedChanges();
        JsonNode.Parse(await UpdateAsync(f, staged, []))!["error"].ShouldBeNull();
        staged.CardEntries.ShouldNotBeNull().ShouldBeEmpty();
    }
}
