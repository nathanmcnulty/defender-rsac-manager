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

    internal static ExportFilePin ToBackup(string source, string backup)
    {
        var pin = ExportFileIdentity.Pin(source)
            ?? throw new IOException($"The file to back up is missing from '{source}'.");
        try
        {
            ToVacantPath(source, backup);
            return pin;
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    // Use trusted directories. The exclusive move rejects an occupied destination,
    // but does not atomically compare the source identity. Pins prevent identity reuse
    // while checks are in progress. A name or file contents may change after observation.
    internal static void VerifyArrival(string source, string destination, ExportFileIdentity expected)
    {
        try
        {
            if (ExportFileIdentity.Read(destination) == expected)
                return;
        }
        catch (IOException error)
        {
            throw new IOException(UnverifiedMove(source, destination), error);
        }
        throw new IOException(UnverifiedMove(source, destination));
    }

    private static string UnverifiedMove(string source, string destination) =>
        $"Could not verify the file moved from '{source}' to '{destination}'. " +
        "Inspect both paths. The expected file location could not be confirmed.";

    internal static void Restore(string backup, string destination, ExportFileIdentity? movedIdentity,
        Action<string, string> move)
    {
        if (movedIdentity is not { } expected || ExportFileIdentity.Read(backup) != expected)
            throw new IOException($"Backup ownership could not be verified at '{backup}'.");
        move(backup, destination);
        VerifyArrival(backup, destination, expected);
    }

    internal static string DescribeBackup(string backup, ExportFileIdentity? movedIdentity, bool original)
    {
        try
        {
            var current = ExportFileIdentity.Read(backup);
            if (current is null)
                return $"Recovery path '{backup}' was empty when inspected.";
            if (movedIdentity is not null && current == movedIdentity)
                return original
                    ? $"Original retained at '{backup}' when inspected."
                    : $"Recovery path for the unverified backup: '{backup}' (matched the displaced file when inspected).";
            return $"Recovery path '{backup}' had a different or unverified occupant when inspected.";
        }
        catch (IOException error)
        {
            return $"Recovery path '{backup}' could not be inspected. {error.Message}";
        }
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
