using Nachos.Core.Dreaming;
using Nachos.Core.Memory;
using Nachos.Core.Tests.Memory;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

/// <summary>Every dream read goes through the run's <see cref="VisibilityPolicy"/>, as the observer (§11.8, M4 D8).</summary>
public sealed class DreamToolsVisibilityTests
{
    [Fact]
    public async Task EveryReadToolFiltersThroughPolicy()
    {
        using var f = await new MemoryFixture().SeedAsync();
        var memory = await DreamToolKit.SeedAsync(f);
        var onlyS1 = DreamToolKit.Context(policy: VisibilityPolicy.Create(["S1"], null));
        string[] allReads = [DreamToolNames.GetRecentConclusions, DreamToolNames.SearchConclusions, DreamToolNames.SearchMessages];

        foreach (var agent in DreamAgentLoop.Agents)
        {
            var tools = DreamToolKit.Tools(f, agent, onlyS1);
            var reads = tools.Select(tool => tool.Name).Where(allReads.Contains).ToList();
            reads.ShouldBe(agent == DreamAgentLoop.CardRefreshAgent ? allReads[1..] : allReads, ignoreOrder: false,
                $"{agent}'s read tools (D8)");
            foreach (var read in reads)
            {
                var result = await DreamToolKit.CallAsync(tools, read, read == DreamToolNames.GetRecentConclusions
                    ? []
                    : new() { ["query"] = "tea" });
                // Each tool returns what the policy shows (S1's explicit conclusion and message) and nothing else: not
                // S2's, not the unattributed one, not the deductive one.
                var rows = DreamToolKit.ConclusionIds(result).Concat(DreamToolKit.MessageIds(result)).ToArray();
                rows.ShouldBe([read == DreamToolNames.SearchMessages ? memory.MessageInS1.PublicId : memory.InS1.PublicId],
                    $"{agent}/{read}");
            }
        }
    }
}
