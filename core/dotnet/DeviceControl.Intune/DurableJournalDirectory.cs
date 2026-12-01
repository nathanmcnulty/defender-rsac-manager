using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceControl.Intune;

internal sealed class DurableJournalDirectory : IDisposable
{
    // Linux x64 open(2) flags and ext filesystem statfs(2) magic.
    private const int DirectoryOnly = 0x10000;
    private const int NoFollow = 0x20000;
    private const int CloseOnExec = 0x80000;
    private const long ExtFilesystem = 0xEF53;

    private readonly List<SafeFileHandle> handles = [];

    public DurableJournalDirectory(string directory)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Durable file journal writes require Linux x64.");

        try
        {
            OpenDirectory("/");
            foreach (var component in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var child = Path.Combine(HandlePath, component);
                if (!Directory.Exists(child))
                    Directory.CreateDirectory(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                OpenDirectory(child);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Resolve relative to a pinned directory even if another process opens the same journal.
    public string HandlePath => $"/proc/self/fd/{handles[^1].DangerousGetHandle()}";

    public void FlushPublication()
    {
        // Persist the claim and snapshot names first, then each ancestor's entry
        // for its child, including directories created by a concurrent caller.
        for (var index = handles.Count - 1; index >= 0; index--)
        {
            if (Fsync(handles[index]) != 0)
                throw NativeFailure("flush a journal directory");
        }
    }

    public void Dispose()
    {
        foreach (var handle in handles)
            handle.Dispose();
    }

    private void OpenDirectory(string path)
    {
        var descriptor = Open(path, DirectoryOnly | NoFollow | CloseOnExec);
        if (descriptor < 0)
            throw NativeFailure("open a journal directory");
        handles.Add(new SafeFileHandle((IntPtr)descriptor, ownsHandle: true));
        RequireSupportedFilesystem(handles[^1]);
    }

    private static void RequireSupportedFilesystem(SafeFileHandle handle)
    {
        // Linux x64 struct statfs begins with the native long f_type. Reserve
        // space for the entire struct even though only the first field is read.
        var stat = new byte[256];
        if (Fstatfs(handle, stat) != 0)
            throw NativeFailure("identify a journal filesystem");
        if (BitConverter.ToInt64(stat) != ExtFilesystem)
            throw new IOException("Durable file journal writes require ext-family filesystems along the journal path.");
    }

    private static IOException NativeFailure(string action) =>
        new($"Could not {action}.", new Win32Exception(Marshal.GetLastPInvokeError()));

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int Fstatfs(SafeFileHandle handle, [Out] byte[] stat);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle handle);
}
