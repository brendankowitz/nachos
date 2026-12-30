using System.Runtime.InteropServices;

namespace Nachos.Cli;

/// <summary>Whether anyone still holds the other end of standard output. .NET's console stream does not tell: it ignores the error.</summary>
internal static partial class OutputPipe
{
    private const int StandardOutput = 1;

    /// <summary>
    /// Ends when the reader has closed standard output; never for a file or a terminal, nor on Windows, which has no way to wait
    /// for this.
    /// </summary>
    public static Task Closed()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!OperatingSystem.IsWindows())
        {
            new Thread(() =>
            {
                // No event is asked for, so only the errors, which are always reported, end the wait. A signal can interrupt it.
                var output = new PollDescriptor { Descriptor = StandardOutput };
                int found;
                do
                {
                    found = Poll(ref output, 1, Timeout.Infinite);
                }
                while (found == 0 || (found < 0 && Marshal.GetLastPInvokeError() == Interrupted));

                if (found > 0)
                {
                    closed.SetResult();
                }
            })
            { IsBackground = true, Name = "Standard output" }.Start();
        }

        return closed.Task;
    }

    private const int Interrupted = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Descriptor;
        public short Events;
        public short Found;
    }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Poll(ref PollDescriptor descriptors, nuint count, int milliseconds);
}
