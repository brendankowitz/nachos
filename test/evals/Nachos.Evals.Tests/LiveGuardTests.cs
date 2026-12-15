using Microsoft.Extensions.Configuration;
using Nachos.Hosting;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>
/// Live mode starts only from <see cref="LiveSettings"/>, which exist only once the approval and every Azure OpenAI setting
/// passed, and the runner selects the live AI from those settings alone. Every run here is given a fake live AI that records
/// being selected and builds nothing, except the one through <see cref="Program.Main"/>, which runs with no Azure OpenAI
/// setting in its environment, so no test can make a network call. The process environment never holds the approval.
/// </summary>
[Collection(ProcessEnvironment.Name)]
public sealed class LiveGuardTests : IDisposable
{
    private const string Endpoint = "https://eval-guard.invalid/";
    private const string Selected = "the fake live AI was selected";
    private const string MissingApproval = LiveGuard.ApprovalVariable + " is not set";
    private const string InvalidApproval = LiveGuard.ApprovalVariable + " is set but is not the approval value";

    private readonly string _directory = Directory.CreateTempSubdirectory("nachos-evals-guard-").FullName;
    private readonly List<LiveSettings> _selected = [];

    public LiveGuardTests()
    {
        Environment.GetEnvironmentVariable(LiveGuard.ApprovalVariable).ShouldNotBe(
            LiveGuard.ApprovalValue, "the test process must never hold the live approval");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task LiveMode_RefusesWithoutApproval_SayingItIsNotSet(string? approval)
    {
        // Every setting is present, so the approval alone refuses.
        var (exit, error) = await RunLiveAsync(approval, Deployed());

        exit.ShouldBe(Program.LiveRefused);
        error.ShouldContain(MissingApproval);
        error.ShouldNotContain(InvalidApproval);
        error.ShouldNotContain("AzureOpenAI:");
        LiveSettings.Approve(approval, Deployed(), out var refusals).ShouldBeNull();
        refusals.ShouldHaveSingleItem().ShouldContain(MissingApproval);
        _selected.ShouldBeEmpty();
        Directory.Exists(Output).ShouldBeFalse();
    }

    [Theory]
    [InlineData("not-approved")]
    [InlineData("AZURE-LIVE")]
    [InlineData("azure-live ")]
    [InlineData(" ")]
    [InlineData("yes")]
    public async Task LiveMode_RefusesAWrongApproval_SayingItIsSetButNotTheApprovalValue(string approval)
    {
        var (exit, error) = await RunLiveAsync(approval, Deployed());

        exit.ShouldBe(Program.LiveRefused);
        error.ShouldContain(InvalidApproval);
        error.ShouldNotContain(MissingApproval);
        error.ShouldNotContain("AzureOpenAI:");
        LiveSettings.Approve(approval, Deployed(), out var refusals).ShouldBeNull();
        refusals.ShouldHaveSingleItem().ShouldContain(InvalidApproval);
        _selected.ShouldBeEmpty();
        Directory.Exists(Output).ShouldBeFalse();
    }

    [Fact]
    public async Task Main_ChecksTheApprovalFromTheProcessEnvironment()
    {
        // Main supplies the real Azure AI, so it runs here only with no Azure OpenAI setting in its environment: live mode
        // then refuses whatever approval Main reads, and the refusal shows that it read the environment's (a wrong value,
        // never the right one).
        var azure = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(name => name.StartsWith("AzureOpenAI", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        var approval = Environment.GetEnvironmentVariable(LiveGuard.ApprovalVariable);
        var console = Console.Error;
        var error = new StringWriter();
        int exit;
        try
        {
            foreach (var name in azure.Keys)
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            LiveSettings.Approve(LiveGuard.ApprovalValue, new ConfigurationBuilder().AddEnvironmentVariables().Build(), out _)
                .ShouldBeNull("no approval can reach Azure from this environment");
            Environment.SetEnvironmentVariable(LiveGuard.ApprovalVariable, "not-approved");
            Console.SetError(error);
            exit = await Program.Main(LiveArguments());
        }
        finally
        {
            Console.SetError(console);
            Environment.SetEnvironmentVariable(LiveGuard.ApprovalVariable, approval);
            foreach (var (name, value) in azure)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        exit.ShouldBe(Program.LiveRefused);
        // The wrong-value diagnostic, not the missing one: only a Main that read the variable can produce it.
        error.ToString().ShouldContain(InvalidApproval);
        error.ToString().ShouldNotContain(MissingApproval);
        error.ToString().ShouldContain($"{LiveGuard.EndpointSetting} is not set.");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveMode_RefusesBeforeReadingTheCorpora(bool directoryExists)
    {
        // A corpora directory that is missing, or holds a corpus that cannot be parsed: reading it would fail the run with
        // another exit code, so a refusal shows that the guard ran first and nothing was read.
        var corpora = Path.Combine(_directory, "corpora");
        if (directoryExists)
        {
            Directory.CreateDirectory(corpora);
            await File.WriteAllTextAsync(Path.Combine(corpora, "broken.json"), "{ not a corpus");
        }

        var error = new StringWriter();
        var exit = await Program.RunAsync(
            [.. LiveArguments().Select(argument => argument == CorpusTests.CorporaDirectory ? corpora : argument)],
            "not-approved", Deployed(), SelectLiveAI, new StringWriter(), error, CancellationToken.None);

        exit.ShouldBe(Program.LiveRefused);
        error.ToString().ShouldContain(InvalidApproval);
        error.ToString().ShouldNotContain("corpora");
        error.ToString().ShouldNotContain("broken");
        _selected.ShouldBeEmpty();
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
        // An administrator could otherwise deploy past both rules; the owner usually is one.
        setup.ShouldContain("**Administrator bypass**: off");
        setup.ShouldContain("Allow administrators to bypass configured protection rules");
        // The owner dispatches and approves the same run, which GitHub's self-review prevention would forbid.
        setup.ShouldContain("**Prevent self-review**");
        // The consent comment and the owner-only dispatch are procedure: nothing in GitHub enforces them.
        setup.ShouldContain("not enforced by GitHub");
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
