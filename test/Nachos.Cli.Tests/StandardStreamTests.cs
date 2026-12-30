using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Shouldly;

namespace Nachos.Cli.Tests;

/// <summary>What <c>nachos mcp</c> does with a standard stream as the process that starts it may have set it up. On Linux only.</summary>
public sealed partial class StandardStreamTests
{
    private const int SetFlags = 4;
    private const int NonBlocking = 0x800;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Text}")]
    private static partial void Entry(ILogger logger, string text);

    [DllImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int pipe([Out] int[] ends);

    [DllImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int fcntl(int descriptor, int command, int argument);

    private static (SafeFileHandle Read, SafeFileHandle Write) Pipe()
    {
        var ends = new int[2];
        pipe(ends).ShouldBe(0);
        return (new(ends[0], ownsHandle: true), new(ends[1], ownsHandle: true));
    }

    // Such a pipe refuses what does not fit, and the refusal is no sign that nobody reads.
    [Fact]
    public async Task ALogWhosePipeDoesNotBlock_IsWrittenWhole_OnceItIsRead()
    {
        if (!OperatingSystem.IsLinux()) return;
        const int Entries = 100;
        var (read, write) = Pipe();
        using var toClose = write;
        fcntl((int)write.DangerousGetHandle(), SetFlags, NonBlocking).ShouldBe(0);
        await using var logs = new StderrLoggerProvider(StderrLoggerProvider.Independent(TextWriter.Null, (int)write.DangerousGetHandle()));
        var logger = logs.CreateLogger("category");
        // Three times what a pipe holds.
        string[] expected = [.. Enumerable.Range(0, Entries).Select(i => i.ToString(CultureInfo.InvariantCulture) + new string('x', 2_000))];
        foreach (var text in expected) Entry(logger, text);
        await Task.Delay(TimeSpan.FromSeconds(0.5));

        var lines = new List<string>();
        await Task.Run(() =>
        {
            using var reader = new StreamReader(new FileStream(read, FileAccess.Read, bufferSize: 0));
            while (lines.Count < Entries) lines.Add(reader.ReadLine()!);
        }).WaitAsync(Limit);

        lines.ShouldBe(expected.Select(text => $"Warning: category: {text}"));
    }

    // Of a write that is larger than its free space such a pipe takes a part.
    [Fact]
    public async Task AWriteThatIsTakenInParts_IsMadeWhole()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (read, write) = Pipe();
        fcntl((int)write.DangerousGetHandle(), SetFlags, NonBlocking).ShouldBe(0);
        var bytes = new byte[1_000_000];
        new Random(1).NextBytes(bytes);

        var writing = Task.Run(() =>
        {
            using (write) Libc.WriteAll((int)write.DangerousGetHandle(), bytes);
        });
        using var written = new MemoryStream();
        await Task.Run(() =>
        {
            using var reader = new FileStream(read, FileAccess.Read, bufferSize: 0);
            reader.CopyTo(written);
        }).WaitAsync(Limit);
        await writing.WaitAsync(Limit);

        written.ToArray().AsSpan().SequenceEqual(bytes).ShouldBeTrue($"{written.Length} bytes");
    }

    [Fact]
    public async Task TheWatchOfAPipe_EndsWhenItsReaderIsGone()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (read, write) = Pipe();
        using var toClose = write;
        var closed = OutputPipe.Closed((int)write.DangerousGetHandle());
        (await Task.WhenAny(closed, Task.Delay(TimeSpan.FromSeconds(0.3)))).ShouldNotBe(closed);

        read.Dispose();

        await closed.WaitAsync(Limit);
    }

    // As a system may answer for a terminal or a device: it cannot tell, which is not that the reader is gone.
    [Fact]
    public async Task TheWatchOfWhatCannotBeWatched_NeverEnds()
    {
        if (!OperatingSystem.IsLinux()) return;

        var closed = OutputPipe.Closed(int.MaxValue);

        (await Task.WhenAny(closed, Task.Delay(TimeSpan.FromSeconds(0.5)))).ShouldNotBe(closed);
    }
}
