using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;
using Nachos.Core.Worker;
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
        options.MaxToolCallsPerRound.ShouldBe(16);
        options.MaxInputTokens.ShouldBe(32000);
        options.MaxDeletionsPerSpecialist.ShouldBe(25);
        options.MaxTargetsPerReplacement.ShouldBe(3);
        options.MaxCardRemovalsPerRun.ShouldBe(10);
    }

    [Theory]
    [InlineData(nameof(DreamOptions.MinNewExplicit), "0")]
    [InlineData(nameof(DreamOptions.IdleMinutes), "0")]
    [InlineData(nameof(DreamOptions.MinIntervalHours), "-1")]
    [InlineData(nameof(DreamOptions.ScanIntervalSeconds), "0")]
    [InlineData(nameof(DreamOptions.CandidateBatchSize), "0")]
    [InlineData(nameof(DreamOptions.MaxToolRounds), "-5")]
    [InlineData(nameof(DreamOptions.MaxToolCallsPerRound), "0")]
    [InlineData(nameof(DreamOptions.MaxToolCallsPerRound), "65")]
    [InlineData(nameof(DreamOptions.MaxInputTokens), "0")]
    [InlineData(nameof(DreamOptions.MaxDeletionsPerSpecialist), "0")]
    [InlineData(nameof(DreamOptions.MaxTargetsPerReplacement), "0")]
    [InlineData(nameof(DreamOptions.MaxCardRemovalsPerRun), "0")]
    [InlineData(nameof(DreamOptions.CandidateBatchSize), "1001")]
    [InlineData(nameof(DreamOptions.MaxToolRounds), "51")]
    public void RejectsNonPositiveValues(string key, string value)
    {
        var failure = Should.Throw<OptionsValidationException>(() => Resolve(new() { [$"Dream:{key}"] = value }));

        failure.Message.ShouldContain(key);
    }

    /// <summary>
    /// 536,871 seconds is the first scan interval whose longest failure wait (8x) exceeds the timer's limit; 256,204,779 hours
    /// is the first interval beyond <see cref="TimeSpan.MaxValue"/>.
    /// </summary>
    [Theory]
    [InlineData(nameof(DreamOptions.ScanIntervalSeconds), "536871")]
    [InlineData(nameof(DreamOptions.ScanIntervalSeconds), "2147483647")]
    [InlineData(nameof(DreamOptions.MinIntervalHours), "256204779")]
    [InlineData(nameof(DreamOptions.MinIntervalHours), "2147483647")]
    [InlineData(nameof(DreamOptions.CandidateBatchSize), "1001")]
    [InlineData(nameof(DreamOptions.MaxToolRounds), "51")]
    public void RejectsValuesBeyondTheirMaximum(string key, string value)
    {
        var failure = Should.Throw<OptionsValidationException>(() => Resolve(new() { [$"Dream:{key}"] = value }));

        failure.Message.ShouldContain(key);
    }

    [Fact]
    public void AcceptsEveryMaximum()
    {
        var options = Resolve(new()
        {
            ["Dream:IdleMinutes"] = int.MaxValue.ToString(CultureInfo.InvariantCulture),
            ["Dream:MinIntervalHours"] = "256204778",
            ["Dream:ScanIntervalSeconds"] = "536870",
            ["Dream:CandidateBatchSize"] = "1000",
            ["Dream:MaxToolRounds"] = "50",
        });

        options.ToThresholds().ShouldBe(new(50, TimeSpan.FromMinutes(int.MaxValue), TimeSpan.FromHours(256_204_778)));
        options.CandidateBatchSize.ShouldBe(1000);
        options.MaxToolRounds.ShouldBe(50);
    }

    /// <summary>D6 sets no upper bound on the intervals; values far beyond a year are valid.</summary>
    [Fact]
    public void AcceptsLargeIntervals()
    {
        var options = Resolve(new()
        {
            ["Dream:IdleMinutes"] = "1051200",
            ["Dream:MinIntervalHours"] = "17520",
            ["Dream:ScanIntervalSeconds"] = "172800",
        });

        options.ToThresholds().ShouldBe(new(50, TimeSpan.FromDays(730), TimeSpan.FromDays(730)));
        options.ScanIntervalSeconds.ShouldBe(172800);
    }

    /// <summary>
    /// The scan interval's maximum is exact: the scheduler's longest failure wait at 536,870 seconds is accepted by the timer
    /// with either clock, and at 536,871 seconds it is not.
    /// </summary>
    [Fact]
    public void LargestScanIntervalIsTheLongestTimerWait()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        foreach (var clock in new[] { TimeProvider.System, new FakeTimeProvider() })
        {
            Should.NotThrow(() => { _ = Task.Delay(TimeSpan.FromSeconds(536_870) * DreamDefaults.MaxTickBackoffFactor, clock, stopped.Token); });
            Should.Throw<ArgumentOutOfRangeException>(() =>
            {
                _ = Task.Delay(TimeSpan.FromSeconds(536_871) * DreamDefaults.MaxTickBackoffFactor, clock, stopped.Token);
            });
        }
    }

    /// <summary>A host that only dreams, without the worker's registration, binds and checks the retention its commits use.</summary>
    [Fact]
    public void TheHistoryRetentionIsBoundAndValidatedWithTheDreamer()
    {
        const string Key = "Reconciler:DreamHistoryRetention";
        Resolve<ReconcilerOptions>([]).DreamHistoryRetention.ShouldBe(TimeSpan.FromDays(30));
        Resolve<ReconcilerOptions>(new() { [Key] = "00:00:00" }).DreamHistoryRetention.ShouldBe(TimeSpan.Zero);
        Should.Throw<OptionsValidationException>(() => Resolve<ReconcilerOptions>(new() { [Key] = "-1.00:00:00" })).Message.ShouldContain(Key);
    }

    private static DreamOptions Resolve(Dictionary<string, string?> settings) => Resolve<DreamOptions>(settings);

    /// <summary>The options as <c>AddDreamer</c> registers them, bound from <paramref name="settings"/>.</summary>
    private static TOptions Resolve<TOptions>(Dictionary<string, string?> settings)
        where TOptions : class
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddNachos(builder => builder.UseInMemory().AddDreamer());
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<TOptions>>().Value;
    }
}
