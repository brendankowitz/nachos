using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tokens;
using NSubstitute;
using Shouldly;

namespace Nachos.Core.Tests.Configuration;

public sealed class DialecticSettingsTests
{
    [Fact]
    public void Defaults()
    {
        var settings = new NachosOptions().Dialectic;

        settings.CustomInstructions.ShouldBeNull();
        settings.SessionHistoryTokens.ShouldBe(4_000);
        settings.MaxInputTokens.ShouldBe(32_000);
        var iterations = new[] { 1, 5, 2, 4, 10 };
        foreach (var level in Enum.GetValues<ReasoningLevel>())
        {
            var options = settings.Levels.For(level);
            options.Profile.ShouldBeNull();
            options.MaxOutputTokens.ShouldBeNull();
            options.Tools.ShouldBeNull();
            options.MaxToolIterations.ShouldBe(iterations[(int)level]);
        }

        new NachosOptions().ValidationErrors().ShouldBeEmpty();
    }

    [Fact]
    public void BindsLevelsCaseInsensitively()
    {
        var options = Bind(new()
        {
            ["Nachos:DIALECTIC:levels:low:MAXTOOLITERATIONS"] = "7",
            ["nachos:dialectic:LEVELS:High:profile"] = "strong",
            ["Nachos:Dialectic:Levels:HIGH:maxoutputtokens"] = "2000",
            ["Nachos:Dialectic:sessionhistorytokens"] = "500",
            ["Nachos:Dialectic:MAXINPUTTOKENS"] = "50000",
        });

        var settings = options.Dialectic;
        settings.Levels.Low.MaxToolIterations.ShouldBe(7);
        settings.Levels.High.Profile.ShouldBe("strong");
        settings.Levels.High.MaxOutputTokens.ShouldBe(2000);
        settings.Levels.Medium.MaxToolIterations.ShouldBe(2);
        settings.SessionHistoryTokens.ShouldBe(500);
        settings.MaxInputTokens.ShouldBe(50_000);
        options.ValidationErrors().ShouldBeEmpty();
    }

    [Fact]
    public void ToolsArray_NotAppendedToDefault()
    {
        var options = Bind(new()
        {
            ["Nachos:Dialectic:Levels:Medium:Tools:0"] = DialecticToolNames.SearchMessages,
            ["Nachos:Dialectic:Levels:Medium:Tools:1"] = DialecticToolNames.SearchConclusions,
        });

        options.Dialectic.Levels.Medium.Tools.ShouldBe([DialecticToolNames.SearchMessages, DialecticToolNames.SearchConclusions]);
        options.Dialectic.Levels.Low.Tools.ShouldBeNull();
        options.ValidationErrors().ShouldBeEmpty();
    }

    [Fact]
    public void ConfiguredToolsOverride_Applied()
    {
        var options = new NachosOptions();
        options.Dialectic.Levels.Minimal.Tools = [DialecticToolNames.SearchMessages];
        options.Dialectic.Levels.Max.Tools = [DialecticToolNames.GrepMessages, DialecticToolNames.GetReasoningChain];
        options.Dialectic.Levels.Low.Tools = [];

        options.ValidationErrors().ShouldBeEmpty();
        options.Dialectic.Levels.For(ReasoningLevel.Minimal).Tools.ShouldBe([DialecticToolNames.SearchMessages]);
        options.Dialectic.Levels.For(ReasoningLevel.Max).Tools.ShouldBe(
            [DialecticToolNames.GrepMessages, DialecticToolNames.GetReasoningChain]);
        options.Dialectic.Levels.For(ReasoningLevel.Low).Tools.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("grep_messages")]
    [InlineData("not_a_tool")]
    public void MinimalTools_OtherName_FailsValidation(string tool)
    {
        var options = new NachosOptions();
        options.Dialectic.Levels.Minimal.Tools = [DialecticToolNames.SearchConclusions, tool];

        options.ValidationErrors().ShouldHaveSingleItem().ShouldContain("Dialectic.Levels.Minimal.Tools");
        Should.Throw<OptionsValidationException>(options.Validate);
    }

    [Theory]
    [InlineData(9_999)]
    [InlineData(1_000_001)]
    public void MaxInputTokensOutOfRange_FailsValidation(int value)
    {
        var options = new NachosOptions();
        options.Dialectic.MaxInputTokens = value;

        options.ValidationErrors().ShouldHaveSingleItem().ShouldContain("Dialectic.MaxInputTokens");
    }

    [Theory]
    [InlineData(10_000)]
    [InlineData(1_000_000)]
    public void MaxInputTokensAtItsBounds_Passes(int value)
    {
        var options = new NachosOptions();
        options.Dialectic.MaxInputTokens = value;

        options.ValidationErrors().ShouldBeEmpty();
    }

    [Fact]
    public void Invalid_ListsEveryError()
    {
        var options = new NachosOptions();
        var dialectic = options.Dialectic;
        dialectic.SessionHistoryTokens = 0;
        dialectic.MaxInputTokens = 5;
        dialectic.Levels.Minimal.Tools = [DialecticToolNames.GrepMessages];
        dialectic.Levels.Low.MaxToolIterations = 0;
        dialectic.Levels.Medium.MaxOutputTokens = 0;
        dialectic.Levels.High.Tools = [DialecticToolNames.SearchMessages, DialecticToolNames.SearchMessages];
        dialectic.Levels.Max.Tools = ["not_a_tool"];

        var errors = options.ValidationErrors();

        errors.Count.ShouldBe(7);
        foreach (var setting in new[]
                 {
                     "Dialectic.SessionHistoryTokens", "Dialectic.MaxInputTokens", "Dialectic.Levels.Minimal.Tools",
                     "Dialectic.Levels.Low.MaxToolIterations", "Dialectic.Levels.Medium.MaxOutputTokens",
                     "Dialectic.Levels.High.Tools", "Dialectic.Levels.Max.Tools",
                 })
        {
            errors.Count(error => error.Contains(setting, StringComparison.Ordinal)).ShouldBe(1, setting);
        }

        Should.Throw<OptionsValidationException>(options.Validate).Failures.Count().ShouldBe(7);
    }

    [Fact]
    public void CustomInstructionsPath_Unchanged()
    {
        var options = Bind(new() { ["Nachos:Dialectic:CustomInstructions"] = "answer briefly" });

        options.Dialectic.CustomInstructions.ShouldBe("answer briefly");
        options.ToResourceConfiguration().Dialectic.ShouldBe(new DialecticConfiguration("answer briefly"));
        new ConfigurationResolver(Options.Create(options), Substitute.For<ITokenCounter>()).Resolve(null)
            .Dialectic.CustomInstructions.Value.ShouldBe("answer briefly");
    }

    private static NachosOptions Bind(Dictionary<string, string?> values)
    {
        var options = new NachosOptions();
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Nachos").Bind(options);
        return options;
    }
}
