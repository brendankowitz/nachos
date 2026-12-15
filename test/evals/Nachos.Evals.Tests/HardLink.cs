using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nachos.Evals.Tests;

/// <summary>Creates hard links, which .NET has no API for, so a test can give one file two names.</summary>
internal static class HardLink
{
    public static void Create(string linkPath, string existingPath)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!CreateHardLinkW(linkPath, existingPath, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not link '{linkPath}' to '{existingPath}'.");
            }

            return;
        }

        using var ln = Process.Start(new ProcessStartInfo("ln", [existingPath, linkPath]))
            ?? throw new InvalidOperationException("Could not start ln.");
        ln.WaitForExit();
        if (ln.ExitCode != 0)
        {
            throw new InvalidOperationException($"ln exited with {ln.ExitCode} linking '{linkPath}' to '{existingPath}'.");
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
