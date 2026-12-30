using System.Text;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Nachos.Cli.Tests;

public sealed partial class StderrLoggerProviderTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    [LoggerMessage(Level = LogLevel.Warning, Message = "entry {Number}")]
    private static partial void Entry(ILogger logger, int number);

    /// <summary>An error stream that takes nothing until it is read, like a full pipe.</summary>
    private sealed class FullPipe : TextWriter
    {
        private readonly List<string> _lines = [];

        internal ManualResetEventSlim Read { get; } = new();
        internal ManualResetEventSlim Writing { get; } = new();
        internal string[] Lines { get { lock (_lines) return [.. _lines]; } }
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            Writing.Set();
            Read.Wait();
            lock (_lines) _lines.Add(value!);
        }
    }

    [Fact]
    public async Task ALogger_NeverWaitsForTheReader_AndSaysHowManyEntriesItDropped()
    {
        const int More = 7;
        using var pipe = new FullPipe();
        var logs = new StderrLoggerProvider(pipe);
        var logger = logs.CreateLogger("category");
        Entry(logger, 0);
        // Taken from the queue, so the queue is empty.
        pipe.Writing.Wait(Limit).ShouldBeTrue();

        await Task.Run(() =>
        {
            for (var i = 1; i <= StderrLoggerProvider.Capacity + More; i++) Entry(logger, i);
        }).WaitAsync(Limit);
        pipe.Read.Set();
        await logs.DisposeAsync().AsTask().WaitAsync(Limit);

        // The oldest entries stay, in order, and the loss is told once.
        pipe.Lines.Where(line => line.Contains("category", StringComparison.Ordinal))
            .ShouldBe(Enumerable.Range(0, StderrLoggerProvider.Capacity + 1).Select(i => $"Warning: category: entry {i}"));
        pipe.Lines.Where(line => !line.Contains("category", StringComparison.Ordinal))
            .ShouldBe([$"Warning: {More} log entries were dropped, because standard error was not read."]);
    }

    [Fact]
    public async Task TheEnd_WritesWhatIsLeft()
    {
        using var pipe = new FullPipe();
        var logs = new StderrLoggerProvider(pipe);
        var logger = logs.CreateLogger("category");
        for (var i = 0; i < 100; i++) Entry(logger, i);
        pipe.Writing.Wait(Limit).ShouldBeTrue();

        var end = logs.DisposeAsync().AsTask();
        end.IsCompleted.ShouldBeFalse();
        pipe.Read.Set();
        await end.WaitAsync(Limit);

        pipe.Lines.Length.ShouldBe(100);
    }

    [Fact]
    public async Task TheEnd_DoesNotWaitForAReaderThatIsGone()
    {
        using var pipe = new FullPipe();
        var logs = new StderrLoggerProvider(pipe);
        Entry(logs.CreateLogger("category"), 0);
        pipe.Writing.Wait(Limit).ShouldBeTrue();

        await logs.DisposeAsync().AsTask().WaitAsync(Limit);

        pipe.Lines.ShouldBeEmpty();
        pipe.Read.Set();
    }
}
