using Shouldly;

namespace Nachos.DocsGen.Tests;

public sealed class DreamOptionsReferenceTests
{
    [Fact]
    public void OptionsReferenceRendersEveryDreamKeyWithItsSummary()
    {
        var options = OptionsReference.Render(Inputs.Parse(
            ["--configuration", RealProducerTests.Configuration, "--root", RealProducerTests.Root]));

        // `Dream` is the deployment section of the dreamer (DreamOptions); `Nachos:Dream` is the deployment default of the per-resource dream configuration.
        var rows = options.Split('\n')
            .Where(line => line.StartsWith("| `Dream:", StringComparison.Ordinal))
            .Select(line => line.Split('|').Select(cell => cell.Trim()).ToArray())
            .ToDictionary(cells => cells[1].Trim('`'), cells => cells);

        rows.Keys.Order(StringComparer.Ordinal).ShouldBe(
            [
                "Dream:CandidateBatchSize",
                "Dream:IdleMinutes",
                "Dream:MaxCardRemovalsPerRun",
                "Dream:MaxDeletionsPerSpecialist",
                "Dream:MaxInputTokens",
                "Dream:MaxTargetsPerReplacement",
                "Dream:MaxToolCallsPerRound",
                "Dream:MaxToolRounds",
                "Dream:MinIntervalHours",
                "Dream:MinNewExplicit",
                "Dream:ScanIntervalSeconds",
            ]);
        foreach (var (path, cells) in rows)
        {
            cells[2].ShouldBe("`int`", path);
            cells[4].ShouldNotBeEmpty(path);
            cells[4].ShouldNotContain("No member XML summary", customMessage: path);
        }

        options.ShouldContain("`DreamOptions` — `Dream`");
    }
}
