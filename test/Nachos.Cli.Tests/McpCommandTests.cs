using System.Diagnostics;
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

    // A directory can be opened as standard input, but not read. The text of the failure is the system's, not this command's.
    [Fact]
    public async Task AnInputThatCannotBeRead_EndsItWithAnError_ThatNamesTheKindOfFailureOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        using var process = Process.Start(new ProcessStartInfo("/bin/sh",
            ["-c", "exec dotnet \"$0\" mcp --server http://127.0.0.1:9 < /", Path.Combine(AppContext.BaseDirectory, "Nachos.Cli.dll")])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, Environment = { ["NACHOS_API_KEY"] = "a-good-key" },
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

        process.ExitCode.ShouldBe(1);
        (await output).ShouldBeEmpty();
        (await error).TrimEnd().Split('\n')[^1].ShouldBe("error: The connection to the MCP client failed (IOException).");
        (await error).ShouldNotContain("directory");
    }

    // The hook stands for a library that writes to the console.
    [Fact]
    public async Task WhatElseIsWrittenToTheConsole_GoesToStandardError()
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet",
            [Path.Combine(AppContext.BaseDirectory, "Nachos.Cli.dll"), "mcp", "--server", "http://127.0.0.1:9"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            Environment = { ["NACHOS_API_KEY"] = "a-good-key", ["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location },
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

        process.ExitCode.ShouldBe(0, await error);
        (await error).ShouldContain(StartupHook.Line);
        (await output).ShouldBeEmpty();
    }

    // Both the log and this command's own lines, after what is there and before what is written later.
    [Fact]
    public async Task AFileAsStandardError_IsAddedToAtItsEnd()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = Path.GetTempFileName();
        try
        {
            using var process = Process.Start(new ProcessStartInfo("/bin/sh",
                ["-c", "exec 2> \"$1\"; echo first >&2; dotnet \"$0\" mcp --server http://127.0.0.1:9 < /; echo last >&2", Path.Combine(AppContext.BaseDirectory, "Nachos.Cli.dll"), file])
            {
                RedirectStandardOutput = true, Environment = { ["NACHOS_API_KEY"] = null },
            })!;
            await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

            var lines = await File.ReadAllLinesAsync(file);
            lines[0].ShouldBe("first");
            lines[1].ShouldStartWith("warning: NACHOS_API_KEY is not set");
            lines[2].ShouldStartWith("Warning: ModelContextProtocol");
            lines[^2].ShouldBe("error: The connection to the MCP client failed (IOException).");
            lines[^1].ShouldBe("last");
        }
        finally
        {
            File.Delete(file);
        }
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
