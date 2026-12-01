using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeviceControl.Desktop;

internal static class ExportFileMove
{
    internal static void ToVacantPath(string source, string destination)
    {
        const int currentDirectory = -100; // AT_FDCWD
        const uint linuxNoReplace = 1; // RENAME_NOREPLACE
        const uint macExclusive = 4; // RENAME_EXCL

        bool moved;
        try
        {
            // Managed File.Move on Unix may check the path before a replacing rename.
            // Require the filesystem operation itself to reject an occupied destination.
            if (OperatingSystem.IsWindows())
                moved = MoveWindows(source, destination, flags: 0);
            else if (OperatingSystem.IsLinux())
                moved = MoveLinux(currentDirectory, source, currentDirectory, destination, linuxNoReplace) == 0;
            else if (OperatingSystem.IsMacOS())
                moved = MoveMacOS(source, destination, macExclusive) == 0;
            else
                throw new IOException("Exclusive export moves are unsupported on this platform.");
        }
        catch (EntryPointNotFoundException error)
        {
            throw new IOException("Exclusive export moves are unavailable on this system.", error);
        }

        if (!moved)
            throw new IOException($"Could not move to '{destination}' without replacing it. " +
                new Win32Exception(Marshal.GetLastPInvokeError()).Message);
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindows(string source, string destination, uint flags);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int MoveLinux(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int destinationDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int MoveMacOS([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);
}
