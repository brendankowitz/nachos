using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
