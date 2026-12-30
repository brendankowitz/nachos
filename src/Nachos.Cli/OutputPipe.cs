namespace Nachos.Cli;

/// <summary>Whether anyone still holds the other end of standard output. .NET's console stream does not tell: it ignores the error.</summary>
internal static class OutputPipe
{
    /// <summary>
    /// Ends when the reader has closed standard output; never for a file or a terminal, nor on Windows, which has no way to wait
    /// for this.
    /// </summary>
    public static Task Closed(int descriptor = 1)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!OperatingSystem.IsWindows())
        {
            new Thread(() =>
            {
                // No event is asked for, so only an error, which is always reported, ends the wait.
                if (Libc.Wait(descriptor, Libc.Events.None) is not null)
                {
                    closed.SetResult();
                }
            })
            { IsBackground = true, Name = "Standard output" }.Start();
        }

        return closed.Task;
    }
}
