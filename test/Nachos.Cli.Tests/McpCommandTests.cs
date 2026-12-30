using Shouldly;

namespace Nachos.Cli.Tests;

/// <summary>What <c>nachos mcp</c> refuses before it serves. The server itself is tested as a process against a real API.</summary>
public sealed class McpCommandTests
{
    private const string ServerInvalid = "--server must be an absolute http or https URL without a user name, password, query or fragment.";

    [Theory]
    [InlineData("nachos.example")]
    [InlineData("/v3")]
    [InlineData("ftp://nachos.example")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret-text@nachos.example")]
    [InlineData("https://secret-text@nachos.example")]
    [InlineData("https://nachos.example?key=secret-text")]
    [InlineData("https://nachos.example#secret-text")]
    [InlineData("")]
    public async Task AServerThatIsNotAPlainHttpUrl_IsRefused_WithoutRepeatingIt(string server)
    {
        var run = await CliRun.RunAsync("mcp", "--server", server);

        run.ExitCode.ShouldBe(1);
        run.Out.ShouldBeEmpty();
        run.Error.ShouldContain(ServerInvalid);
        run.Error.ShouldNotContain("secret-text");
    }

    [Fact]
    public async Task TheServer_IsRequired()
    {
        var run = await CliRun.RunAsync("mcp");

        run.ExitCode.ShouldBe(1);
        run.Out.ShouldBeEmpty();
        run.Error.ShouldContain("--server");
    }

    // A process's arguments can be read by every user of the machine.
    [Theory]
    [InlineData("--api-key", "secret-text")]
    [InlineData("--key", "secret-text")]
    [InlineData("--api-key=secret-text", null)]
    [InlineData("secret-text", null)]
    public async Task AKey_IsNoArgument_AndIsNotRepeated(string first, string? second)
    {
        var run = await CliRun.RunAsync([.. (string[])["mcp", "--server", "https://nachos.example", first], .. second is null ? Array.Empty<string>() : [second]]);

        run.ExitCode.ShouldBe(1);
        run.Out.ShouldBeEmpty();
        run.Error.ShouldNotContain("secret-text");
    }

    [Fact]
    public async Task TheHelp_NamesTheVariables_AndNoOptionForTheKey()
    {
        var help = (await CliRun.RunAsync("mcp", "--help")).Out;

        help.ShouldContain("NACHOS_API_KEY");
        help.ShouldContain("Logging__LogLevel__Default");
        help.Split('\n').Select(line => line.Trim().Split(' ')[0].TrimEnd(',')).Where(word => word.StartsWith('-'))
            .ShouldBe(["--server", "--enable-deletes", "--enable-dreams", "-?"]);
    }
}
