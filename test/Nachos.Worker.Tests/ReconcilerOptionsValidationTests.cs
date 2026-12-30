using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nachos.Core.Worker;
using Shouldly;

namespace Nachos.Worker.Tests;

/// <summary>
/// A host built through the worker's own registration fails to start on a reconciler interval that would make the timer
/// spin, and names the key.
/// </summary>
public sealed class ReconcilerOptionsValidationTests
{
    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public async Task StartUpRejectsZeroAndNegativeIntervals(string interval)
    {
        var failure = await StartAsync(new() { ["Reconciler:Interval"] = interval });

        failure.Message.ShouldContain("Reconciler:Interval");
    }

    [Fact]
    public async Task StartUpRejectsMaxIntervalBelowInterval()
    {
        var failure = await StartAsync(new() { ["Reconciler:Interval"] = "00:00:30", ["Reconciler:MaxInterval"] = "00:00:29" });

        failure.Message.ShouldContain("Reconciler:MaxInterval");
    }

    [Fact]
    public async Task StartUpRejectsANegativeDreamHistoryRetention()
    {
        var failure = await StartAsync(new() { ["Reconciler:DreamHistoryRetention"] = "-00:00:01" });

        failure.Message.ShouldContain("Reconciler:DreamHistoryRetention");
    }

    private static async Task<OptionsValidationException> StartAsync(Dictionary<string, string?> reconciler)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Nachos:SqlServer:ConnectionString"] = "Server=unused.example;Database=nachos;",
            ["Nachos:Ai:Mode"] = "Fake",
        };
        foreach (var (key, value) in reconciler)
        {
            settings[key] = value;
        }

        // Pinned to Production: a Development environment (the CI scripts set one) turns on DI scope validation, whose
        // pre-existing captive-store error at Build would mask the options validation this test is about.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddNachosWorkerHost(builder.Configuration);
        using var host = builder.Build();

        // ValidateOnStart fails before any hosted service runs, so the unreachable store is never touched.
        return await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync(CancellationToken.None));
    }
}
