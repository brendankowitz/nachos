using System.Diagnostics;
using Shouldly;

namespace Nachos.DocsGen.Tests;

/// <summary>
/// The producer's documentation compile runs inside solution builds, while other projects read the product projects'
/// outputs, so it must write nothing there.
/// </summary>
public sealed class CaptureOptionsXmlTests
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    [Fact]
    public async Task CapturingTheOptionsXml_WritesNothingUnderTheProductOutputs()
    {
        var root = RealProducerTests.Root;
        var before = ProductOutputs(root);
        before.ShouldNotBeEmpty();

        // A version no earlier run used gives the compile new inputs, so it cannot pass by being up to date.
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[]
        {
            "msbuild", "eng/DocsGen/DocsGen.csproj", "-t:CaptureOptionsXml", $"-p:Configuration={Configuration}",
            $"-p:Version=0.0.1-capture-{Guid.NewGuid():N}", "-nr:false", "-v:quiet", "-nologo",
        })
        {
            start.ArgumentList.Add(argument);
        }

        using var build = Process.Start(start).ShouldNotBeNull();
        var output = await build.StandardOutput.ReadToEndAsync();
        await build.WaitForExitAsync();

        build.ExitCode.ShouldBe(0, output);
        var after = ProductOutputs(root);
        after.Keys.Union(before.Keys).Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path))
            .ShouldBeEmpty();
    }

    private static Dictionary<string, (long Length, DateTime Written)> ProductOutputs(string root)
    {
        var source = Path.Combine(root, "src");
        return Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetRelativePath(source, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(path => new FileInfo(path))
            .ToDictionary(file => file.FullName, file => (file.Length, file.LastWriteTimeUtc), StringComparer.Ordinal);
    }
}
