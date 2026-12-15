using Microsoft.Extensions.Configuration;
using Nachos.Hosting;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// Live mode starts only from <see cref="LiveSettings"/>, which exist only once the approval and every Azure OpenAI setting
/// passed, and the runner selects the live AI from those settings alone. Every run here is given a fake live AI that records
/// being selected and builds nothing, so no test can make a network call. The approval value is only ever passed as a
/// parameter: the process environment never holds it.
/// </summary>
public sealed class LiveGuardTests : IDisposable
{
    private const string Endpoint = "https://eval-guard.invalid/";
    private const string Selected = "the fake live AI was selected";

    private readonly string _directory = Directory.CreateTempSubdirectory("nachos-evals-guard-").FullName;
    private readonly List<LiveSettings> _selected = [];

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
            // Every setting is present, so the approval alone refuses.
            var (exit, error) = await RunLiveAsync(approval, Deployed());

            exit.ShouldBe(Program.LiveRefused);
            error.ShouldContain(LiveGuard.ApprovalVariable);
            error.ShouldNotContain("AzureOpenAI:");
            LiveSettings.Approve(approval, Deployed(), out var refusals).ShouldBeNull();
            refusals.ShouldHaveSingleItem().ShouldContain(LiveGuard.ApprovalVariable);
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

        _selected.ShouldBeEmpty();
        Directory.Exists(Output).ShouldBeFalse();
    }

    [Theory]
    [InlineData("AzureOpenAI:Endpoint", null)]
    [InlineData("AzureOpenAI:Endpoint", " ")]
    [InlineData("AzureOpenAI:Endpoint", "eval-guard.invalid")]
    [InlineData("AzureOpenAI:ChatDeployment", null)]
    [InlineData("AzureOpenAI:EmbeddingDeployment", "")]
    public async Task LiveMode_RefusesWithoutEndpoint(string setting, string? value)
    {
        // Approved, by parameter only, so the setting alone refuses.
        var configuration = Deployed((setting, value));

        var (exit, error) = await RunLiveAsync(LiveGuard.ApprovalValue, configuration);

        exit.ShouldBe(Program.LiveRefused);
        error.ShouldContain(setting);
        error.ShouldNotContain(LiveGuard.ApprovalVariable);
        LiveSettings.Approve(LiveGuard.ApprovalValue, configuration, out var refusals).ShouldBeNull();
        refusals.ShouldHaveSingleItem().ShouldContain(setting);
        _selected.ShouldBeEmpty();
        Directory.Exists(Output).ShouldBeFalse();
    }

    [Fact]
    public async Task LiveMode_Approved_SelectsLiveAIFromTheApprovedSettings()
    {
        // The control for the refusals above: with both checks passed, the same run reaches the live AI.
        var (exit, error) = await RunLiveAsync(LiveGuard.ApprovalValue, Deployed());

        exit.ShouldBe(Program.Failed);
        error.ShouldContain(Selected);
        var settings = _selected.ShouldHaveSingleItem();
        settings.Endpoint.ShouldBe(new Uri(Endpoint));
        settings.ChatDeployment.ShouldBe("chat-deployment");
        settings.EmbeddingDeployment.ShouldBe("embedding-deployment");
        Directory.Exists(Output).ShouldBeFalse();
    }

    [Fact]
    public void OwnerSetup_RequiresTheEnvironmentControlsBeforeDispatch()
    {
        // The workflow's own ref check lives in the revision being dispatched, so only the environment's rules bind.
        var readme = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "README.md"));
        var live = readme[readme.IndexOf("## Running live (owner only)", StringComparison.Ordinal)..];
        var setup = live[..live.IndexOf("\n## ", 1, StringComparison.Ordinal)];

        setup.ShouldContain("**Before the first dispatch**");
        setup.ShouldContain("**Required reviewers**");
        setup.ShouldContain("**Deployment branches and tags**");
        setup.ShouldContain("`main`");
        setup.ShouldContain("not a substitute");
    }

    private string Output => Path.Combine(_directory, "out");

    private string[] LiveArguments() =>
        ["--mode", "live", "--corpora-dir", CorpusTests.CorporaDirectory, "--levels", "low", "--out", Output];

    private async Task<(int Exit, string Error)> RunLiveAsync(string? approval, IConfiguration configuration)
    {
        var error = new StringWriter();
        var exit = await Program.RunAsync(
            LiveArguments(), approval, configuration, SelectLiveAI, new StringWriter(), error, CancellationToken.None);
        return (exit, error.ToString());
    }

    /// <summary>Records the selection and stops the run before anything is built.</summary>
    private Action<NachosBuilder> SelectLiveAI(LiveSettings settings)
    {
        _selected.Add(settings);
        throw new InvalidOperationException(Selected);
    }

    /// <summary>Every live setting, with <paramref name="overrides"/> replacing some (a null value leaves it unset).</summary>
    private static IConfiguration Deployed(params (string Setting, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["AzureOpenAI:Endpoint"] = Endpoint,
            ["AzureOpenAI:ChatDeployment"] = "chat-deployment",
            ["AzureOpenAI:EmbeddingDeployment"] = "embedding-deployment",
        };
        foreach (var (setting, value) in overrides)
        {
            settings[setting] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }
}
