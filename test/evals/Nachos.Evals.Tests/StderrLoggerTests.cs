using Microsoft.Extensions.Logging;
using Shouldly;

namespace Nachos.Evals.Tests;

/// <summary>A live run's standard error is public, so a logged exception names its types and nothing it said.</summary>
[Collection(ProcessEnvironment.Name)]
public sealed class StderrLoggerTests
{
    [Fact]
    public void ALoggedException_WritesItsTypesAndNoMessage()
    {
        var console = Console.Error;
        var written = new StringWriter();
        try
        {
            Console.SetError(written);
            new StderrLogger<StderrLoggerTests>().Log(
                LogLevel.Error, default, "Work unit u1 failed.",
                new InvalidOperationException("canary-outer", new HttpRequestException("canary-inner")), (state, _) => state);
        }
        finally
        {
            Console.SetError(console);
        }

        var text = written.ToString();
        text.ShouldContain("Error: StderrLoggerTests: Work unit u1 failed.");
        text.ShouldContain($"{typeof(InvalidOperationException).FullName} <- {typeof(HttpRequestException).FullName}");
        text.ShouldNotContain("canary");
    }
}
