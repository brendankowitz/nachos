using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Shouldly;

namespace Nachos.Core.Tests.Dreaming;

public sealed class DreamOptionsTests
{
    [Fact]
    public void DefaultsAre50Sixty8()
    {
        var options = Resolve([]);

        options.MinNewExplicit.ShouldBe(50);
        options.IdleMinutes.ShouldBe(60);
        options.MinIntervalHours.ShouldBe(8);
        options.ScanIntervalSeconds.ShouldBe(60);
        options.CandidateBatchSize.ShouldBe(200);
        options.MaxToolRounds.ShouldBe(12);
        options.MaxInputTokens.ShouldBe(32000);
        options.MaxDeletionsPerSpecialist.ShouldBe(25);
    }

    [Theory]
    [InlineData(nameof(DreamOptions.MinNewExplicit), "0")]
    [InlineData(nameof(DreamOptions.IdleMinutes), "0")]
    [InlineData(nameof(DreamOptions.MinIntervalHours), "-1")]
    [InlineData(nameof(DreamOptions.ScanIntervalSeconds), "0")]
    [InlineData(nameof(DreamOptions.CandidateBatchSize), "0")]
    [InlineData(nameof(DreamOptions.MaxToolRounds), "-5")]
    [InlineData(nameof(DreamOptions.MaxInputTokens), "0")]
    [InlineData(nameof(DreamOptions.MaxDeletionsPerSpecialist), "0")]
    [InlineData(nameof(DreamOptions.CandidateBatchSize), "1001")]
    [InlineData(nameof(DreamOptions.MaxToolRounds), "51")]
    public void RejectsNonPositiveValues(string key, string value)
    {
        var failure = Should.Throw<OptionsValidationException>(() => Resolve(new() { [$"Dream:{key}"] = value }));

        failure.Message.ShouldContain(key);
    }

    [Theory]
    [InlineData(nameof(DreamOptions.IdleMinutes), DreamOptions.IdleMinutesLimit)]
    [InlineData(nameof(DreamOptions.MinIntervalHours), DreamOptions.MinIntervalHoursLimit)]
    [InlineData(nameof(DreamOptions.ScanIntervalSeconds), DreamOptions.ScanIntervalSecondsLimit)]
    [InlineData(nameof(DreamOptions.CandidateBatchSize), DreamOptions.MaxCandidateBatchSize)]
    [InlineData(nameof(DreamOptions.MaxToolRounds), DreamOptions.ToolRoundsLimit)]
    public void RejectsValuesBeyondTheirMaximum(string key, int maximum)
    {
        var failure = Should.Throw<OptionsValidationException>(() =>
            Resolve(new() { [$"Dream:{key}"] = (maximum + 1).ToString(CultureInfo.InvariantCulture) }));

        failure.Message.ShouldContain(key);
    }

    [Fact]
    public void AcceptsEveryMaximum()
    {
        var options = Resolve(new()
        {
            ["Dream:IdleMinutes"] = DreamOptions.IdleMinutesLimit.ToString(CultureInfo.InvariantCulture),
            ["Dream:MinIntervalHours"] = DreamOptions.MinIntervalHoursLimit.ToString(CultureInfo.InvariantCulture),
            ["Dream:ScanIntervalSeconds"] = DreamOptions.ScanIntervalSecondsLimit.ToString(CultureInfo.InvariantCulture),
            ["Dream:CandidateBatchSize"] = DreamOptions.MaxCandidateBatchSize.ToString(CultureInfo.InvariantCulture),
            ["Dream:MaxToolRounds"] = DreamOptions.ToolRoundsLimit.ToString(CultureInfo.InvariantCulture),
        });

        options.ToThresholds().ShouldBe(new(50, TimeSpan.FromDays(365), TimeSpan.FromDays(365)));
        // The scheduler's longest failure wait must fit a timer, which waits at most uint.MaxValue - 1 milliseconds.
        (TimeSpan.FromSeconds(options.ScanIntervalSeconds) * DreamDefaults.MaxTickBackoffFactor)
            .ShouldBeLessThan(TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        options.CandidateBatchSize.ShouldBe(DreamOptions.MaxCandidateBatchSize);
        options.MaxToolRounds.ShouldBe(DreamOptions.ToolRoundsLimit);
    }

    /// <summary>The options as <c>AddDreamer</c> registers them, bound from <paramref name="settings"/>.</summary>
    private static DreamOptions Resolve(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddNachos(builder => builder.UseInMemory().AddDreamer());
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<DreamOptions>>().Value;
    }
}
