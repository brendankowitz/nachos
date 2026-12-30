using System.Runtime.InteropServices;

namespace Nachos.Cli;

/// <summary>The calls on a descriptor that .NET has no equivalent for. Not for Windows.</summary>
internal static class Libc
{
    private const int Interrupted = 4;
    private static readonly int TryAgain = OperatingSystem.IsLinux() ? 11 : 35;

    [Flags]
    internal enum Events : short
    {
        None = 0,
        Writable = 0x4,
        Error = 0x8,
        HungUp = 0x10,
    }

    /// <summary>Waits without limit until one of these events, or an error, which is always reported.</summary>
    /// <returns>What happened, or null when the wait itself failed.</returns>
    public static Events? Wait(int descriptor, Events events)
    {
        var poll = new PollDescriptor { Descriptor = descriptor, Events = events };
        int found;
        do
        {
            found = Poll(ref poll, 1, Timeout.Infinite);
        }
        while (found == 0 || (found < 0 && Marshal.GetLastPInvokeError() == Interrupted));

        return found > 0 ? poll.Found : null;
    }

    /// <summary>Writes all of it, also to a descriptor that does not block, for whose reader it waits.</summary>
    /// <exception cref="IOException">Nobody reads any more, or the write failed.</exception>
    public static void WriteAll(int descriptor, ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var written = Write(descriptor, ref MemoryMarshal.GetReference(bytes), (nuint)bytes.Length);
            if (written >= 0)
            {
                bytes = bytes[(int)written..];
                continue;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == TryAgain)
            {
                if (Wait(descriptor, Events.Writable) is not Events.Writable)
                {
                    // An error, which the next write tells, or a descriptor that cannot be waited for.
                    Thread.Sleep(10);
                }
            }
            else if (error != Interrupted)
            {
                throw new IOException(Marshal.GetPInvokeErrorMessage(error));
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Descriptor;
        public Events Events;
        public Events Found;
    }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Poll(ref PollDescriptor descriptors, nuint count, int milliseconds);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern nint Write(int descriptor, ref byte bytes, nuint count);
}
