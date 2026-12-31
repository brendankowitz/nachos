using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Nachos.Cli;

/// <summary>
/// Writes log entries as text to the error stream, for a command whose standard output is not its own. Of an exception it writes
/// the types and where they were thrown, but not the messages, because those can quote what a request carried. A logger never
/// waits for the stream: entries queue for one writer, and what a full queue cannot take is dropped and counted.
/// </summary>
internal sealed class StderrLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    /// <summary>The most entries that wait.</summary>
    internal const int Capacity = 1_000;

    /// <summary>How long the end waits for the entries that are left. Nobody may be reading them.</summary>
    private static readonly TimeSpan ClosingTime = TimeSpan.FromSeconds(0.5);

    private readonly Channel<string> _entries = Channel.CreateBounded<string>(new BoundedChannelOptions(Capacity) { SingleReader = true });
    private readonly Task _writing;
    private long _dropped;

    public StderrLoggerProvider(TextWriter error) => _writing = Task.Run(() => WriteAsync(error));

    /// <summary>
    /// The writer to give this class for <paramref name="error"/>, the process's error stream. On Unix the console's streams
    /// share a lock, so a write to an error pipe that nobody reads would hold up standard output too; the log therefore has a
    /// stream of its own.
    /// </summary>
    internal static TextWriter Independent(TextWriter error, int descriptor = 2) =>
        OperatingSystem.IsWindows() ? error : new StreamWriter(new DescriptorStream(descriptor)) { AutoFlush = true };

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);

    /// <summary>Queues a line, or drops it when the queue is full.</summary>
    internal void Write(string line)
    {
        if (!_entries.Writer.TryWrite(line))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    public void Dispose() => _entries.Writer.TryComplete();

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Task.WhenAny(_writing, Task.Delay(ClosingTime));
    }

    private async Task WriteAsync(TextWriter error)
    {
        try
        {
            await foreach (var line in _entries.Reader.ReadAllAsync())
            {
                error.WriteLine(line);
                if (Interlocked.Exchange(ref _dropped, 0) is > 0 and var dropped)
                {
                    error.WriteLine($"Warning: {dropped} log entries were dropped, because standard error was not read.");
                }
            }
        }
        catch (Exception closed) when (closed is IOException or UnauthorizedAccessException)
        {
            // The reader has closed the stream, so there is no one to tell anything.
        }
    }

    /// <summary>
    /// Writes to a descriptor where its last writer stopped, so a file that others write too is added to. The one that started
    /// this process may have set a pipe not to block; a <see cref="FileStream"/> would fail there as soon as the pipe is full.
    /// </summary>
    private sealed class DescriptorStream(int descriptor) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Write(ReadOnlySpan<byte> buffer) => Libc.WriteAll(descriptor, buffer);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Logger(string category, StderrLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new StringBuilder($"{logLevel}: {category}: {formatter(state, null)}");
            for (var level = exception; level is not null; level = level.InnerException)
            {
                text.AppendLine().Append(level.GetType().FullName).AppendLine().Append(level.StackTrace);
            }

            provider.Write(text.ToString());
        }
    }
}
