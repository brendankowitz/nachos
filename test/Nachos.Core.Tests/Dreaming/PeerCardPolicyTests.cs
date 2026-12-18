using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Dreaming;
using Nachos.Core.Dreaming.Tools;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>The agent-written card policy (§11.10, D19) and <c>update_peer_card</c>, its only user.</summary>
public sealed class PeerCardPolicyTests
{
    private static string[] Entries(int count) => [.. Enumerable.Range(1, count).Select(i => $"ATTRIBUTE: fact {i}")];

    /// <summary>Calls <c>update_peer_card</c> as the model would, with <paramref name="entries"/> as a JSON array.</summary>
    private static async Task<string> UpdateAsync(DreamStagedChanges staged, IReadOnlyList<string> entries)
    {
        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            new JsonObject { ["entries"] = new JsonArray([.. entries.Select(e => JsonValue.Create(e))]) }.ToJsonString())!;
        return (await new UpdatePeerCardTool(staged).InvokeAsync(new AIFunctionArguments(arguments))).ShouldBeOfType<string>();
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
        var staged = new DreamStagedChanges();
        var result = await UpdateAsync(staged, ["ATTRIBUTE: vegetarian", "goes by Ally"]);
        result.ShouldBe(BoundDialecticTool.ErrorResult(PeerCardPolicy.Validate(["ATTRIBUTE: vegetarian", "goes by Ally"])!));
        staged.CardEntries.ShouldBeNull();
        Should.Throw<ArgumentException>(() => staged.SetCard(["goes by Ally"]));
        staged.CardEntries.ShouldBeNull();

        // A valid card is staged whole, replacing an earlier one.
        await UpdateAsync(staged, ["IDENTITY: goes by Ally"]);
        JsonNode.Parse(await UpdateAsync(staged, ["IDENTITY: goes by Ally", "ATTRIBUTE: vegetarian"]))!["error"].ShouldBeNull();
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

        var staged = new DreamStagedChanges();
        JsonNode.Parse(await UpdateAsync(staged, []))!["error"].ShouldBeNull();
        staged.CardEntries.ShouldNotBeNull().ShouldBeEmpty();
    }
}
