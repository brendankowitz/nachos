using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Tests.Dialectic;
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

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void BlankLevelProfile_FailsValidation(string profile)
    {
        var options = new NachosOptions();
        options.Dialectic.Levels.Low.Profile = profile;

        options.ValidationErrors().ShouldContain("Dialectic.Levels.Low.Profile must not be blank.");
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
    public async Task StartupFloor_TooSmall_StopsStartup()
    {
        // The instructions alone (2 × 5,000) fit 10,000; the fixed prompts and the request-text reserve do not.
        using var host = BuildHost(new()
        {
            ["Nachos:Dialectic:MaxInputTokens"] = "10000",
            ["Nachos:Deriver:MaxCustomInstructionsTokens"] = "5000",
        });
        long floor;
        using (var scope = host.Services.CreateScope())
        {
            floor = DialecticService.MinimumInputTokens(host.Services.GetRequiredService<ITokenCounter>(),
                [.. scope.ServiceProvider.GetServices<IDialecticTool>()], host.Services.GetRequiredService<IOptions<NachosOptions>>().Value);
        }

        var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        floor.ShouldBeGreaterThan(10_000);
        error.Message.ShouldContain("Nachos:Dialectic:MaxInputTokens");
        error.Message.ShouldContain("Nachos:Deriver:MaxCustomInstructionsTokens");
        error.Message.ShouldContain(floor.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task StartupFloor_InstructionLimitPastIntRange_StopsStartupNamingTheFloor()
    {
        // Twice this limit is past int.MaxValue: the floor must still be computed and reported, not overflow.
        const int HugeLimit = 1_073_741_824;
        using var host = BuildHost(new()
        {
            ["Nachos:Deriver:MaxCustomInstructionsTokens"] = HugeLimit.ToString(CultureInfo.InvariantCulture),
        });
        var options = host.Services.GetRequiredService<IOptions<NachosOptions>>().Value;
        long defaultFloor;
        using (var scope = host.Services.CreateScope())
        {
            var atDefaultLimit = new NachosOptions();
            defaultFloor = DialecticService.MinimumInputTokens(host.Services.GetRequiredService<ITokenCounter>(),
                [.. scope.ServiceProvider.GetServices<IDialecticTool>()], atDefaultLimit);
        }

        // The same baseline and reserve; only the instruction allowance differs.
        var floor = defaultFloor + 2L * (HugeLimit - new NachosOptions().Deriver.MaxCustomInstructionsTokens);
        options.Deriver.MaxCustomInstructionsTokens.ShouldBe(HugeLimit);
        floor.ShouldBeGreaterThan(int.MaxValue);

        var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        error.Message.ShouldContain("Nachos:Dialectic:MaxInputTokens");
        error.Message.ShouldContain("Nachos:Deriver:MaxCustomInstructionsTokens");
        error.Message.ShouldContain($"floor of {floor.ToString(CultureInfo.InvariantCulture)} tokens");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10_000)]
    public async Task StartupFloor_DefaultsPass(int? maxInputTokens)
    {
        using var host = BuildHost(maxInputTokens is { } value
            ? new() { ["Nachos:Dialectic:MaxInputTokens"] = value.ToString(CultureInfo.InvariantCulture) }
            : []);

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task StartupFloor_EqualToolSets_UsesCostlierLevel()
    {
        var counter = new CharTokenCounter();
        var prompts = await DialecticPrompts.CaptureAsync();
        var searchMessages = new StubTool(DialecticToolNames.SearchMessages);
        // Offered by default at every level but minimal, and dearer than the levels' name difference: a floor that
        // ignored the overrides below would take it from a non-minimal level and come out higher.
        var dateRange = new StubTool(DialecticToolNames.GetMessagesByDateRange);
        DialecticToolNames.Minimal.ShouldNotContain(dateRange.Name);
        DialecticToolNames.All.ShouldContain(dateRange.Name);
        var dateRangeTokens = ModelInputRendering.Declaration(dateRange.Name, dateRange.Description, dateRange.ParametersSchema)
            .Sum(counter.Count);
        dateRangeTokens.ShouldBeGreaterThan("minimal".Length - "low".Length);
        IDialecticTool[] registered = [searchMessages, dateRange];
        var options = new NachosOptions();
        foreach (var level in Enum.GetValues<ReasoningLevel>())
        {
            options.Dialectic.Levels.For(level).Tools = [DialecticToolNames.SearchMessages];
        }

        var allowances = 2 * options.Deriver.MaxCustomInstructionsTokens + 1_000;
        // Rendered independently, offering only the one overriding tool.
        int Floor(string level) =>
            prompts.Fixed(counter, DialecticPrompts.Document(string.Empty, string.Empty, string.Empty, level, string.Empty),
                [searchMessages])
            + allowances;

        var floor = DialecticService.MinimumInputTokens(counter, registered, options);

        floor.ShouldBe(Floor("minimal"));
        (floor - Floor("low")).ShouldBe("minimal".Length - "low".Length);
    }

    [Fact]
    public void Invalid_ListsEveryError()
    {
        var options = new NachosOptions();
        var dialectic = options.Dialectic;
        dialectic.SessionHistoryTokens = 0;
        dialectic.MaxInputTokens = 5;
        dialectic.MaxToolCallsPerRound = 0;
        dialectic.Levels.Minimal.Tools =
            [DialecticToolNames.SearchMessages, DialecticToolNames.SearchMessages, DialecticToolNames.GrepMessages];
        dialectic.Levels.Low.MaxToolIterations = 0;
        dialectic.Levels.Medium.MaxOutputTokens = 0;
        dialectic.Levels.High.Tools = [DialecticToolNames.SearchMessages, DialecticToolNames.SearchMessages];
        dialectic.Levels.Max.Tools = ["not_a_tool"];

        var errors = options.ValidationErrors();

        errors.Count.ShouldBe(9);
        foreach (var setting in new[]
                 {
                     "Dialectic.SessionHistoryTokens", "Dialectic.MaxInputTokens", "Dialectic.MaxToolCallsPerRound",
                     "Dialectic.Levels.Low.MaxToolIterations", "Dialectic.Levels.Medium.MaxOutputTokens",
                     "Dialectic.Levels.High.Tools", "Dialectic.Levels.Max.Tools",
                 })
        {
            errors.Count(error => error.Contains(setting, StringComparison.Ordinal)).ShouldBe(1, setting);
        }

        // One list can break both rules; each must be reported.
        errors.Count(error => error.Contains("Dialectic.Levels.Minimal.Tools may name only", StringComparison.Ordinal))
            .ShouldBe(1);
        errors.Count(error => error.Contains("Dialectic.Levels.Minimal.Tools must not name a tool twice",
            StringComparison.Ordinal)).ShouldBe(1);

        Should.Throw<OptionsValidationException>(options.Validate).Failures.Count().ShouldBe(9);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(128, true)]
    [InlineData(0, false)]
    [InlineData(129, false)]
    public void ToolCallsPerRound_HasARange(int calls, bool valid)
    {
        var options = new NachosOptions();
        options.Dialectic.MaxToolCallsPerRound = calls;

        options.ValidationErrors().Count.ShouldBe(valid ? 0 : 1);
    }

    [Fact]
    public void MissingLevels_StillReportsScalarErrors()
    {
        var options = new NachosOptions();
        options.Dialectic.SessionHistoryTokens = 0;
        options.Dialectic.MaxInputTokens = 5;
        options.Dialectic.Levels = null!;

        var errors = options.ValidationErrors();

        errors.Count.ShouldBe(3);
        errors.ShouldContain(error => error.Contains("Dialectic.SessionHistoryTokens", StringComparison.Ordinal));
        errors.ShouldContain(error => error.Contains("Dialectic.MaxInputTokens", StringComparison.Ordinal));
        errors.ShouldContain(error => error.Contains("Dialectic.Levels", StringComparison.Ordinal)
                                      && error.Contains("required", StringComparison.Ordinal));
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

    /// <summary>A host with the in-memory store, the default tools and <paramref name="settings"/> bound to the options.</summary>
    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddLogging();
        builder.Services.AddNachos(nachos => nachos.UseInMemory());
        builder.Services.Configure<NachosOptions>(builder.Configuration.GetSection("Nachos"));
        return builder.Build();
    }
}
