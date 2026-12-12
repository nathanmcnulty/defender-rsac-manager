using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeviceControl.Desktop;

internal static class ExportDirectory
{
    internal static void CreateExclusive(string path)
    {
        const uint ownerOnly = 0x1C0;
        var created = OperatingSystem.IsWindows() ? CreateDirectory(path, IntPtr.Zero) : Mkdir(path, ownerOnly) == 0;
        if (!created)
            throw new IOException($"Could not create export directory '{path}'. " +
                new Win32Exception(Marshal.GetLastPInvokeError()).Message);
    }

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int Mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr attributes);
}
