using Shouldly;

namespace Nachos.DocsGen.Tests;

public sealed class DialecticOptionsReferenceTests
{
    [Fact]
    public void OptionsReference_RendersEveryDialecticKeyWithItsSummary()
    {
        var options = OptionsReference.Render(Inputs.Parse(
            ["--configuration", RealProducerTests.Configuration, "--root", RealProducerTests.Root]));

        var rows = options.Split('\n')
            .Where(line => line.StartsWith("| `Nachos:Dialectic:", StringComparison.Ordinal))
            .Select(line => line.Split('|').Select(cell => cell.Trim()).ToArray())
            .ToDictionary(cells => cells[1].Trim('`'), cells => cells);

        rows["Nachos:Dialectic:Levels:Low:Tools"][2].ShouldBe("`string[]?`");
        rows["Nachos:Dialectic:Levels:Low:Profile"][2].ShouldBe("`string?`");
        rows["Nachos:Dialectic:Levels:Low:MaxOutputTokens"][2].ShouldBe("`int?`");
        rows["Nachos:Dialectic:MaxInputTokens"][4].ShouldContain("not the provider's tokenization");
        // Five levels of four keys, and the three scalar settings of the section itself.
        rows.Count.ShouldBe(5 * 4 + 3);
        foreach (var (path, cells) in rows)
        {
            cells[4].ShouldNotBeEmpty(path);
            cells[4].ShouldNotContain("No member XML summary", customMessage: path);
        }

        options.ShouldContain("`Nachos:Dialectic`");
        options.ShouldContain("`Nachos:Dialectic:Levels:Max`");
    }
}
