using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// Live mode refuses before anything is built, so neither refusal can make a network call. These tests never give the
/// approval value: the process must not have it, and a test only ever sets a wrong one.
/// </summary>
public sealed class LiveGuardTests : IDisposable
{
    private const string Endpoint = "https://eval-guard.invalid/";

    private readonly string _directory = Directory.CreateTempSubdirectory("nachos-evals-guard-").FullName;

    public LiveGuardTests()
    {
        Environment.GetEnvironmentVariable(LiveGuard.ApprovalVariable).ShouldNotBe(
            LiveGuard.ApprovalValue, "the test process must never hold the live approval");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task LiveMode_RefusesWithoutApproval()
    {
        foreach (var approval in new[] { null, "", "AZURE-LIVE", "azure-live ", "yes" })
        {
            var (exit, error) = await RunLiveAsync(approval, Deployed(Endpoint));

            exit.ShouldBe(Program.LiveRefused);
            error.ShouldContain(LiveGuard.ApprovalVariable);
            error.ShouldNotContain("AzureOpenAI:Endpoint");
        }

        // Through Main, which reads the approval from the process environment: here a wrong value, never the right one.
        var previous = Environment.GetEnvironmentVariable(LiveGuard.ApprovalVariable);
        Environment.SetEnvironmentVariable(LiveGuard.ApprovalVariable, "not-approved");
        try
        {
            (await Program.Main(LiveArguments())).ShouldBe(Program.LiveRefused);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LiveGuard.ApprovalVariable, previous);
        }

        Directory.Exists(Output).ShouldBeFalse();
    }

    [Fact]
    public async Task LiveMode_RefusesWithoutEndpoint()
    {
        var (exit, error) = await RunLiveAsync("not-approved", Deployed(endpoint: null));

        exit.ShouldBe(Program.LiveRefused);
        error.ShouldContain("AzureOpenAI:Endpoint");
        Directory.Exists(Output).ShouldBeFalse();

        // The endpoint check stands on its own: it reports exactly when the endpoint is missing, whatever the approval.
        LiveGuard.Refusals("not-approved", Deployed(endpoint: null)).ShouldContain(r => r.Contains("AzureOpenAI:Endpoint"));
        LiveGuard.Refusals("not-approved", Deployed(Endpoint)).ShouldNotContain(r => r.Contains("AzureOpenAI:Endpoint"));
        LiveGuard.Refusals(null, Configuration([])).ShouldContain(r => r.Contains("AzureOpenAI:Endpoint"));
        LiveGuard.Refusals(null, Configuration([])).ShouldContain(r => r.Contains("AzureOpenAI:ChatDeployment"));
    }

    private string Output => Path.Combine(_directory, "out");

    private string[] LiveArguments() =>
        ["--mode", "live", "--corpora-dir", CorpusTests.CorporaDirectory, "--levels", "low", "--out", Output];

    private async Task<(int Exit, string Error)> RunLiveAsync(string? approval, IConfiguration configuration)
    {
        var error = new StringWriter();
        var exit = await Program.RunAsync(LiveArguments(), approval, configuration, new StringWriter(), error, CancellationToken.None);
        return (exit, error.ToString());
    }

    private static IConfiguration Deployed(string? endpoint) => Configuration(new()
    {
        ["AzureOpenAI:Endpoint"] = endpoint,
        ["AzureOpenAI:ChatDeployment"] = "chat-deployment",
        ["AzureOpenAI:EmbeddingDeployment"] = "embedding-deployment",
    });

    private static IConfiguration Configuration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
}
