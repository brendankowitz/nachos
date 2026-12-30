using System.Reflection;
using Nachos.Core.Configuration;
using Shouldly;

namespace Nachos.DocsGen.Tests;

public sealed class WorkerGuideTests
{
    [Fact]
    public void ReasonTable_HasOneRowForEveryCode()
    {
        // The class is internal to Core; each of its constants is a code.
        var codes = typeof(NachosOptions).Assembly.GetType("Nachos.Core.Llm.FailureReasons", throwOnError: true)!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();
        codes.ShouldNotBeEmpty();

        var rows = File.ReadAllLines(Path.Combine(RealProducerTests.Root, "docs/site/src/content/docs/guides/run-the-worker.mdx"))
            .SkipWhile(line => !line.StartsWith("| Reason |", StringComparison.Ordinal))
            .Skip(2)
            .TakeWhile(line => line.StartsWith('|'))
            .Select(line => line.Split('|').Select(cell => cell.Trim()).ToArray())
            .ToList();

        rows.Select(cells => cells[1].Trim('`')).ShouldBe(codes, ignoreOrder: true);
        rows.ShouldAllBe(cells => cells[2].Length > 0 && cells[3].Length > 0);
    }
}
